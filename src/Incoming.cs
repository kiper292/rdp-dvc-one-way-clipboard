// The remote PC side of one download: puts into a folder what the plugin sends and says what to write
// back to it.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// Those after Receiving end a download and never change.
enum DownloadState { Asking, Picked, Receiving, Done, Nothing, Busy, Cancelled, NoChannel, Lost, DiskError, NoDialog, NotStarted }

class DownloadProgress
{
    public DownloadState State;
    public long Files, FilesDone, Bytes, BytesDone;     // done: also of the files that failed
    public string Name;                                 // of the file that came last
    public IList<string> Failed;                        // names
    public string Error;                                // of a DiskError or NotStarted
}

// Received belongs to the reading thread, Opened, Tick and Dead to the one that writes, the rest may
// be called on any. Dispose comes after the reader has ended and deletes the unfinished file.
class Incoming : IDisposable
{
    const long BeatEvery = 10000, DeadAfter = 30000;
    const int Tries = 10, TryAfter = 100;       // a virus scanner may hold a new file for a moment
    const int MaxPath = 259;                    // of a file, in characters

    [DllImport("kernel32.dll")]
    static extern bool SetFileTime(SafeFileHandle file, IntPtr created, IntPtr read, ref long written);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetDiskFreeSpaceEx(string folder, out ulong free, IntPtr total, IntPtr allFree);

    readonly Func<long> clock;

    // Never held while the disk is used: the window asks for the progress and must not hang.
    readonly object gate = new object();        // for all up to the file
    DownloadState state = DownloadState.Asking;
    long files, filesDone, bytes, bytesDone;
    long came, acked;                           // bytes of file data, over all files
    long beatSent, heard;                       // heard: the last message, or the opening
    bool answered, atWork, paused, goDue, cancelDue;
    string folder, name, error;
    readonly List<string> failed = new List<string>();

    // The file that is coming. The reader's, and Dispose's once that has ended.
    bool inFile;
    string fileName;
    long size, got, time;
    FileStream file;                            // null: its data is thrown away
    string part;                                // its path, while there is an unfinished file

    public Incoming(Func<long> clock)
    {
        this.clock = clock;
    }

    // The first lines on the channel.
    public IList<string> Opened(long now)
    {
        lock (gate) beatSent = heard = now;
        return new List<string> { "pick", "beat" };
    }

    public void Received(byte[] message, long now)
    {
        lock (gate)
        {
            heard = now;
            answered = atWork = true;
        }
        try
        {
            if (FileFrame.IsData(message)) Data(message);
            else
            {
                string line = FileFrame.Text(message);
                if (line != null) Line(line);
            }
        }
        finally
        {
            // A disk that took long is no silence of the plugin's: the time counts from here.
            long then = clock();
            lock (gate)
            {
                heard = Math.Max(heard, then);
                atWork = false;
            }
        }
    }

    // What to write now.
    public IList<string> Tick(long now)
    {
        var lines = new List<string>();
        lock (gate)
        {
            if (cancelDue)
            {
                cancelDue = false;
                lines.Add("cancel");
            }
            if (state > DownloadState.Receiving) return lines;
            if (goDue)
            {
                goDue = false;
                lines.Add("go");
            }
            if (!paused && came - acked >= FileFrame.AckBytes)
            {
                acked = came;
                lines.Add("ack\t" + acked.ToString(CultureInfo.InvariantCulture));
            }
            if (now - beatSent >= BeatEvery)
            {
                beatSent = now;
                lines.Add("beat");
            }
        }
        return lines;
    }

    // The folder for the files that were picked.
    public void Start(string folder)
    {
        lock (gate)
        {
            if (state != DownloadState.Picked) return;
            this.folder = folder;
            state = DownloadState.Receiving;
            goDue = true;
        }
    }

    // Nothing more is written to the disk once this has returned, but for what is being written.
    public void Cancel()
    {
        lock (gate)
        {
            if (state > DownloadState.Receiving) return;
            state = DownloadState.Cancelled;
            cancelDue = true;
        }
    }

    // The download's thread could not be started.
    public void NotStarted(string why)
    {
        lock (gate)
        {
            if (state > DownloadState.Receiving) return;
            state = DownloadState.NotStarted;
            error = why;
        }
    }

