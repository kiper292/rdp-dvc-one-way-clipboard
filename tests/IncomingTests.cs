// The receiving side of a download, mostly with a real sending side at the other end, in memory.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using ClipPlugin;

static partial class Tests
{
    // Carries the messages between the two sides, on the test's thread. The clock of the receiver is Now.
    class Transfer : IDisposable
    {
        public readonly Sending Sender = new Sending();
        public readonly Incoming Incoming;
        public readonly List<string> Said = new List<string>();      // all the receiver has written
        public long Now;

        public Transfer()
        {
            Incoming = new Incoming(() => Now);
        }

        public DownloadState State { get { return Incoming.Progress.State; } }

        public IList<string> Say(IList<string> lines)
        {
            foreach (string line in lines)
            {
                Said.Add(line);
                Sender.Say(line);
            }
            return lines;
        }

        public void Tick() { Say(Incoming.Tick(Now)); }

        // Up to the state Picked.
        public void Pick(params string[] paths)
        {
            Say(Incoming.Opened(Now));
            Within(1000, () => Sender.Picked != null);
            Sender.Picked(paths);
            while (State == DownloadState.Asking && Step()) { }
        }

        // Writes what is due and takes one message of the sender. False if none comes: the wait is long,
        // for a computer that is busy.
        public bool Step(int wait = 5000)
        {
            Tick();
            byte[] message;
            if (!Sender.Written.TryTake(out message, wait)) return false;
            Incoming.Received(message, Now);
            return true;
        }

        // Until the sender has nothing more to send, or waits for us.
        public void Pump()
        {
            while (Step(Incoming.Over ? 500 : 2000)) { }
        }

        public void Dispose()
        {
            Incoming.Dispose();
            Sender.Dispose();
        }
    }

    static void Line(Incoming incoming, string line)
    {
        incoming.Received(FileFrame.Line(line), 0);
    }

    static void Bytes(Incoming incoming, int count)
    {
        for (int sent = 0; sent < count; sent += FileFrame.BlockBytes)
        {
            int n = Math.Min(FileFrame.BlockBytes, count - sent);
            incoming.Received(FileFrame.Data(new byte[n], n), 0);
        }
    }

    // One that has been told of the files and has the folder.
    static Incoming Receiving(string folder, long files, long bytes)
    {
        var incoming = new Incoming(() => 0);
        incoming.Opened(0);
        Line(incoming, "files\t" + files + "\t" + bytes);
        incoming.Start(folder);
        incoming.Tick(0);
        return incoming;
    }

    static string[] Names(string folder)
    {
        return Directory.GetFileSystemEntries(folder).Select(p => Path.GetFileName(p)).OrderBy(n => n, StringComparer.Ordinal).ToArray();
    }

    static bool Same(string one, string other)
    {
        return File.ReadAllBytes(one).SequenceEqual(File.ReadAllBytes(other));
    }

    static void IncomingTests()
    {
        string folder = Path.Combine(Path.GetTempPath(), "rdp-clip-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            ThreeFiles(Sub(folder, "three"), Sub(folder, "three-to"));
            TakenNames(Sub(folder, "taken"), Sub(folder, "taken-other"), Sub(folder, "taken-to"));
            BadNames(Sub(folder, "bad"));
            ImpossibleNames(Sub(folder, "impossible"));
            LongFinalName(Sub(folder, "long"));
            LongPartName(Sub(folder, "long-part"));
            OneFileBlocked(Sub(folder, "blocked"));
            TimeOnTheOpenFile(Sub(folder, "time"));
            ThreadThatDoesNotStart();
            NoDialogThere();
            BrokenFiles(Sub(folder, "broken"));
            Pausing(Sub(folder, "pause"), Sub(folder, "pause-to"));
            Cancelling(Sub(folder, "cancel"), Sub(folder, "cancel-to"));
            Silent(Sub(folder, "silent"));
            Endings(Sub(folder, "endings"), Sub(folder, "endings-to"));
        }
        finally { Directory.Delete(folder, true); }
    }

    static string Sub(string folder, string name)
    {
        return Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
    }

