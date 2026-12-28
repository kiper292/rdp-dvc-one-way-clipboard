// The sending side of a download, on a thread of its own, with a clock of ours.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ClipPlugin;

static partial class Tests
{
    class Sending : IDisposable
    {
        public readonly Outgoing Outgoing;
        public readonly BlockingCollection<byte[]> Written = new BlockingCollection<byte[]>();
        public Action<string[]> Picked;         // the callback of the dialog, once it is open
        public int Picks;
        public bool Busy, Broken;               // no second dialog; every write throws
        public Exception Failing;               // what the dialog throws
        public Exception Failure;               // what came out of Run
        public readonly BlockingCollection<Exception> Failed = new BlockingCollection<Exception>();
        // While Open is reset, a write waits in it and says so in Waiting.
        public readonly ManualResetEventSlim Open = new ManualResetEventSlim(true), Waiting = new ManualResetEventSlim();
        long now;
        readonly Thread thread;

        public Sending()
        {
            Outgoing = new Outgoing(
                picked =>
                {
                    Picks++;
                    if (Failing != null) throw Failing;
                    if (Busy) return false;
                    Picked = picked;
                    return true;
                },
                message =>
                {
                    if (Broken) throw new IOException("the channel is gone");
                    if (!Open.IsSet)
                    {
                        Waiting.Set();
                        Open.Wait(2000);
                    }
                    Written.Add(message);
                },
                () => Interlocked.Read(ref now),
                Failed.Add);
            thread = new Thread(() =>
            {
                try { Outgoing.Run(); }
                catch (Exception e) { Failure = e; }
            }) { IsBackground = true };
            thread.Start();
        }

        public long Now { set { Interlocked.Exchange(ref now, value); } }

        public void Say(params string[] lines)
        {
            foreach (string line in lines) Outgoing.Received(line);
        }

        // The next line; "data" for a block; null if nothing comes.
        public string Next()
        {
            byte[] message;
            if (!Written.TryTake(out message, 2000)) return null;
            return FileFrame.IsData(message) ? "data" : FileFrame.Text(message);
        }

        public bool Quiet()
        {
            byte[] message;
            return !Written.TryTake(out message, 500);
        }

        // The bytes of data that come before the sender waits.
        public long Drain()
        {
            long bytes = 0;
            byte[] message;
            while (Written.TryTake(out message, 500))
                if (FileFrame.IsData(message)) bytes += message.Length - 1;
            return bytes;
        }

        // Takes a file's data up to the line after it, which is returned.
        public string Data(MemoryStream into, ref bool small)
        {
            byte[] message;
            while (Written.TryTake(out message, 2000))
            {
                if (!FileFrame.IsData(message)) return FileFrame.Text(message);
                if (message.Length - 1 > FileFrame.BlockBytes) small = false;
                into.Write(message, 1, message.Length - 1);
            }
            return null;
        }

        // Picks the files and says go: everything up to the line "files".
        public string Offer(params string[] paths)
        {
            Say("pick");
            Within(1000, () => Picked != null);
            Picked(paths);
            string files = Next();
            Say("go");
            return files;
        }

        public bool Returned(int milliseconds = 1000) { return thread.Join(milliseconds); }

        public void Dispose()
        {
            Outgoing.Close();
            thread.Join(2000);
        }
    }

