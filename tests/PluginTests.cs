using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using ClipPlugin;
using Microsoft.Win32;

static partial class Tests
{
    // Its writes wait while Open is not set.
    class SlowChannel : IWTSVirtualChannel
    {
        public readonly ManualResetEventSlim Open = new ManualResetEventSlim(), Waiting = new ManualResetEventSlim();
        public int Writes;

        public int Write(uint size, IntPtr buffer, IntPtr reserved)
        {
            Interlocked.Increment(ref Writes);
            Waiting.Set();
            Open.Wait(5000);
            return 0;
        }

        public int Close() { return 0; }
    }

    // Refuses the write with this number, counted from 1. That one waits until Open is set.
    class RefusingChannel : IWTSVirtualChannel
    {
        public readonly ManualResetEventSlim Open = new ManualResetEventSlim();
        public readonly List<string> Taken = new List<string>();
        public int Refuse, With = unchecked((int)0x80004005);       // E_FAIL
        int writes;

        public int Write(uint size, IntPtr buffer, IntPtr reserved)
        {
            if (Interlocked.Increment(ref writes) == Refuse)
            {
                Open.Wait(5000);
                return With;
            }
            byte[] data = new byte[size];
            Marshal.Copy(buffer, data, 0, data.Length);
            lock (Taken) Taken.Add(Encoding.UTF8.GetString(data));
            return 0;
        }

        public int Close() { return 0; }

        public string All { get { lock (Taken) return string.Join(",", Taken); } }
    }