    static void ThreeFiles(string from, string to)
    {
        string[] paths = { Make(from, "none.bin", 0), Make(from, "one.bin", 1048576), Make(from, "three.bin", 3 * 1048576 + 7) };
        for (int i = 0; i < paths.Length; i++)
            File.SetLastWriteTimeUtc(paths[i], new DateTime(2020, 1, 2 + i, 3, 4, 5, DateTimeKind.Utc));
        using (var t = new Transfer())
        {
            IList<string> first = t.Say(t.Incoming.Opened(0));
            Check("receive: pick and a beat first", first.SequenceEqual(new[] { "pick", "beat" }) && t.State == DownloadState.Asking);
            Within(1000, () => t.Sender.Picked != null);
            t.Sender.Picked(paths);
            t.Pump();
            DownloadProgress p = t.Incoming.Progress;
            Check("receive: what was picked", p.State == DownloadState.Picked && p.Files == 3 && p.Bytes == 4 * 1048576 + 7);
            Check("receive: no go without a folder", !t.Said.Contains("go") && Names(to).Length == 0);
            t.Incoming.Start(to);
            t.Pump();
            p = t.Incoming.Progress;
            Check("receive: done", p.State == DownloadState.Done && p.Error == null && p.Failed.Count == 0);
            Check("receive: the progress ends at all of it", p.FilesDone == 3 && p.BytesDone == p.Bytes && p.Name == "three.bin");
            Check("receive: the files and no part", Names(to).SequenceEqual(new[] { "none.bin", "one.bin", "three.bin" }));
            Check("receive: equal, with their times", paths.All(path =>
            {
                string got = Path.Combine(to, Path.GetFileName(path));
                return Same(path, got) && File.GetLastWriteTimeUtc(path) == File.GetLastWriteTimeUtc(got);
            }));
        }
    }

    static void TakenNames(string from, string other, string to)
    {
        string one = Make(from, "a.txt", 100), two = Make(other, "a.txt", 200), dot = Make(from, ".profile", 10);
        File.WriteAllText(Path.Combine(to, "a.txt"), "mine");
        File.WriteAllText(Path.Combine(to, "a.txt.part"), "old");
        Directory.CreateDirectory(Path.Combine(to, ".profile"));
        using (var t = new Transfer())
        {
            t.Pick(one, two, dot);
            t.Incoming.Start(to);
            t.Pump();
            Check("taken: done", t.State == DownloadState.Done && t.Incoming.Progress.Failed.Count == 0);
            Check("taken: both arrive under new names", Same(one, Path.Combine(to, "a (2).txt")) && Same(two, Path.Combine(to, "a (3).txt"))
                && Same(dot, Path.Combine(to, ".profile (2)")));
            Check("taken: nothing is overwritten", File.ReadAllText(Path.Combine(to, "a.txt")) == "mine"
                && File.ReadAllText(Path.Combine(to, "a.txt.part")) == "old" && Names(to).Length == 6);
        }
    }

    static void BadNames(string parent)
    {
        string to = Sub(parent, "to");
        string[] names = { "..\\x", "C:\\x", "a/b", "..", "", ". .", "x:y", "a\tb", "nul", "Com1.txt" };
        using (Incoming incoming = Receiving(to, names.Length, names.Length * FileFrame.AckBytes))
        {
            foreach (string name in names)
            {
                Line(incoming, "file\t" + FileFrame.AckBytes + "\t0\t" + name);
                Bytes(incoming, FileFrame.AckBytes);
                Line(incoming, "end");
            }
            Check("bad names: their data is acknowledged", incoming.Tick(0).Contains("ack\t" + names.Length * FileFrame.AckBytes));
            Line(incoming, "done");
            DownloadProgress p = incoming.Progress;
            Check("bad names: counted as failed", p.State == DownloadState.Done && p.Failed.SequenceEqual(names)
                && p.FilesDone == names.Length && p.BytesDone == p.Bytes);
            Check("bad names: nothing is written", Names(to).Length == 0 && Names(parent).SequenceEqual(new[] { "to" }));
        }
    }

    // Three files, the middle one with a name that cannot be had here: the others arrive.
    static void ImpossibleNames(string parent)
    {
        foreach (string bad in new[] { new string('x', 250) + ".bin", "COM\u00b9.txt", "COM\u00b2", "com\u00b3.a",
            "LPT\u00b9", "lpt\u00b2.txt", "LPT\u00b3", "CONIN$", "conout$.txt" })
        {
            string to = Sub(parent, Guid.NewGuid().ToString("N"));
            string name = bad.Length > 20 ? "too long for the folder" : bad;
            using (Incoming incoming = Receiving(to, 3, 30))
            {
                foreach (string file in new[] { "first.bin", bad, "third.bin" })
                {
                    Line(incoming, "file\t10\t0\t" + file);
                    Bytes(incoming, 10);
                    Line(incoming, "end");
                }
                Line(incoming, "done");
                DownloadProgress p = incoming.Progress;
                Check("name " + name + ": only that file fails", p.State == DownloadState.Done
                    && p.Failed.SequenceEqual(new[] { bad }) && p.FilesDone == 3 && p.BytesDone == 30);
                Check("name " + name + ": the others arrive, no part", Names(to).SequenceEqual(new[] { "first.bin", "third.bin" }));
            }
        }
    }

