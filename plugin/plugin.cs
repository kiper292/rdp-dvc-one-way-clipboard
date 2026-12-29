// The main PC side of the one-way clipboard: sends text over the RDP channel.
// mstsc starts clip-plugin.exe through COM when it connects. By hand:
//   clip-plugin.exe register
//   clip-plugin.exe unregister
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClipPlugin
{
    // The COM interfaces of the RDP client, from tsvirtualchannels.h.
    [ComImport, ComVisible(true), Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IClassFactory
    {
        [PreserveSig] int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance);
        [PreserveSig] int LockServer([MarshalAs(UnmanagedType.Bool)] bool locked);
    }

    [ComImport, ComVisible(true), Guid("A1230201-1439-4E62-A414-190D0AC3D40E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSPlugin
    {
        [PreserveSig] int Initialize([MarshalAs(UnmanagedType.Interface)] IWTSVirtualChannelManager manager);
        [PreserveSig] int Connected();
        [PreserveSig] int Disconnected(uint code);
        [PreserveSig] int Terminated();
    }

    [ComImport, ComVisible(true), Guid("A1230205-D6A7-11D8-B9FD-000BDBD1F198"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSVirtualChannelManager
    {
        [PreserveSig] int CreateListener(
            [MarshalAs(UnmanagedType.LPStr)] string channelName,
            uint flags,
            [MarshalAs(UnmanagedType.Interface)] IWTSListenerCallback callback,
            [MarshalAs(UnmanagedType.Interface)] out IWTSListener listener);
    }

    [ComImport, ComVisible(true), Guid("A1230206-9A39-4D58-8674-CDB4DFF4E73B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSListener
    {
        [PreserveSig] int GetConfiguration([MarshalAs(UnmanagedType.Interface)] out object propertyBag);
    }

    [ComImport, ComVisible(true), Guid("A1230203-D6A7-11D8-B9FD-000BDBD1F198"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSListenerCallback
    {
        [PreserveSig] int OnNewChannelConnection(
            [MarshalAs(UnmanagedType.Interface)] IWTSVirtualChannel channel,
            [MarshalAs(UnmanagedType.BStr)] string data,
            [MarshalAs(UnmanagedType.Bool)] out bool accept,
            [MarshalAs(UnmanagedType.Interface)] out IWTSVirtualChannelCallback callback);
    }

    [ComImport, ComVisible(true), Guid("A1230207-D6A7-11D8-B9FD-000BDBD1F198"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSVirtualChannel
    {
        [PreserveSig] int Write(uint size, IntPtr buffer, IntPtr reserved);
        [PreserveSig] int Close();
    }

    [ComImport, ComVisible(true), Guid("A1230204-D6A7-11D8-B9FD-000BDBD1F198"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSVirtualChannelCallback
    {
        [PreserveSig] int OnDataReceived(uint size, IntPtr buffer);
        [PreserveSig] int OnClose();
    }

    // The writes of one channel on their way to mstsc, in order. It might not serve one made inside a
    // COM callback until the callback returns, so the callbacks only queue them. A thread of its own
    // writes: a write that blocks must not hold up another channel. The thread ends when nothing is
    // left to write.
    public class ReplyQueue
    {
        readonly Queue<Action> writes = new Queue<Action>();    // also the lock
        bool writing;                                           // a thread is at work on them

        internal Action<ThreadStart> Start = run =>
        {
            Thread writer = new Thread(run) { IsBackground = true };
            writer.SetApartmentState(ApartmentState.MTA);
            writer.Start();
        };

        // Throws if no thread can be started. Nothing is queued then, and the next call tries again.
        public void Add(Action write)
        {
            lock (writes)
            {
                if (!writing)
                {
                    Start(Run);         // it waits for the lock
                    writing = true;
                }
                writes.Enqueue(write);
            }
        }

        void Run()
        {
            while (true)
            {
                Action write;
                lock (writes)
                {
                    if (writes.Count == 0)
                    {
                        writing = false;
                        return;
                    }
                    write = writes.Dequeue();
                }
                // A channel that is gone needs no answer: the receiver asks again on the next one.
                try { write(); }
                catch (Exception) { }
            }
        }
    }

    // The open channels of all mstsc connections. Safe to call from any thread.
    class Channels
    {
        const long SilentAfter = 60000;     // the receiver beats every 10 s

        class Entry
        {
            public Action<string> Write;
            public long Heard;
        }

        readonly Dictionary<object, Entry> open = new Dictionary<object, Entry>();     // also the lock

        // Notes a sign of life. True if the channel was not in the list.
        public bool Heard(object channel, Action<string> write, long now)
        {
            lock (open)
            {
                Entry entry;
                if (open.TryGetValue(channel, out entry))
                {
                    entry.Heard = now;
                    return false;
                }
                open.Add(channel, new Entry { Write = write, Heard = now });
                return true;
            }
        }

        public void Drop(object channel)
        {
            lock (open) open.Remove(channel);
        }

        public int Live(long now)
        {
            lock (open)
            {
                Prune(now);
                return open.Count;
            }
        }

        public void Broadcast(IList<string> lines, long now)
        {
            List<Entry> live;
            lock (open)
            {
                Prune(now);
                live = new List<Entry>(open.Values);
            }
            // Not under the lock of the list: a write must not hold up the other callers.
            foreach (Entry channel in live)
            {
                try
                {
                    foreach (string line in lines) channel.Write(line);
                }
                catch (Exception) { }
            }
        }

        void Prune(long now)
        {
            var silent = new List<object>();
            foreach (KeyValuePair<object, Entry> channel in open)
                if (now - channel.Value.Heard >= SilentAfter) silent.Add(channel.Key);
            foreach (object channel in silent) open.Remove(channel);
        }
    }

    // COM makes one of these for each mstsc.
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public class Plugin : IWTSPlugin, IWTSListenerCallback
    {
        readonly Channels channels;
        readonly ClipSender sender;
        readonly Stopwatch clock;
        readonly Action<Exception> textFailed, filesFailed;

        internal Plugin(Channels channels, ClipSender sender, Stopwatch clock, Action<Exception> textFailed,
            Action<Exception> filesFailed)
        {
            this.textFailed = textFailed;
            this.filesFailed = filesFailed;
            this.channels = channels;
            this.sender = sender;
            this.clock = clock;
        }

        public int Initialize(IWTSVirtualChannelManager manager)
        {
            int result;
            try
            {
                IWTSListener listener;
                result = manager.CreateListener(Registration.ChannelName, 0, this, out listener);
            }
            catch (Exception) { return Com.Fail; }
            // Files are extra: without them text is served all the same.
            try
            {
                IWTSListener listener;
                Marshal.ThrowExceptionForHR(manager.CreateListener(
                    FileFrame.ChannelName, 0, new FileListener(clock, filesFailed), out listener));
            }
            catch (Exception e) { filesFailed(e); }
            return result;
        }

        public int Connected() { return Com.Ok; }
        public int Disconnected(uint code) { return Com.Ok; }
        public int Terminated() { return Com.Ok; }

        public int OnNewChannelConnection(IWTSVirtualChannel channel, string data, out bool accept,
            out IWTSVirtualChannelCallback callback)
        {
            accept = false;
            callback = null;
            try
            {
                callback = new ChannelCallback(channel, channels, sender, clock, textFailed);
                accept = true;
                return Com.Ok;
            }
            catch (Exception) { return Com.Fail; }
        }
    }

    // One per open channel.
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public class ChannelCallback : IWTSVirtualChannelCallback
    {
        readonly IWTSVirtualChannel channel;
        readonly Channels channels;
        readonly ClipSender sender;
        readonly Stopwatch clock;
        internal readonly ReplyQueue Replies = new ReplyQueue();
        readonly Action<Exception> failed;
        readonly ManualResetEventSlim closed = new ManualResetEventSlim();
        int answering;                          // 1: an answer to a beat is queued
        int lost;                               // id of the copy that mstsc has refused; the writer's
        const uint MessageLimit = 4000;         // in bytes; no line of the receiver is as long

        internal ChannelCallback(IWTSVirtualChannel channel, Channels channels, ClipSender sender, Stopwatch clock,
            Action<Exception> failed)
        {
            this.channel = channel;
            this.channels = channels;
            this.sender = sender;
            this.clock = clock;
            this.failed = failed;
        }

        public int OnDataReceived(uint size, IntPtr buffer)
        {
            try
            {
                if (size > MessageLimit) return Com.Ok;
                byte[] data = new byte[size];
                Marshal.Copy(buffer, data, 0, data.Length);
                string line = Encoding.UTF8.GetString(data);
                // A receiver that is new here may not have the last text: copied again, it is sent again.
                if (channels.Heard(this, Reply, clock.ElapsedMilliseconds)) sender.Forget();
                if (line == "beat") Answer();
                return Com.Ok;
            }
            catch (Exception) { return Com.Fail; }
        }

        public int OnClose()
        {
            try
            {
                closed.Set();
                channels.Drop(this);
                return Com.Ok;
            }
            catch (Exception) { return Com.Fail; }
        }

        void Reply(string line)
        {
            Replies.Add(() => Send(line));
        }

        // The rest of a copy is of no use once a part of it was refused. Only the log can tell of it.
        void Send(string line)
        {
            int id, seq, total;
            string text;
            bool chunk = ClipFrame.TryParse(line, out id, out seq, out total, out text);
            if (chunk && id == lost) return;
            try { Write(line); }
            catch (Exception e)
            {
                if (chunk) lost = id;
                if (Com.IsGone(e.HResult))
                {
                    channels.Drop(this);        // mstsc was killed: OnClose will not come
                    return;
                }
                sender.Forget();                // copied again, it is sent again
                // A connection that ends is no error, but its writes can fail before OnClose comes.
                if (!closed.Wait(1000)) failed(e);
            }
        }

        // At most one answer waits, however many beats come: a program in the remote session can send
        // them faster than they are answered.
        void Answer()
        {
            if (Interlocked.Exchange(ref answering, 1) == 1) return;
            try
            {
                Replies.Add(() =>
                {
                    Interlocked.Exchange(ref answering, 0);     // it answers all that have come
                    Write("beat");
                });
            }
            catch (Exception)
            {
                Interlocked.Exchange(ref answering, 0);
                throw;
            }
        }

        void Write(string line)
        {
            byte[] data = Encoding.UTF8.GetBytes(line);
            IntPtr buffer = Marshal.AllocHGlobal(data.Length);
            try
            {
                Marshal.Copy(data, 0, buffer, data.Length);
                Marshal.ThrowExceptionForHR(channel.Write((uint)data.Length, buffer, IntPtr.Zero));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public class Factory : IClassFactory
    {
        readonly Channels channels;
        readonly ClipSender sender;
        readonly Stopwatch clock;
        readonly Action<Exception> textFailed, filesFailed;

        internal Factory(Channels channels, ClipSender sender, Stopwatch clock, Action<Exception> textFailed,
            Action<Exception> filesFailed)
        {
            this.textFailed = textFailed;
            this.filesFailed = filesFailed;
            this.channels = channels;
            this.sender = sender;
            this.clock = clock;
        }

        public int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance)
        {
            instance = IntPtr.Zero;
            try
            {
                if (outer != IntPtr.Zero) return unchecked((int)0x80040110);    // CLASS_E_NOAGGREGATION
                IntPtr unknown = Marshal.GetIUnknownForObject(new Plugin(channels, sender, clock, textFailed, filesFailed));
                try { return Marshal.QueryInterface(unknown, ref iid, out instance); }
                finally { Marshal.Release(unknown); }
            }
            catch (Exception) { return Com.Fail; }
        }

        public int LockServer(bool locked) { return Com.Ok; }
    }

    static class Com
    {
        public const int Ok = 0;
        public const int Fail = unchecked((int)0x80004005);     // E_FAIL

        // Whether a call failed because the other process is not there any more.
        public static bool IsGone(int result)
        {
            return result == unchecked((int)0x800706BA)         // RPC_S_SERVER_UNAVAILABLE
                || result == unchecked((int)0x800706BE)         // RPC_S_CALL_FAILED
                || result == unchecked((int)0x80010108);        // RPC_E_DISCONNECTED
        }

        [DllImport("ole32.dll")]
        public static extern int CoRegisterClassObject(ref Guid clsid,
            [MarshalAs(UnmanagedType.IUnknown)] object factory, int context, int flags, out int cookie);
        [DllImport("ole32.dll")] public static extern int CoResumeClassObjects();
        [DllImport("ole32.dll")] public static extern int CoSuspendClassObjects();
        [DllImport("ole32.dll")] public static extern int CoRevokeClassObject(int cookie);
    }

    // What makes mstsc load the plugin. The keys are below HKCU.
    static class Registration
    {
        public const string ChannelName = "rdp-clip";
        public const string Clsid = "{6F448C2D-7088-464F-9093-EC9CC01F9ADF}";
        public const string AddInKey = @"Software\Microsoft\Terminal Server Client\Default\AddIns\RdpClip";
        public const string ClsidKey = @"Software\Classes\CLSID\" + Clsid;

        public static void Apply(RegistryKey root, string exe)
        {
            using (RegistryKey key = root.CreateSubKey(ClsidKey + @"\LocalServer32"))
                key.SetValue(null, "\"" + exe + "\"");
            using (RegistryKey key = root.CreateSubKey(AddInKey))
                key.SetValue("Name", Clsid);
        }

        public static void Remove(RegistryKey root)
        {
            foreach (string key in new[] { AddInKey, ClsidKey })
                root.DeleteSubKeyTree(key, false);
        }
    }

    static class Program
    {
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);

        [MTAThread]
        static int Main(string[] args)
        {
            try
            {
                string command = args.Length == 0 ? "" : args[0];
                if (string.Equals(command, "-Embedding", StringComparison.OrdinalIgnoreCase))
                {
                    string log = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "clip-plugin.log");
                    return Quietly(() => Serve(log), log);
                }
                if (command == "register" && args.Length == 1) return Register();
                if (command == "unregister" && args.Length == 1) return Unregister();
                Show("Usage:\n  clip-plugin.exe register\n  clip-plugin.exe unregister\n\n" +
                    "Once registered, mstsc starts the program by itself.");
            }
            catch (Exception e) { Show(e.Message); }
            return 1;
        }

        static void Show(string text) { MessageBox.Show(text, "clip-plugin"); }

        // For what mstsc started: nobody asked for a window, so an exception goes to the log instead.
        internal static int Quietly(Func<int> serve, string log)
        {
            try { return serve(); }
            catch (Exception e)
            {
                try { File.WriteAllText(log, DateTime.Now + "\r\n" + e); }
                catch (Exception) { }
                return 1;
            }
        }

        // Writes the first failure it gets to the log, and nothing of the later ones. No message: it
        // could hold copied text. Safe to call from any thread.
        internal static Action<Exception> FirstTo(string log)
        {
            int written = 0;
            return e =>
            {
                if (Interlocked.Exchange(ref written, 1) != 0) return;
                try { File.WriteAllText(log, DateTime.Now + "\r\n" + e.GetType().FullName + "\r\n" + e.StackTrace); }
                catch (Exception) { }
            };
        }

        static int Register()
        {
            Registration.Apply(Registry.CurrentUser, Assembly.GetExecutingAssembly().Location);
            return 0;
        }

        static int Unregister()
        {
            Registration.Remove(Registry.CurrentUser);
            return 0;
        }

        // Serves mstsc until there is none left and no channel is open.
        static int Serve(string log)
        {
            Stopwatch clock = Stopwatch.StartNew();
            Guid clsid = new Guid(Registration.Clsid);
            Channels channels = new Channels();
            ClipSender sender = new ClipSender();
            // Files have a log of their own: theirs must not take the place of a later one of the clipboard.
            Action<Exception> filesFailed = FirstTo(Path.Combine(Path.GetDirectoryName(log), "clip-plugin-files.log"));
            Picker.Failed = filesFailed;
            Action<Exception> textFailed = FirstTo(log);
            // Before mstsc is served: a plugin that cannot watch must not look as if it worked.
            using (new ClipboardWatcher(text =>
            {
                long now = clock.ElapsedMilliseconds;
                channels.Broadcast(sender.Plan(text, now), now);
            }, textFailed))
            {
                int cookie;
                // local server, for many clients, suspended until resumed
                Marshal.ThrowExceptionForHR(Com.CoRegisterClassObject(ref clsid,
                    new Factory(channels, sender, clock, textFailed, filesFailed), 4, 1 | 4, out cookie));
                Marshal.ThrowExceptionForHR(Com.CoResumeClassObjects());
                WhileNeeded(channels, clock);
                Com.CoRevokeClassObject(cookie);
            }
            return 0;
        }

        // Returns once no new activation can arrive.
        static void WhileNeeded(Channels channels, Stopwatch clock)
        {
            long look = 60000;                          // when to ask next whether we are still needed
            while (true)
            {
                Thread.Sleep(200);
                try
                {
                    // continuous, and with an open channel the system is required: no idle sleep
                    SetThreadExecutionState(channels.Live(clock.ElapsedMilliseconds) > 0 ? 0x80000001u : 0x80000000u);

                    if (clock.ElapsedMilliseconds < look) continue;
                    look = clock.ElapsedMilliseconds + 5000;
                    if (!Unused(channels, clock.ElapsedMilliseconds)) continue;
                    // No new activation can arrive now; one that did just before shows in the second look.
                    Com.CoSuspendClassObjects();
                    if (Unused(channels, clock.ElapsedMilliseconds)) break;
                    Com.CoResumeClassObjects();
                }
                // A failed pass must not leave a registered plugin that no longer serves. Resuming
                // does no harm if nothing was suspended.
                catch (Exception) { Com.CoResumeClassObjects(); }
            }
        }

        static bool Unused(Channels channels, long now)
        {
            if (channels.Live(now) > 0) return false;
            using (Process own = Process.GetCurrentProcess()) return !Running("mstsc", own.SessionId);
        }

        // In that Windows session only: the mstsc of another user is not served by us.
        internal static bool Running(string name, int session)
        {
            bool any = false;
            foreach (Process p in Process.GetProcessesByName(name))
                using (p) any |= p.SessionId == session;
            return any;
        }
    }
}