    static int Say(ChannelCallback callback, string line)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(line);
        IntPtr data = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, data, bytes.Length);
            return callback.OnDataReceived((uint)bytes.Length, data);
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    static void ReplyTests()
    {
        var slow = new SlowChannel();
        var callback = new ChannelCallback(slow, new Channels(), new ClipSender(), Stopwatch.StartNew(), e => { });
        Say(callback, "beat");
        bool waits = slow.Waiting.Wait(2000);
        for (int i = 0; i < 1000; i++) Say(callback, "beat");
        slow.Open.Set();
        Within(2000, () => slow.Writes >= 2);
        Thread.Sleep(200);          // any more would come now
        Check("beats: one answer waits, however many come", waits && slow.Writes == 2);
        Say(callback, "beat");
        Check("beats: answered again after that", Within(2000, () => slow.Writes == 3));

        // A thread that cannot be started, once.
        Action<ThreadStart> none = run => { throw new OutOfMemoryException(); };
        var queue = new ReplyQueue();
        Action<ThreadStart> start = queue.Start;
        queue.Start = none;
        bool thrown = false;
        int written = 0;
        try { queue.Add(() => written += 1); }
        catch (OutOfMemoryException) { thrown = true; }
        queue.Start = start;
        queue.Add(() => written += 10);
        Check("replies: go on after a thread that did not start", thrown && Within(2000, () => written == 10));

        callback.Replies.Start = none;
        bool refused = Say(callback, "beat") != 0;
        callback.Replies.Start = start;
        Say(callback, "beat");
        Check("beats: go on after a thread that did not start", refused && Within(2000, () => slow.Writes == 4));

        using (var s = new Sending())
        {
            s.Say("pick");
            Within(2000, () => s.Picks == 1);
            s.Outgoing.Replies.Start = none;
            thrown = false;
            try { s.Say("beat"); }
            catch (OutOfMemoryException) { thrown = true; }
            s.Outgoing.Replies.Start = start;
            s.Say("anything");
            Check("beats: also on the files' channel", thrown && s.Next() == "beat");
        }
    }

    // mstsc refuses the second of three chunks. The next copy already waits behind them.
    static void RefusedTests()
    {
        foreach (bool closes in new[] { false, true })
        {
            string where = closes ? "refused as the channel closes: " : "refused: ";
            var channels = new Channels();
            var sender = new ClipSender();
            var channel = new RefusingChannel { Refuse = 2 };
            int logged = 0;
            var callback = new ChannelCallback(channel, channels, sender, Stopwatch.StartNew(), e => Interlocked.Increment(ref logged));
            Say(callback, "hello\t1");
            sender.Plan("same", 0);
            channels.Broadcast(new[] { "clip\t1\t1\t3\ta", "clip\t1\t2\t3\tb", "clip\t1\t3\t3\tc", "clip\t2\t1\t1\td" }, 0);
            if (closes) callback.OnClose();
            channel.Open.Set();
            Within(5000, () => channel.All.EndsWith("d", StringComparison.Ordinal));
            Check(where + "the rest of that copy is not sent, the next copy is",
                channel.All == "clip\t1\t1\t3\ta,clip\t2\t1\t1\td");
            Check(where + (closes ? "not logged" : "logged"), logged == (closes ? 0 : 1));
            Check(where + "the text copied again is sent again", sender.Plan("same", 1).Count == 1);
        }

        // What COM says of an mstsc that was killed: OnClose never comes.
        foreach (int code in new[] { unchecked((int)0x800706BA), unchecked((int)0x800706BE), unchecked((int)0x80010108) })
        {
            var channels = new Channels();
            var sender = new ClipSender();
            var channel = new RefusingChannel { Refuse = 1, With = code };
            int logged = 0;
            var callback = new ChannelCallback(channel, channels, sender, Stopwatch.StartNew(), e => Interlocked.Increment(ref logged));
            Say(callback, "hello\t1");
            sender.Plan("same", 0);
            channels.Broadcast(new[] { "clip\t1\t1\t1\ta" }, 0);
            channel.Open.Set();
            string where = "mstsc killed, 0x" + code.ToString("X8") + ": ";
            Check(where + "the channel is dropped", Within(2000, () => channels.Live(0) == 0));
            Thread.Sleep(1200);         // a closed channel is waited for this long before the log
            Check(where + "not logged", logged == 0);
            Check(where + "a repeat for the others is still one", sender.Plan("same", 1).Count == 0);
        }
    }

    static void PluginTests()
    {
        ReplyTests();
        RefusedTests();
        using (Process own = Process.GetCurrentProcess())
            Check("needed: only by the mstsc of this session", ClipPlugin.Program.Running(own.ProcessName, own.SessionId)
                && !ClipPlugin.Program.Running(own.ProcessName, own.SessionId + 1000));

        // A key of our own, so that a real registration stays as it is.
        const string root = @"Software\rdp-clip-test";
        Check("register: not the notifier's", new Guid(Registration.Clsid) != new Guid("8B33E0A8-DA17-4AD2-A957-F709E39049F8")
            && Registration.AddInKey.EndsWith(@"\RdpClip") && Registration.ChannelName == "rdp-clip");
        try
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(root))
            {
                Registration.Apply(key, @"C:\a b\clip-plugin.exe");
                using (RegistryKey addIn = key.OpenSubKey(Registration.AddInKey))
                using (RegistryKey server = key.OpenSubKey(Registration.ClsidKey + @"\LocalServer32"))
                    Check("register: both keys", (string)addIn.GetValue("Name") == Registration.Clsid
                        && (string)server.GetValue(null) == "\"C:\\a b\\clip-plugin.exe\"");
                Registration.Remove(key);
                Check("register: both removed", key.OpenSubKey(Registration.AddInKey) == null && key.OpenSubKey(Registration.ClsidKey) == null);
                Registration.Remove(key);       // nothing there: no exception
            }
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(root, false); }

        var channels = new Channels();
        var a = new List<string>(); var b = new List<string>();
        object one = new object(), bad = new object(), two = new object();
        Check("channels: none at first", channels.Live(0) == 0);
        Check("channels: new, then known", channels.Heard(one, a.Add, 0) && !channels.Heard(one, a.Add, 1));
        channels.Heard(bad, l => { throw new Exception(); }, 1);
        channels.Heard(two, b.Add, 30000);
        channels.Broadcast(new[] { "x", "y" }, 30000);
        Check("channels: one that fails does not stop the others", string.Join(",", a) == "x,y" && string.Join(",", b) == "x,y");
        Check("channels: silent for 60 s", channels.Live(60000) == 3 && channels.Live(60001) == 1);
        channels.Broadcast(new[] { "z" }, 60001);
        Check("channels: a silent one gets nothing", a.Count == 2 && b.Count == 3);
        Check("channels: heard again, it counts as new", channels.Heard(one, a.Add, 60002) && channels.Live(60002) == 2);
        channels.Drop(one); channels.Drop(two); channels.Drop(two);
        Check("channels: dropped", channels.Live(60002) == 0);

        var sender = new ClipSender();
        var callback = new ChannelCallback(null, channels, sender, Stopwatch.StartNew(), e => { });
        sender.Plan("t", 0);
        IntPtr data = Marshal.StringToHGlobalAnsi("hello\t1");
        try { callback.OnDataReceived(7, data); }
        finally { Marshal.FreeHGlobal(data); }
        Check("channel: a new one gets a repeated text again", sender.Plan("t", 1).Count == 1);
        callback.OnClose();

        // A file of our own, so that the real log stays as it is.
        string log = Path.Combine(Path.GetTempPath(), "rdp-clip-test-" + Guid.NewGuid() + ".log");
        try
        {
            Action<Exception> failed = ClipPlugin.Program.FirstTo(log);
            try { throw new InvalidOperationException("copied text"); }
            catch (Exception e) { failed(e); }
            string written = File.ReadAllText(log);
            Check("log: the type and the stack, not the message", written.Contains("System.InvalidOperationException")
                && written.Contains("PluginTests") && !written.Contains("copied text"));
            failed(new ArgumentException());
            Check("log: only the first failure", File.ReadAllText(log) == written);
        }
        finally { File.Delete(log); }
        ClipPlugin.Program.FirstTo(Path.Combine(log, "no such folder"))(new Exception());    // no exception
    }
}