    // No acknowledgement is given, so the sender stops within its window.
    public bool Paused
    {
        get { lock (gate) return paused; }
        set { lock (gate) paused = value; }
    }

    // The plugin has stopped answering.
    public bool Dead(long now)
    {
        lock (gate) return !atWork && now - heard >= DeadAfter;
    }

    public bool Over { get { lock (gate) return state > DownloadState.Receiving; } }

    public DownloadProgress Progress
    {
        get
        {
            lock (gate)
                return new DownloadProgress
                {
                    State = state, Files = files, FilesDone = filesDone, Bytes = bytes,
                    BytesDone = Math.Min(bytesDone, bytes),     // a file may have grown since it was picked
                    Name = name, Failed = new List<string>(failed), Error = error
                };
        }
    }

    public void Dispose()
    {
        Discard();
        lock (gate)
            if (state <= DownloadState.Receiving) state = answered ? DownloadState.Lost : DownloadState.NoChannel;
    }

    void Line(string line)
    {
        string[] fields = line.Split(new[] { '\t' }, 4);
        DownloadState at;
        lock (gate) at = state;
        if (at == DownloadState.Asking) Answer(fields);
        if (at != DownloadState.Receiving) return;
        if (fields[0] == "file" && fields.Length == 4) Begin(fields[1], fields[2], fields[3]);
        else if (line == "end" && inFile) Finish();
        else if (line.StartsWith("failed\t", StringComparison.Ordinal))
        {
            // In place of "file": there is no size.
            if (!inFile) Next(line.Substring(7), 0);
            Fail();
        }
        else if (line == "done")
        {
            if (inFile) Fail();
            lock (gate)
            {
                if (state != DownloadState.Receiving) return;
                bytesDone = bytes;
                state = DownloadState.Done;
            }
        }
    }

    // What became of the dialog on the main PC.
    void Answer(string[] fields)
    {
        long count = 0, total = 0;
        bool picked = fields.Length == 3 && fields[0] == "files" && Number(fields[1], out count) && Number(fields[2], out total);
        lock (gate)
        {
            if (state != DownloadState.Asking) return;
            if (picked)
            {
                files = count;
                bytes = total;
                state = DownloadState.Picked;
            }
            else if (fields[0] == "none") state = DownloadState.Nothing;
            else if (fields[0] == "busy") state = DownloadState.Busy;
            else if (fields[0] == "error") state = DownloadState.NoDialog;
        }
    }