    // The part fits into the folder, the free name does not: it has " (100)" and the part only ".part".
    static void LongFinalName(string to)
    {
        string stem = new string('y', 259 - to.Length - 1 - ".bin.part".Length);
        File.WriteAllText(Path.Combine(to, stem + ".bin"), "");
        for (int i = 2; i < 100; i++) File.WriteAllText(Path.Combine(to, stem + " (" + i + ").bin"), "");
        using (Incoming incoming = Receiving(to, 2, 20))
        {
            foreach (string file in new[] { stem + ".bin", "after.bin" })
            {
                Line(incoming, "file\t10\t0\t" + file);
                Bytes(incoming, 10);
                Line(incoming, "end");
            }
            Line(incoming, "done");
            DownloadProgress p = incoming.Progress;
            Check("name too long for the move: only that file fails", p.State == DownloadState.Done
                && p.Failed.SequenceEqual(new[] { stem + ".bin" }) && File.Exists(Path.Combine(to, "after.bin"))
                && !Names(to).Any(n => n.EndsWith(".part", StringComparison.Ordinal)));
        }
    }

    static void OneFile(Incoming incoming, string name, long ticks = 0)
    {
        Line(incoming, "file\t10\t" + ticks + "\t" + name);
        Bytes(incoming, 10);
        Line(incoming, "end");
    }

    // The name fits into the folder, with ".part" it does not.
    static void LongPartName(string to)
    {
        string name = new string('z', 259 - to.Length - 1 - ".bin".Length) + ".bin";
        using (Incoming incoming = Receiving(to, 2, 20))
        {
            Line(incoming, "file\t10\t0\t" + name);
            Check("name too long for the part: another name for it", Names(to).SequenceEqual(new[] { "download.part" }));
            Bytes(incoming, 10);
            Line(incoming, "end");
            OneFile(incoming, "after.bin");
            Line(incoming, "done");
            Check("name too long for the part: the file arrives", incoming.Progress.State == DownloadState.Done
                && incoming.Progress.Failed.Count == 0 && Names(to).SequenceEqual(new[] { "after.bin", name }));
        }
    }

    // The first file cannot be moved or deleted, as if a virus scanner kept it. The folder takes others.
    static void OneFileBlocked(string to)
    {
        string part = Path.Combine(to, "blocked.bin.part");
        SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
        var noDelete = new FileSystemAccessRule(user, FileSystemRights.Delete, AccessControlType.Deny);
        var noDeleteInside = new FileSystemAccessRule(user, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny);
        DirectorySecurity folder = Directory.GetAccessControl(to);
        folder.AddAccessRule(noDeleteInside);
        Directory.SetAccessControl(to, folder);
        try
        {
            using (Incoming incoming = Receiving(to, 2, 20))
            {
                Line(incoming, "file\t10\t0\tblocked.bin");
                FileSecurity file = File.GetAccessControl(part);
                file.AddAccessRule(noDelete);
                File.SetAccessControl(part, file);
                Bytes(incoming, 10);
                Line(incoming, "end");
                OneFile(incoming, "after.bin");
                Line(incoming, "done");
                DownloadProgress p = incoming.Progress;
                Check("blocked: only that file fails", p.State == DownloadState.Done && p.Failed.SequenceEqual(new[] { "blocked.bin" }));
                Check("blocked: the next one arrives, nothing else is left", Names(to).SequenceEqual(new[] { "after.bin", "blocked.bin.part" }));
            }
        }
        finally
        {
            // Or the folder of the tests could not be deleted.
            folder = Directory.GetAccessControl(to);
            folder.RemoveAccessRule(noDeleteInside);
            Directory.SetAccessControl(to, folder);
        }
    }

    // Read-only, the file refuses a time that is set by its path, as while a virus scanner has it open.
    static void TimeOnTheOpenFile(string to)
    {
        var time = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        string file = Path.Combine(to, "a.bin");
        using (Incoming incoming = Receiving(to, 1, 10))
        {
            Line(incoming, "file\t10\t" + time.Ticks + "\ta.bin");
            Bytes(incoming, 10);
            File.SetAttributes(file + ".part", FileAttributes.ReadOnly);
            Line(incoming, "end");
            Line(incoming, "done");
            Check("time: set before the file is closed", File.Exists(file) && File.GetLastWriteTimeUtc(file) == time);
        }
        foreach (string left in Directory.GetFiles(to)) File.SetAttributes(left, FileAttributes.Normal);
    }