    static bool Free(string path)
    {
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return true;
        }
        catch (IOException) { return false; }
    }

    static string FileLine(string path, long size)
    {
        return "file\t" + size + "\t" + File.GetLastWriteTimeUtc(path).Ticks + "\t" + Path.GetFileName(path);
    }

    static void OutgoingTests()
    {
        string folder = Path.Combine(Path.GetTempPath(), "rdp-clip-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Frames();
            Asking();
            TwoFiles(folder);
            Window(folder);
            Unreadable(folder);
            Stops(folder);
            Silence(folder);
            NoDialog();
            Blocked(folder);
            Beats();
        }
        finally { Directory.Delete(folder, true); }
    }

    static string Make(string folder, string name, int size)
    {
        byte[] content = new byte[size];
        new Random(size).NextBytes(content);
        string path = Path.Combine(folder, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    static void Frames()
    {
        byte[] line = FileFrame.Line("failed\t\u00e4"), data = FileFrame.Data(new byte[] { 7, 8, 9 }, 2);
        Check("frame: a line", line[0] == 'L' && !FileFrame.IsData(line) && FileFrame.Text(line) == "failed\t\u00e4");
        Check("frame: data", FileFrame.IsData(data) && FileFrame.Text(data) == null && data.SequenceEqual(new byte[] { (byte)'D', 7, 8 }));
        Check("frame: nothing", !FileFrame.IsData(new byte[0]) && FileFrame.Text(new byte[0]) == null);
    }

    static void Asking()
    {
        using (var s = new Sending())
        {
            s.Say("go", "ack\t0", "something new", "beat");
            Check("send: before pick only beats are answered", s.Next() == "beat" && s.Quiet() && s.Picks == 0);
            s.Say("pick", "pick", "beat");
            Check("send: beats are answered while the dialog is open", s.Next() == "beat" && s.Quiet());
            Check("send: a second pick does nothing", s.Picks == 1);
            s.Picked(null);
            Check("send: cancelled", s.Next() == "none" && s.Returned() && s.Quiet());
        }
        using (var s = new Sending())
        {
            s.Busy = true;
            s.Say("pick");
            Check("send: a dialog is already open", s.Next() == "busy" && s.Returned() && s.Quiet());
        }
        using (var s = new Sending())
        {
            s.Say("pick");
            Within(1000, () => s.Picks == 1);
            s.Say("cancel");
            Check("send: cancel while the dialog is open", s.Returned() && s.Quiet());
        }
    }

    static void NoDialog()
    {
        using (var s = new Sending())
        {
            s.Say("pick");
            Within(1000, () => s.Picked != null);
            s.Picked(new string[0]);
            Check("send: a dialog that failed is no cancel", s.Next() == "error" && s.Returned() && s.Quiet());
        }
    }

    // A file whose reads wait, as on a drive that sleeps.
    class SlowFile : FileStream
    {
        readonly Action wait;

        public SlowFile(string path, Action wait) : base(path, FileMode.Open, FileAccess.Read, FileShare.Read)
        {
            this.wait = wait;
        }

        public override int Read(byte[] array, int offset, int count)
        {
            wait();
            return base.Read(array, offset, count);
        }
    }

    // The disk may take longer than the receiver waits for an answer.
    static void Blocked(string folder)
    {
        string slow = Make(folder, "slow.bin", 100000);
        foreach (bool reading in new[] { false, true })
            foreach (string then in new[] { "release", "cancel", "close" })
                using (var reached = new ManualResetEventSlim())
                using (var release = new ManualResetEventSlim())
                using (var s = new Sending())
                {
                    string name = "blocked " + (reading ? "read" : "open") + ", " + then + ": ";
                    Action wait = () =>
                    {
                        reached.Set();
                        release.Wait(20000);
                    };
                    s.Outgoing.Open = path =>
                    {
                        if (reading) return new SlowFile(path, wait);
                        wait();
                        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    };
                    s.Offer(slow);
                    bool there = reached.Wait(2000);
                    if (reading) s.Next();          // the line "file"
                    s.Say("beat");
                    Check(name + "a beat is answered", there && s.Next() == "beat");
                    if (then == "cancel") s.Say("cancel");
                    if (then == "close") s.Outgoing.Close();
                    Check(name + "Run waits for the disk", !s.Returned(200));
                    release.Set();
                    if (then != "release")
                    {
                        Check(name + "Run ends", s.Returned() && Free(slow));
                        continue;
                    }
                    var got = new MemoryStream();
                    bool small = true;
                    Check(name + "the file arrives whole", (reading || s.Next() == FileLine(slow, 100000))
                        && s.Data(got, ref small) == "end" && got.ToArray().SequenceEqual(File.ReadAllBytes(slow))
                        && s.Next() == "done" && s.Returned());
                    s.Say("beat");
                    Check(name + "no answer after the end of Run", s.Quiet());
                }
    }

    static void Beats()
    {
        using (var s = new Sending())
        {
            s.Say("pick");
            Within(1000, () => s.Picks == 1);
            s.Open.Reset();             // the channel takes nothing for a moment
            var spent = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 1000; i++) s.Say("beat");
            Check("beats: a write that waits holds up no Received", spent.ElapsedMilliseconds < 1000);
            s.Open.Set();
            int answers = 0;
            bool only = true;
            for (byte[] message; s.Written.TryTake(out message, 500); answers++) only &= FileFrame.Text(message) == "beat";
            Check("beats: 1000 at once give few answers and no error",
                only && answers >= 1 && answers <= 3 && s.Failed.Count == 0 && !s.Returned(100));
        }
        using (var s = new Sending())
        {
            s.Say("pick");
            Within(1000, () => s.Picks == 1);
            s.Broken = true;
            s.Say("beat");
            Check("beats: an answer that cannot be written ends Run", s.Returned() && s.Failure == null && s.Failed.Count == 0);
        }
        using (var s = new Sending())
        {
            s.Say("pick");
            Within(1000, () => s.Picks == 1);
            s.Say("cancel");
            bool ended = s.Returned();
            s.Say("beat");
            Check("beats: none is answered after a cancel", ended && s.Quiet());
        }
    }

    static void TwoFiles(string folder)
    {
        string one = Make(folder, "one.bin", 100000), two = Make(folder, "two.txt", 0);
        File.SetLastWriteTimeUtc(one, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        using (var s = new Sending())
        {
            s.Say("pick");
            Within(1000, () => s.Picks == 1 && s.Picked != null);
            s.Say("go");                        // too early: nothing was offered yet
            s.Picked(new[] { one, two });
            Check("send: what was picked", s.Next() == "files\t2\t100000");
            Check("send: nothing more before go", s.Quiet());
            s.Say("go");
            var got = new MemoryStream();
            bool small = true;
            Check("send: the first file", s.Next() == FileLine(one, 100000));
            Check("send: its data and end", s.Data(got, ref small) == "end" && small && got.ToArray().SequenceEqual(File.ReadAllBytes(one)));
            Check("send: an empty file and done", s.Next() == FileLine(two, 0) && s.Next() == "end" && s.Next() == "done");
            Check("send: returns after done", s.Returned() && s.Quiet() && Free(one));
        }
    }

    static void Window(string folder)
    {
        const int size = 3 * 1048576;
        string big = Make(folder, "big.bin", size);
        using (var s = new Sending())
        {
            s.Offer(big);
            Check("window: the file begins", s.Next() == FileLine(big, size));
            Check("window: 1 MiB without acknowledgements", s.Drain() == 1048576);
            s.Say("beat");
            Check("window: beats are still answered", s.Next() == "beat" && s.Quiet());
            s.Say("ack\t1048577", "ack\t99999999999999999999", "ack\t-1", "ack\tmuch", "ack\t", "ack");
            Check("window: an acknowledgement of more than was sent is ignored", s.Quiet());
            s.Say("ack\t131072");
            Check("window: it moves by what is acknowledged", s.Drain() == 131072);
            // The window has to be open for the older one to show: it comes while a block is being written.
            s.Open.Reset();
            s.Say("ack\t262144");
            bool held = s.Waiting.Wait(2000);
            s.Say("ack\t0");
            s.Open.Set();
            Check("window: it does not move back", held && s.Drain() == 131072);
        }
    }

    static void Unreadable(string folder)
    {
        string missing = Path.Combine(folder, "missing.bin");
        string locked = Make(folder, "locked.bin", 5000), good = Make(folder, "good.bin", 40000);
        using (var s = new Sending())
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Check("failed: a size that cannot be read counts 0", s.Offer(missing, locked, good) == "files\t3\t45000");
            Check("failed: a missing file", s.Next() == "failed\tmissing.bin");
            Check("failed: a file that is held", s.Next() == "failed\tlocked.bin");
            var got = new MemoryStream();
            bool small = true;
            Check("failed: the next file arrives", s.Next() == FileLine(good, 40000) && s.Data(got, ref small) == "end"
                && got.ToArray().SequenceEqual(File.ReadAllBytes(good)) && s.Next() == "done");
        }

        const int size = 3 * 1048576;
        string cut = Make(folder, "cut.bin", size);
        using (var s = new Sending())
        {
            s.Offer(cut, good);
            s.Next();
            long got = s.Drain();
            using (var file = new FileStream(cut, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                file.SetLength(size / 2);
            s.Say("ack\t" + got);
            var rest = new MemoryStream();
            bool small = true;
            Check("failed: a file cut while it is sent", s.Data(rest, ref small) == "failed\tcut.bin" && got + rest.Length == size / 2);
            Check("failed: and the next one arrives", s.Next() == FileLine(good, 40000));
        }
    }

    static void Stops(string folder)
    {
        const int size = 3 * 1048576;
        string big = Make(folder, "stop.bin", size);
        foreach (bool close in new[] { false, true })
            using (var s = new Sending())
            {
                s.Offer(big);
                s.Next();
                s.Drain();
                bool held = !Free(big);
                if (close) s.Outgoing.Close();
                else s.Say("cancel");
                Check(close ? "stop: close" : "stop: cancel", held && s.Returned() && s.Quiet() && Free(big));
            }
        using (var s = new Sending())
        {
            s.Offer(big);
            s.Next();
            s.Drain();
            s.Broken = true;
            s.Say("ack\t131072");
            Check("stop: a write that throws", s.Returned() && s.Failure == null && Free(big));
            Check("stop: a channel that is gone is no failure", s.Failed.Count == 0);
        }
        using (var s = new Sending())
        {
            s.Failing = new InvalidOperationException();
            s.Say("pick");
            Check("stop: a pick that throws is reported", s.Returned() && s.Failure == null
                && s.Failed.Count == 1 && s.Failed.Take() == s.Failing);
        }
    }

    static void Silence(string folder)
    {
        using (var s = new Sending())
        {
            s.Say("pick");
            Within(1000, () => s.Picks == 1);
            s.Now = 59999;
            Check("silence: not yet", !s.Returned(500));
            s.Say("something new");
            s.Now = 119998;
            Check("silence: any line is a sign of life", !s.Returned(500));
            s.Now = 119999;
            Check("silence: 60 s, while picking", s.Returned() && s.Quiet());
        }
        const int size = 3 * 1048576;
        string big = Make(folder, "silent.bin", size);
        using (var s = new Sending())
        {
            s.Offer(big);
            s.Next();
            s.Drain();
            bool answered = true;
            for (int i = 1; i <= 12; i++)
            {
                s.Now = i * 10000;
                s.Say("beat");
                answered &= s.Next() == "beat";
            }
            Check("silence: not with a beat every 10 s", answered && !s.Returned(500));
            s.Now = 180000;
            Check("silence: 60 s, while sending", s.Returned() && s.Quiet() && Free(big));
        }
    }
}