    static bool Number(string text, out long n)
    {
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out n);
    }

    void Next(string next, long length)
    {
        inFile = true;
        fileName = next;
        size = length;
        got = 0;
        lock (gate) name = next;
    }

    void Begin(string length, string ticks, string next)
    {
        if (inFile) Fail();                     // one that never ended
        long n;
        bool sized = Number(length, out n);
        Next(next, sized ? n : 0);
        if (!long.TryParse(ticks, NumberStyles.Integer, CultureInfo.InvariantCulture, out time)) time = -1;
        if (!sized || !Usable(next) || Over) return;
        // A name that cannot be had here leaves no file: this one has failed when its end comes.
        try { Create(); }
        catch (PathTooLongException) { }
        catch (NotSupportedException) { }
        catch (Exception e)
        {
            Discard();
            if (!Takes(size)) DiskFailed(e);
        }
    }

    // A name and nothing else: what comes must land in the folder.
    static bool Usable(string name)
    {
        return name.TrimEnd(' ', '.').Length > 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            // Windows takes these for devices, whatever follows a dot.
            // The \u escapes are the raised 1, 2 and 3.
            && !Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(COM|LPT)[1-9\u00b9\u00b2\u00b3]) *(\.|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    void Data(byte[] message)
    {
        int count = message.Length - 1;
        lock (gate)
        {
            came += count;                      // all of it: or the sender's window shrinks for good
            if (state != DownloadState.Receiving) return;
        }
        if (!inFile) return;
        long counted = Math.Max(0, Math.Min(count, size - got));
        got += count;
        if (file != null && got <= size && !Over)
        {
            try { file.Write(message, 1, count); }
            catch (Exception e)
            {
                DiskFailed(e);
                return;
            }
        }
        lock (gate) bytesDone += counted;
    }

    // The part has its full length from the start, so that a full disk shows at once.
    void Create()
    {
        while (file == null)
        {
            string path = Free(fileName, ".part");
            // Only ".part" is too much: the file itself can be had.
            if (path.Length > MaxPath && Path.Combine(folder, fileName).Length <= MaxPath) path = Free("download", ".part");
            // A buffer of 1 byte: none, so that a write fails where it is made.
            try { file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1); }
            catch (IOException)
            {
                if (!Taken(path)) throw;        // else it came in between: the next name
                continue;
            }
            part = path;
        }
        file.SetLength(size);
    }

    // Whether the folder still takes a file of this length. Then an error was one file's, not the disk's.
    bool Takes(long length)
    {
        try
        {
            ulong free;
            // The \ at the end is needed for a network folder.
            if (!GetDiskFreeSpaceEx(folder.TrimEnd('\\') + "\\", out free, IntPtr.Zero, IntPtr.Zero) || free < (ulong)length)
                return false;
            using (var probe = new FileStream(Path.Combine(folder, Path.GetRandomFileName()), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                probe.WriteByte(0);
            return true;
        }
        catch (Exception) { return false; }
    }

    // The first of "stem.ext", "stem (2).ext" and so on that nothing in the folder has.
    string Free(string stem, string extension)
    {
        string path = Path.Combine(folder, stem + extension);
        for (int i = 2; Taken(path); i++) path = Path.Combine(folder, stem + " (" + i + ")" + extension);
        return path;
    }

    static bool Taken(string path)
    {
        return File.Exists(path) || Directory.Exists(path);
    }

    void Finish()
    {
        if (file == null || got != size)
        {
            Fail();
            return;
        }
        try
        {
            if (Over) return;
            SetTime();
            file.Dispose();
            file = null;
            if (!Move()) return;
        }
        // The free name can be longer than that of the part was.
        catch (PathTooLongException)
        {
            Fail();
            return;
        }
        catch (NotSupportedException)
        {
            Fail();
            return;
        }
        catch (Exception e)
        {
            Discard();
            if (Takes(0)) Fail();
            else DiskFailed(e);
            return;
        }
        part = null;
        inFile = false;
        lock (gate) filesDone++;
    }

    // On the open file: once it is closed, a virus scanner may hold it. A time that makes no sense, or
    // that the disk cannot hold, is left as it is.
    void SetTime()
    {
        try
        {
            long written = new DateTime(time, DateTimeKind.Utc).ToFileTimeUtc();
            SetFileTime(file.SafeFileHandle, IntPtr.Zero, IntPtr.Zero, ref written);
        }
        catch (Exception) { }
    }

    // From the part to the first free name. False if the download is over.
    bool Move()
    {
        string extension = Path.GetExtension(fileName), stem = Path.GetFileNameWithoutExtension(fileName);
        if (stem.Length == 0)       // ".profile"
        {
            stem = fileName;
            extension = "";
        }
        for (int tries = 1; !Over; )
        {
            string target = Free(stem, extension);
            try
            {
                File.Move(part, target);        // never replaces
                return true;
            }
            // Trying again does not make them shorter.
            catch (PathTooLongException) { throw; }
            catch (NotSupportedException) { throw; }
            catch (Exception)
            {
                if (Taken(target)) continue;    // it came in between
                if (tries++ == Tries) throw;
                Thread.Sleep(TryAfter);
            }
        }
        return false;
    }

    // The current file is not to be had.
    void Fail()
    {
        Discard();
        inFile = false;
        lock (gate)
        {
            failed.Add(fileName);
            filesDone++;
            bytesDone += Math.Max(0, size - got);
        }
    }

    void DiskFailed(Exception e)
    {
        lock (gate)
        {
            if (state <= DownloadState.Receiving)
            {
                state = DownloadState.DiskError;
                error = e.Message;
                cancelDue = true;
            }
        }
        Discard();
    }

    // Closes and deletes the unfinished file, if there is one.
    void Discard()
    {
        if (file != null)
        {
            try { file.Dispose(); }
            catch (Exception) { }
            file = null;
        }
        if (part == null) return;
        for (int tries = 1; tries <= Tries; tries++)
        {
            try
            {
                File.Delete(part);
                break;
            }
            catch (Exception) { Thread.Sleep(TryAfter); }
        }
        part = null;
    }
}