    static void ThreadThatDoesNotStart()
    {
        var download = new Download(() => 0) { Launch = t => { throw new OutOfMemoryException("No memory."); } };
        download.Start();
        DownloadProgress p = download.Progress;
        Check("thread: one that does not start ends the download", p.State == DownloadState.NotStarted && p.Error == "No memory.");
        download.Stop();
        Check("thread: the state stays", download.Progress.State == DownloadState.NotStarted);
    }

    static void NoDialogThere()
    {
        using (var incoming = new Incoming(() => 0))
        {
            incoming.Opened(0);
            Line(incoming, "error");
            incoming.Cancel();
            Check("end: the dialog could not be shown", incoming.Progress.State == DownloadState.NoDialog
                && incoming.Over && incoming.Tick(0).Count == 0);
        }
    }

    static void BrokenFiles(string to)
    {
        using (Incoming incoming = Receiving(to, 6, 600000))
        {
            string part = Path.Combine(to, "half.bin.part");
            Line(incoming, "file\t100000\t0\thalf.bin");
            Bytes(incoming, 50000);
            Check("broken: the part has its full length", File.Exists(part) && new FileInfo(part).Length == 100000);
            Line(incoming, "failed\thalf.bin");
            DownloadProgress p = incoming.Progress;
            Check("broken: a failed file leaves nothing", Names(to).Length == 0 && p.Failed.SequenceEqual(new[] { "half.bin" })
                && p.FilesDone == 1 && p.BytesDone == 100000);

            Line(incoming, "file\t100000\t0\tshort.bin");
            Bytes(incoming, 99999);
            Line(incoming, "end");
            Line(incoming, "file\t100000\t0\tlong.bin");
            Bytes(incoming, 100001);
            Line(incoming, "end");
            Line(incoming, "failed\tnever.bin");
            Check("broken: too little or too much is failed", Names(to).Length == 0 && incoming.Progress.Failed
                .SequenceEqual(new[] { "half.bin", "short.bin", "long.bin", "never.bin" }) && incoming.Progress.BytesDone == 300000);

            Bytes(incoming, 200000);        // outside a file
            Check("broken: data outside a file is counted only", Names(to).Length == 0 && incoming.Progress.BytesDone == 300000
                && incoming.Tick(0).Contains("ack\t450000"));

            Line(incoming, "file\t3\t-5\tearly.bin");
            Bytes(incoming, 3);
            Line(incoming, "end");
            Line(incoming, "file\t3\t9223372036854775807\tlate.bin");
            Bytes(incoming, 3);
            Line(incoming, "end");
            Check("broken: a time that makes no sense is ignored", Names(to).SequenceEqual(new[] { "early.bin", "late.bin" }));

            Line(incoming, "file\t10\t0\topen.bin");
            Line(incoming, "done");
            Check("broken: a file without an end at done", incoming.Progress.Failed.Last() == "open.bin"
                && incoming.Progress.BytesDone == 600000 && Names(to).Length == 2);
        }
    }

    static void Pausing(string from, string to)
    {
        const int size = 3 * 1048576;
        string big = Make(from, "big.bin", size);
        using (var t = new Transfer())
        {
            t.Pick(big);
            t.Incoming.Start(to);
            while (t.Incoming.Progress.BytesDone < 300000 && t.Step()) { }
            t.Incoming.Paused = true;
            long at = t.Incoming.Progress.BytesDone;
            int said = t.Said.Count;
            t.Pump();
            long got = t.Incoming.Progress.BytesDone;
            Check("pause: the sender stops within the window", got > at && got <= at + FileFrame.WindowBytes && got < size);
            Check("pause: no ack", t.Incoming.Paused && t.Said.Count == said);
            bool alive = true;
            for (int i = 1; i <= 7; i++)
            {
                t.Now = i * 10000;
                t.Sender.Now = t.Now;
                alive &= t.Incoming.Tick(t.Now).SequenceEqual(new[] { "beat" });
                t.Sender.Say("beat");
                alive &= t.Step() && !t.Incoming.Dead(t.Now);
            }
            Check("pause: beats go on past 60 s", alive && !t.Sender.Returned(100) && t.State == DownloadState.Receiving);
            t.Incoming.Paused = false;
            IList<string> next = t.Say(t.Incoming.Tick(t.Now));
            Check("pause: the held ack goes out at once", next.Count == 1 && next[0].StartsWith("ack\t", StringComparison.Ordinal));
            t.Pump();
            Check("pause: all arrives after resuming", t.State == DownloadState.Done && Same(big, Path.Combine(to, "big.bin")));
        }
    }

    static void Cancelling(string from, string to)
    {
        string first = Make(from, "first.bin", 40000), second = Make(from, "second.bin", 3 * 1048576);
        using (var t = new Transfer())
        {
            t.Pick(first, second);
            t.Incoming.Start(to);
            while (t.Incoming.Progress.BytesDone < 300000 && t.Step()) { }
            string part = Path.Combine(to, "second.bin.part");
            t.Incoming.Cancel();
            t.Incoming.Cancel();
            DateTime written = File.GetLastWriteTimeUtc(part);
            long length = new FileInfo(part).Length;
            Check("cancel: said once", t.Say(t.Incoming.Tick(0)).SequenceEqual(new[] { "cancel" }) && t.Incoming.Tick(20000).Count == 0);
            long done = t.Incoming.Progress.BytesDone;
            t.Pump();
            Line(t.Incoming, "end");
            Line(t.Incoming, "file\t0\t0\tafter.bin");
            Line(t.Incoming, "end");
            Line(t.Incoming, "done");
            Check("cancel: nothing more is written", t.State == DownloadState.Cancelled && t.Incoming.Progress.BytesDone == done
                && Names(to).SequenceEqual(new[] { "first.bin", "second.bin.part" }) && File.GetLastWriteTimeUtc(part) == written
                && new FileInfo(part).Length == length);
            t.Incoming.Dispose();
            Check("cancel: the finished file stays, the part is gone", Names(to).SequenceEqual(new[] { "first.bin" })
                && Same(first, Path.Combine(to, "first.bin")) && t.State == DownloadState.Cancelled);
        }
    }

    static void Silent(string to)
    {
        var incoming = new Incoming(() => 0);
        incoming.Opened(0);
        Check("silent: not yet", !incoming.Dead(29999));
        Check("silent: 30 s", incoming.Dead(30000));
        incoming.Dispose();
        Check("silent: no channel if the plugin never spoke", incoming.Progress.State == DownloadState.NoChannel);

        incoming = Receiving(to, 1, 100);
        Line(incoming, "file\t100\t0\tx.bin");
        Bytes(incoming, 50);
        Check("silent: dead 30 s after the last message", !incoming.Dead(29999) && incoming.Dead(30000) && Names(to).Length == 1);
        incoming.Dispose();
        Check("silent: lost, and the part is gone", incoming.Progress.State == DownloadState.Lost && Names(to).Length == 0);

        // The clock is asked when a message has been dealt with: it stands for a disk that took 40 s.
        Incoming slow = null;
        bool deadAtWork = true;
        slow = new Incoming(() =>
        {
            deadAtWork = slow.Dead(100000);
            return 40000;
        });
        slow.Opened(0);
        slow.Received(FileFrame.Line("beat"), 0);
        Check("silent: not dead while a message is at work", !deadAtWork);
        Check("silent: the time counts anew after it", !slow.Dead(69999) && slow.Dead(70000));
        slow.Dispose();
    }

    static void Endings(string from, string to)
    {
        string one = Make(from, "one.bin", 100);
        using (var t = new Transfer())
        {
            t.Pick(one);
            t.Incoming.Start(Path.Combine(to, "missing"));
            t.Pump();
            DownloadProgress p = t.Incoming.Progress;
            Check("disk: a folder that does not exist", p.State == DownloadState.DiskError && !string.IsNullOrEmpty(p.Error));
            Check("disk: cancel is said", t.Said.Last(l => l != "beat") == "cancel" && t.Sender.Returned());
            t.Incoming.Cancel();
            t.Incoming.Dispose();
            Check("disk: the state stays", t.State == DownloadState.DiskError && Names(to).Length == 0);
        }
        using (Incoming incoming = Receiving(to, 1, 1L << 60))
        {
            Line(incoming, "file\t" + (1L << 60) + "\t0\thuge.bin");
            Check("disk: full at once, and no part is left", incoming.Progress.State == DownloadState.DiskError
                && Names(to).Length == 0 && incoming.Tick(0).SequenceEqual(new[] { "cancel" }));
        }
        foreach (string answer in new[] { "none", "busy" })
            using (var incoming = new Incoming(() => 0))
            {
                incoming.Opened(0);
                Line(incoming, answer);
                incoming.Cancel();
                Check("end: " + answer, incoming.Progress.State == (answer == "none" ? DownloadState.Nothing : DownloadState.Busy)
                    && incoming.Tick(0).Count == 0);
            }
        using (Incoming incoming = Receiving(to, 0, 0))
        {
            Line(incoming, "done");
            incoming.Cancel();
            incoming.Dispose();
            Check("end: done stays done", incoming.Progress.State == DownloadState.Done);
        }
    }
}
