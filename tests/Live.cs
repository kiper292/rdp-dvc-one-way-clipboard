// Plays mstsc on this PC against the real clip-plugin.exe. Run bin\live.exe after build.ps1; it takes
// about a minute and a quarter and unregisters the plugin again; only Windows' own note of the dialog's last
// folder stays in the registry. It uses the clipboard: copy nothing
// while it runs. The clipboard's text is put back; anything else that was on it is lost. The plugin's
// Open dialog appears a few times, twice over an empty window that fills the screen, and is worked by the
// test: leave both alone.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using ClipPlugin;

// What mstsc is to the plugin: the channel manager, the listener and the channel.
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public class FakeMstsc : IWTSVirtualChannelManager, IWTSListener, IWTSVirtualChannel
{
    public readonly BlockingCollection<string> Written = new BlockingCollection<string>();
    public readonly Dictionary<string, IWTSListenerCallback> Callbacks = new Dictionary<string, IWTSListenerCallback>();

    public int CreateListener(string name, uint flags, IWTSListenerCallback callback, out IWTSListener listener)
    {
        Callbacks[name] = callback;
        listener = this;
        return 0;
    }

    public int GetConfiguration(out object propertyBag)
    {
        propertyBag = null;
        return unchecked((int)0x80004001);      // E_NOTIMPL
    }

    public int Write(uint size, IntPtr buffer, IntPtr reserved)
    {
        byte[] data = new byte[size];
        Marshal.Copy(buffer, data, 0, data.Length);
        Written.Add(Encoding.UTF8.GetString(data));     // a BOM would stay in the text and fail the compare
        return 0;
    }

    public int Close() { return 0; }
}

// One channel for files: the messages as they are.
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public class FakeFileChannel : IWTSVirtualChannel
{
    public readonly BlockingCollection<byte[]> Written = new BlockingCollection<byte[]>();
    // The write of this block of data, counted from 1, waits until Release and says so in Held.
    public int HoldAt;
    public bool Gone;           // the writes fail, as on a channel that was closed
    public readonly ManualResetEventSlim Held = new ManualResetEventSlim(), Release = new ManualResetEventSlim();
    int blocks;

    public int Write(uint size, IntPtr buffer, IntPtr reserved)
    {
        byte[] data = new byte[size];
        Marshal.Copy(buffer, data, 0, data.Length);
        if (FileFrame.IsData(data) && Interlocked.Increment(ref blocks) == HoldAt)
        {
            Held.Set();
            Release.Wait(10000);
        }
        if (Gone) return unchecked((int)0x80004005);    // E_FAIL
        Written.Add(data);
        return 0;
    }

    public int Close() { return 0; }
}

// A full-screen window that the plugin takes for mstsc's, by its class. It is in this process, not the plugin's.
class FakeWindow : IDisposable
{
    delegate IntPtr Procedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WindowClass
    {
        public uint Style;
        public Procedure Procedure;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        public string Menu, Name;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClass(ref WindowClass c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowEx(int exStyle, string name, string title, uint style, int x, int y,
        int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);

    static readonly Procedure Default = DefWindowProc;      // kept: Windows calls it as long as the class is there
    public IntPtr Handle;
    readonly Thread thread;
    readonly ManualResetEventSlim up = new ManualResetEventSlim(), end = new ManualResetEventSlim();

    public FakeWindow()
    {
        thread = new Thread(() =>
        {
            WindowClass c = new WindowClass { Procedure = Default, Name = "TscShellContainerClass", Background = new IntPtr(13) };
            RegisterClass(ref c);
            Rectangle screen = Screen.PrimaryScreen.Bounds;
            Handle = CreateWindowEx(0, c.Name, "live.exe plays mstsc", 0x90000000 /* WS_POPUP | WS_VISIBLE */,
                screen.X, screen.Y, screen.Width, screen.Height, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            // With a key held, as if the user had pressed it here: else Windows may refuse. F24 does nothing.
            keybd_event(0x87, 0, 0, UIntPtr.Zero);
            SetForegroundWindow(Handle);
            keybd_event(0x87, 0, 2, UIntPtr.Zero);
            up.Set();
            while (!end.IsSet)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
            DestroyWindow(Handle);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        up.Wait(5000);
    }

    public void Dispose()
    {
        end.Set();
        thread.Join(5000);
    }
}

static class Live
{
    const int Quiet = 1500;                     // well over the plugin's debounce of 150 ms

    static readonly string Exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "clip-plugin.exe");
    static readonly string[] Keys = { Registration.AddInKey, Registration.ClsidKey };
    static int skipped;

    // Of the dialog. A name of this run, so that what Windows notes of the files can be found again.
    const string Title = "The remote PC asks for files: choose what to send";
    static readonly string Mark = "rdp-clip-live-" + Guid.NewGuid().ToString("N");
    static readonly string Folder = Path.Combine(Path.GetTempPath(), Mark);
    static readonly string[] Logs = new[] { "clip-plugin.log", "clip-plugin-files.log" }.Select(name => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), name)).ToArray();

    delegate bool EnumProc(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc each, IntPtr parameter);
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder name, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int size);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, int which);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr window, int which);
    [DllImport("user32.dll")] static extern IntPtr GetDlgItem(IntPtr dialog, int id);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr window, int message, IntPtr wParam, string lParam,
        int flags, int milliseconds, out IntPtr result);

    [DllImport("ole32.dll")]
    static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int context, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out object instance);

    [MTAThread]
    static int Main()
    {
        if (Keys.Any(Exists))
        {
            Console.WriteLine("FAIL the plugin is already registered for this user; nothing was touched");
            return 1;
        }
        string saved = null;                    // the user's clipboard
        try { OnClipboard(() => saved = Clipboard.ContainsText() ? Clipboard.GetText() : null); }
        catch (Exception e)
        {
            Console.WriteLine("FAIL the clipboard cannot be read, so nothing was touched: " + e.Message);
            return 1;
        }
        DateTime start = DateTime.Now.AddSeconds(-1);
        // A log that is there is the user's: it is put back.
        byte[][] logs = Logs.Select(log => File.Exists(log) ? File.ReadAllBytes(log) : null).ToArray();
        try
        {
            Checks(start);
            Console.WriteLine(skipped == 0 ? "all passed" : "passed, " + skipped + " skipped");
            return 0;
        }
        catch (Exception e)
        {
            Console.WriteLine(e.Message);
            return 1;
        }
        finally
        {
            try { Cleanup(start); }
            finally
            {
                RemoveTraces(logs);
                // Last, when no plugin of this run is left to send it anywhere.
                if (string.IsNullOrEmpty(saved)) OnClipboard(Clipboard.Clear);
                else OnClipboard(() => Clipboard.SetText(saved));
            }
        }
    }

    static void Checks(DateTime start)
    {
        int code = Run("register");
        Check("1 register writes both keys", code == 0 && Keys.All(Exists),
            "exit " + code + ", missing: " + string.Join(", ", Keys.Where(k => !Exists(k))));

        IWTSPlugin firstPlugin = Activate();
        List<Process> servers = Started(start);
        Check("2 COM starts one clip-plugin.exe", servers.Count == 1, servers.Count + " processes");
        Process server = servers[0];
        IntPtr handle = server.Handle;          // opened now, so that the exit code can be read later
        FakeMstsc first = new FakeMstsc();
        Listen(firstPlugin, first, "2 it listens on rdp-clip");

        IWTSPlugin secondPlugin = Activate();
        FakeMstsc second = new FakeMstsc();
        Listen(secondPlugin, second, "3 a second plugin listens too");
        servers = Started(start);
        Check("3 both are in the one process", servers.Count == 1 && servers[0].Id == server.Id, servers.Count + " processes");
        IWTSVirtualChannelCallback firstChannel = Accept(first, "3 the first channel is accepted");
        IWTSVirtualChannelCallback secondChannel = Accept(second, "3 the second channel is accepted");
        Send(firstChannel, "hello\t1");
        Beat(firstChannel, first, "3 the first channel gets a beat back");
        Send(secondChannel, "hello\t1");
        Beat(secondChannel, second, "3 the second channel gets a beat back");
        Nothing("3 and nothing else", first, second);

        string text = LongText(200000);
        Copy(text);
        Arrives("4 a long copy reaches the first channel whole", first, text);
        Arrives("4 and the second", second, text);
        Nothing("4 once", first, second);

        using (Bitmap picture = new Bitmap(16, 16))
            OnClipboard(() => Clipboard.SetImage(picture));
        Nothing("5 a picture sends nothing", first, second);
        OnClipboard(Clipboard.Clear);
        Nothing("5 an empty clipboard sends nothing", first, second);
        // Two bytes to a letter: fewer than 1,000,000 characters, one byte too many.
        string big = new string('\u0436', 500000) + "a";
        Copy(big);
        string one = NextWrite(first, 10), other = NextWrite(second, 10);
        Check("5 a text of 1,000,001 bytes sends toobig to each", one == "toobig" && other == "toobig",
            Describe(one) + " and " + Describe(other));
        Nothing("5 one each", first, second);

        text = "again\t\u0435\u0449\u0451";
        Copy(text);
        Arrives("6 a text reaches the first channel", first, text);
        Arrives("6 and the second", second, text);
        Copy(text);
        Nothing("6 set again at once it sends nothing", first, second);
        Thread.Sleep(2500 - Quiet);
        Copy(text);
        Arrives("6 set again after 2.5 s it reaches the first", first, text);
        Arrives("6 and the second", second, text);
        Nothing("6 once", first, second);

        // Both are fresh: it is OnClose that takes the first off the list, not its silence.
        Beat(firstChannel, first, "7 the first channel is still open");
        Beat(secondChannel, second, "7 the second channel is still open");
        Stopwatch silence = Stopwatch.StartNew();
        int hr = Within(10, () => firstChannel.OnClose());
        Check("7 the first channel closes", hr == 0, "0x" + hr.ToString("X8"));
        text = "only the second";
        Copy(text);
        Arrives("7 a copy reaches the second channel", second, text);
        Nothing("7 and not the closed one", first, second);

        Process[] mstsc = Process.GetProcessesByName("mstsc");
        if (mstsc.Length > 0)
        {
            FileChecks(server, first, second);
            Console.WriteLine("skip 8 a real mstsc is running, so the plugin has to stay");
            skipped++;
        }
        else
        {
            FileChecks(server, first, second);
            bool ended = server.WaitForExit(130000);
            int seconds = (int)silence.Elapsed.TotalSeconds;
            // Not sooner than the silent channel is dropped, and with 0: a crash ends a process too.
            Check("8 it ends by itself", ended && seconds >= 55 && server.ExitCode == 0,
                ended ? "exit " + server.ExitCode + " after " + seconds + " s" : "still running");
        }

        code = Run("unregister");
        Check("9 unregister removes both keys", code == 0 && !Keys.Any(Exists),
            "exit " + code + ", left: " + string.Join(", ", Keys.Where(Exists)));
    }

    // The text channel of the second is still open, the first's is closed.
    static void FileChecks(Process server, FakeMstsc first, FakeMstsc second)
    {
        Directory.CreateDirectory(Folder);
        string big = Path.Combine(Folder, Mark + "-big.bin"), empty = Path.Combine(Folder, Mark + "-empty.txt");
        byte[] content = new byte[300000];
        new Random(1).NextBytes(content);
        File.WriteAllBytes(big, content);
        File.WriteAllBytes(empty, new byte[0]);
        string both = "\"" + big + "\" \"" + empty + "\"";

        OverMstsc(server, first);

        FakeFileChannel channel = new FakeFileChannel { HoldAt = 3 };
        IWTSVirtualChannelCallback callback = AcceptFile(first, channel, "F1 a file channel is accepted");
        Send(callback, "pick");
        IntPtr dialog = Dialog(server);
        Check("F1 pick shows a dialog of the plugin with its title", dialog != IntPtr.Zero, "none within 10 s");
        Check("F1 it stays on top", OnTop(dialog), "neither it nor an owner is topmost");

        FakeFileChannel other = new FakeFileChannel();
        IWTSVirtualChannelCallback otherCallback = AcceptFile(second, other, "F2 a second file channel is accepted");
        Send(otherCallback, "pick");
        string line = NextLine(other);
        Check("F2 a second pick meanwhile gives busy", line == "busy", line ?? "nothing");
        Within(10, () => otherCallback.OnClose());

        Choose(dialog, both);
        line = NextLine(channel);
        Check("F3 the two files are offered", line == "files\t2\t300000", line ?? "nothing");

        Send(callback, "go");
        line = NextLine(channel);
        Check("F4 the first file begins", line == FileLine(big, 300000), line ?? "nothing");
        Check("F5 the plugin is in the middle of the file", channel.Held.Wait(10000), "no third block");
        string text = "during a download";
        Copy(text);
        Arrives("F5 a text copied between two blocks arrives", second, text);
        Check("F5 and the file is not complete yet", channel.Written.Count == 2, channel.Written.Count + " messages");
        channel.Release.Set();

        MemoryStream got = new MemoryStream();
        long acked = 0;
        byte[] message;
        while (channel.Written.TryTake(out message, 5000) && FileFrame.IsData(message))
        {
            got.Write(message, 1, message.Length - 1);
            while (got.Length - acked >= FileFrame.AckBytes) Send(callback, "ack\t" + (acked += FileFrame.AckBytes));
            message = null;
        }
        line = message == null ? null : FileFrame.Text(message);
        Check("F4 it arrives byte for byte", line == "end" && got.ToArray().SequenceEqual(content),
            got.Length + " bytes, then " + (line ?? "nothing"));
        string begins = NextLine(channel), ends = NextLine(channel), done = NextLine(channel);
        Check("F4 the empty one too, then done",
            begins == FileLine(empty, 0) && ends == "end" && done == "done", begins + ", " + ends + ", " + done);
        Within(10, () => callback.OnClose());

        channel = new FakeFileChannel();
        callback = AcceptFile(first, channel, "F6 a new channel");
        dialog = Pick(server, callback, "F6 the next pick shows a dialog");
        PostMessage(dialog, 0x111 /* WM_COMMAND */, new IntPtr(2) /* IDCANCEL */, IntPtr.Zero);
        line = NextLine(channel);
        Check("F6 cancel in the dialog gives none", line == "none", line ?? "nothing");
        Within(10, () => callback.OnClose());

        foreach (bool close in new[] { false, true })
        {
            channel = new FakeFileChannel();
            callback = AcceptFile(first, channel, "F6 a new channel");
            Pick(server, callback, "F6 a dialog");
            if (close) Within(10, () => callback.OnClose());
            else Send(callback, "cancel");
            Check("F6 the dialog closes with " + (close ? "OnClose" : "cancel"), Gone(server), "still there after 5 s");
            Check("F6 and nothing is written", NextLine(channel) == null, "a message");
        }

        // Over while the dialog is coming up, or before: none must stay, and the next one must appear.
        foreach (int delay in new[] { 0, 20, 100 })
        {
            channel = new FakeFileChannel();
            callback = AcceptFile(first, channel, "F6 a new channel");
            Send(callback, "pick");
            Thread.Sleep(delay);
            Send(callback, "cancel");
            Thread.Sleep(1000);
            Check("F6 cancel " + delay + " ms after pick leaves no dialog", Gone(server), "one is there");
        }

        channel = new FakeFileChannel { HoldAt = 2 };
        callback = SendBig(server, first, channel, big, "F6 a pick after all that shows a dialog");
        Within(10, () => callback.OnClose());
        channel.Release.Set();                  // the write under way still succeeds
        Check("F6 OnClose in the middle of a file leaves it free", BecomesFree(big), "held after 5 s");
        byte[] begin, block, held, more;
        bool sent = channel.Written.TryTake(out begin, 3000) && channel.Written.TryTake(out block, 3000)
            && channel.Written.TryTake(out held, 3000) && FileFrame.IsData(held);
        Check("F6 and nothing follows the block that was under way",
            sent && !channel.Written.TryTake(out more, 1000), sent ? "more messages" : "not two blocks");

        channel = new FakeFileChannel { HoldAt = 2 };
        callback = SendBig(server, first, channel, big, "F6 one more dialog");
        channel.Gone = true;
        channel.Release.Set();
        Check("F6 a write that fails leaves the file free", BecomesFree(big), "held after 5 s");
        Within(10, () => callback.OnClose());

        string written = string.Join(", ", Logs.Where(log => File.Exists(log)
            && File.GetLastWriteTime(log) >= server.StartTime));
        Check("F6 and none of this is logged", written == "", written);
    }

    // The user works in a full-screen mstsc: the dialog has to come up in front of it and take the keys.
    static void OverMstsc(Process server, FakeMstsc mstsc)
    {
        using (FakeWindow window = new FakeWindow())
        {
            if (!Within(() => GetForegroundWindow() == window.Handle))
            {
                Console.WriteLine("skip F7 the window that plays mstsc does not become the active one");
                skipped++;
                return;
            }
            foreach (bool cancel in new[] { false, true })
            {
                FakeFileChannel channel = new FakeFileChannel();
                IWTSVirtualChannelCallback callback = AcceptFile(mstsc, channel, "F7 a file channel is accepted");
                IntPtr dialog = Pick(server, callback, "F7 a dialog while mstsc is active");
                Check("F7 it takes the keys", Within(() => GetForegroundWindow() == dialog), "another window has them");
                Check("F7 it is in front of mstsc", InFront(dialog, window.Handle), "behind");
                // Tied together, one of the two that hangs would hold up the other.
                Check("F7 it lets go of mstsc", Within(() => !Owners(dialog).Contains(window.Handle)), "still tied to it");
                Check("F7 and is still in front", InFront(dialog, window.Handle) && OnTop(dialog), "behind, or not on top");
                Check("F7 mstsc can be used meanwhile", IsWindowEnabled(window.Handle), "disabled");
                if (cancel) Send(callback, "cancel");
                else PostMessage(dialog, 0x111 /* WM_COMMAND */, new IntPtr(2) /* IDCANCEL */, IntPtr.Zero);
                Check("F7 it closes with " + (cancel ? "cancel" : "its button"), Gone(server), "still there after 5 s");
                Check("F7 and mstsc has the keys again", Within(() => GetForegroundWindow() == window.Handle), "another window has them");
                Within(10, () => callback.OnClose());
            }
        }
    }

    // Whether it comes true within 3 s.
    static bool Within(Func<bool> done)
    {
        Stopwatch wait = Stopwatch.StartNew();
        while (!done())
        {
            if (wait.ElapsedMilliseconds >= 3000) return false;
            Thread.Sleep(20);
        }
        return true;
    }

    // EnumWindows goes from the front to the back.
    static bool InFront(IntPtr window, IntPtr other)
    {
        List<IntPtr> all = new List<IntPtr>();
        EnumWindows((each, parameter) =>
        {
            all.Add(each);
            return true;
        }, IntPtr.Zero);
        return all.Contains(window) && all.IndexOf(window) < all.IndexOf(other);
    }

    static List<IntPtr> Owners(IntPtr window)
    {
        List<IntPtr> all = new List<IntPtr>();
        while ((window = GetWindow(window, 4 /* GW_OWNER */)) != IntPtr.Zero) all.Add(window);
        return all;
    }

    // A download of the big file alone, up to the block whose write is held.
    static IWTSVirtualChannelCallback SendBig(Process server, FakeMstsc mstsc, FakeFileChannel channel,
        string big, string name)
    {
        IWTSVirtualChannelCallback callback = AcceptFile(mstsc, channel, "F6 a new channel");
        IntPtr dialog = Pick(server, callback, name);
        Choose(dialog, "\"" + big + "\"");
        string line = NextLine(channel);
        Check("F6 one file is offered", line == "files\t1\t300000", line ?? "nothing");
        Send(callback, "go");
        Check("F6 the file is being sent", channel.Held.Wait(10000) && !Free(big), "no second block, or not open");
        return callback;
    }

    static bool BecomesFree(string path)
    {
        Stopwatch wait = Stopwatch.StartNew();
        while (!Free(path) && wait.ElapsedMilliseconds < 5000) Thread.Sleep(50);
        return Free(path);
    }

    static IWTSVirtualChannelCallback AcceptFile(FakeMstsc mstsc, FakeFileChannel channel, string name)
    {
        IWTSListenerCallback listener;
        if (!mstsc.Callbacks.TryGetValue(FileFrame.ChannelName, out listener))
            throw new Exception("FAIL " + name + " (got: nobody listens on " + FileFrame.ChannelName + ")");
        bool accept = false;
        IWTSVirtualChannelCallback callback = null;
        int hr = Within(10, () => listener.OnNewChannelConnection(channel, null, out accept, out callback));
        if (hr != 0 || !accept || callback == null) throw new Exception("FAIL " + name + " (got: 0x" + hr.ToString("X8") + ")");
        return callback;
    }

    // Null if nothing comes or it is not a line.
    static string NextLine(FakeFileChannel channel)
    {
        byte[] message;
        return channel.Written.TryTake(out message, 3000) ? FileFrame.Text(message) : null;
    }

    static string FileLine(string path, long size)
    {
        return "file\t" + size + "\t" + File.GetLastWriteTimeUtc(path).Ticks + "\t" + Path.GetFileName(path);
    }

    static bool Free(string path)
    {
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return true;
        }
        catch (IOException) { return false; }
    }

    static IntPtr Pick(Process server, IWTSVirtualChannelCallback channel, string name)
    {
        Send(channel, "pick");
        IntPtr dialog = Dialog(server);
        Check(name, dialog != IntPtr.Zero, "none within 10 s");
        return dialog;
    }

    // The visible dialogs of one process. No other program's window is ever touched.
    static List<IntPtr> Dialogs(Process process)
    {
        List<IntPtr> found = new List<IntPtr>();
        EnumWindows((window, parameter) =>
        {
            int id;
            GetWindowThreadProcessId(window, out id);
            StringBuilder name = new StringBuilder(16);
            if (id == process.Id && IsWindowVisible(window)
                && GetClassName(window, name, name.Capacity) > 0 && name.ToString() == "#32770")
                found.Add(window);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // The Open dialog, once its file name box is there; zero after 10 s.
    static IntPtr Dialog(Process process)
    {
        Stopwatch wait = Stopwatch.StartNew();
        do
        {
            foreach (IntPtr window in Dialogs(process))
            {
                StringBuilder title = new StringBuilder(200);
                GetWindowText(window, title, title.Capacity);
                if (title.ToString() == Title && GetDlgItem(window, 1148) != IntPtr.Zero) return window;
            }
            Thread.Sleep(50);
        }
        while (wait.ElapsedMilliseconds < 10000);
        return IntPtr.Zero;
    }

    static bool Gone(Process process)
    {
        Stopwatch wait = Stopwatch.StartNew();
        while (Dialogs(process).Count > 0)
        {
            if (wait.ElapsedMilliseconds >= 5000) return false;
            Thread.Sleep(50);
        }
        return true;
    }

    static bool OnTop(IntPtr window)
    {
        for (; window != IntPtr.Zero; window = GetWindow(window, 4 /* GW_OWNER */))
            if ((GetWindowLong(window, -20 /* GWL_EXSTYLE */) & 8 /* WS_EX_TOPMOST */) != 0) return true;
        return false;
    }

    // Types into the file name box and presses OK.
    static void Choose(IntPtr dialog, string names)
    {
        Thread.Sleep(300);              // the dialog fills the box as it comes up
        IntPtr result;
        SendMessageTimeout(GetDlgItem(dialog, 1148), 0xC /* WM_SETTEXT */, IntPtr.Zero, names, 2 /* abort if hung */, 5000, out result);
        PostMessage(dialog, 0x111 /* WM_COMMAND */, new IntPtr(1) /* IDOK */, IntPtr.Zero);
    }

    static void RemoveTraces(byte[][] logs)
    {
        try
        {
            for (int i = 0; i < Logs.Length; i++)
                if (logs[i] != null) File.WriteAllBytes(Logs[i], logs[i]);
                else File.Delete(Logs[i]);
            if (Directory.Exists(Folder)) Directory.Delete(Folder, true);
            // The dialog puts what was chosen into the recent files.
            foreach (string link in Directory.GetFiles(Environment.GetFolderPath(Environment.SpecialFolder.Recent), Mark + "*"))
                File.Delete(link);
        }
        catch (Exception e) { Console.WriteLine("cleanup: " + e.Message); }
    }

    static void Cleanup(DateTime start)
    {
        // A check that failed may have left a dialog open.
        foreach (Process p in Started(start))
            foreach (IntPtr dialog in Dialogs(p))
                PostMessage(dialog, 0x10 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
        try { Run("unregister"); }
        catch (Exception e) { Console.WriteLine("cleanup: " + e.Message); }
        foreach (string key in Keys.Where(Exists))
        {
            Console.WriteLine("cleanup: unregister left " + key);
            Registry.CurrentUser.DeleteSubKeyTree(key, false);
        }
        foreach (Process p in Started(start))
        {
            Console.WriteLine("cleanup: ending clip-plugin.exe " + p.Id);
            try { p.Kill(); p.WaitForExit(5000); }
            catch (Exception e) { Console.WriteLine("cleanup: " + e.Message); }
        }
    }

    static void Check(string name, bool ok, string got)
    {
        if (!ok) throw new Exception("FAIL " + name + " (got: " + got + ")");
        Console.WriteLine("ok   " + name);
    }

    static bool Exists(string path)
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(path)) return key != null;
    }

    // The exit code of clip-plugin.exe. A message box would keep it open, so it gets 30 seconds.
    static int Run(string arguments)
    {
        using (Process p = Process.Start(new ProcessStartInfo(Exe, arguments) { UseShellExecute = false }))
        {
            if (p.WaitForExit(30000)) return p.ExitCode;
            p.Kill();
            p.WaitForExit(5000);
            return -1;
        }
    }

    // The processes of our clip-plugin.exe that began during this run.
    static List<Process> Started(DateTime start)
    {
        List<Process> found = new List<Process>();
        foreach (Process p in Process.GetProcessesByName("clip-plugin"))
        {
            try
            {
                if (string.Equals(p.MainModule.FileName, Exe, StringComparison.OrdinalIgnoreCase) && p.StartTime >= start)
                    found.Add(p);
            }
            catch (Exception) { }               // gone, or not ours to look at
        }
        return found;
    }

    // A COM call into a hung plugin must not hang the test.
    static int Within(int seconds, Func<int> call)
    {
        int result = 0;
        Exception error = null;
        Thread thread = new Thread(() =>
        {
            try { result = call(); }
            catch (Exception e) { error = e; }
        }) { IsBackground = true };
        thread.Start();
        if (!thread.Join(seconds * 1000)) throw new Exception("FAIL a COM call took over " + seconds + " s");
        if (error != null) throw new Exception("FAIL a COM call threw " + error);
        return result;
    }

    // What mstsc does when it connects.
    static IWTSPlugin Activate()
    {
        Guid clsid = new Guid(Registration.Clsid);
        Guid iid = typeof(IWTSPlugin).GUID;
        object instance = null;
        int hr = Within(150, () => CoCreateInstance(ref clsid, IntPtr.Zero, 4 /* CLSCTX_LOCAL_SERVER */, ref iid, out instance));
        if (hr != 0) throw new Exception("FAIL CoCreateInstance gave 0x" + hr.ToString("X8"));
        return (IWTSPlugin)instance;
    }

    static void Listen(IWTSPlugin plugin, FakeMstsc mstsc, string name)
    {
        int hr = Within(10, () => plugin.Initialize(mstsc));
        Check(name, hr == 0 && mstsc.Callbacks.ContainsKey("rdp-clip"),
            "0x" + hr.ToString("X8") + ", " + string.Join(" ", mstsc.Callbacks.Keys));
    }

    static IWTSVirtualChannelCallback Accept(FakeMstsc mstsc, string name)
    {
        bool accept = false;
        IWTSVirtualChannelCallback channel = null;
        int hr = Within(10, () => mstsc.Callbacks["rdp-clip"].OnNewChannelConnection(mstsc, null, out accept, out channel));
        Check(name, hr == 0 && accept && channel != null, "0x" + hr.ToString("X8"));
        return channel;
    }

    static void Send(IWTSVirtualChannelCallback channel, string line)
    {
        byte[] data = Encoding.UTF8.GetBytes(line);
        IntPtr buffer = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, buffer, data.Length);
            int hr = Within(10, () => channel.OnDataReceived((uint)data.Length, buffer));
            if (hr != 0) throw new Exception("FAIL OnDataReceived gave 0x" + hr.ToString("X8"));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    static void Beat(IWTSVirtualChannelCallback channel, FakeMstsc mstsc, string name)
    {
        Send(channel, "beat");
        string line = NextWrite(mstsc, 5);
        Check(name, line == "beat", Describe(line));
    }

    static string NextWrite(FakeMstsc mstsc, int seconds)
    {
        string line;
        return mstsc.Written.TryTake(out line, seconds * 1000) ? line : null;
    }

    // The next lines of the channel are the chunks of this text.
    static void Arrives(string name, FakeMstsc mstsc, string text)
    {
        Reassembler copy = new Reassembler();
        string line, whole = null;
        int lines = 0;
        do
        {
            line = NextWrite(mstsc, 10);
            if (line == null || !line.StartsWith("clip\t")) break;
            lines++;
            whole = copy.Add(line);
        }
        while (whole == null);
        Check(name, whole == text, whole != null ? "another text of " + whole.Length + " characters"
            : lines + " chunks, then " + Describe(line));
    }

    static void Nothing(string name, params FakeMstsc[] all)
    {
        Thread.Sleep(Quiet);
        string got = string.Join(", ", all.Select(m => m.Written.Count + " lines"));
        Check(name, all.All(m => m.Written.Count == 0), got + ", the first: " + Describe(all
            .Select(m => NextWrite(m, 0)).FirstOrDefault(line => line != null)));
    }

    // Not the text: it may be the user's, who copied something during the run.
    static string Describe(string line)
    {
        if (line == null) return "nothing";
        if (line == "beat" || line == "toobig") return line;
        return "a line of " + line.Length + " characters";
    }

    // Exactly this long, with tabs, line breaks, Cyrillic and emoji.
    static string LongText(int length)
    {
        const string unit = "one\ttwo\r\n\u043f\u0440\u0438\u0432\u0435\u0442 \ud83d\ude00\n";
        StringBuilder text = new StringBuilder(length);
        for (int n = 0; text.Length + unit.Length + 10 <= length; n++)
            text.Append(n % 10).Append(unit);   // numbered, so that chunks out of order show
        return text.Append('x', length - text.Length).ToString();
    }

    static void Copy(string text) { OnClipboard(() => Clipboard.SetText(text)); }

    // The clipboard wants an STA thread, and another program may hold it for a moment.
    static void OnClipboard(Action action)
    {
        Exception error = null;
        Thread thread = new Thread(() =>
        {
            for (int i = 0; i < 20; i++)
            {
                try
                {
                    action();
                    error = null;
                    return;
                }
                catch (Exception e) { error = e; }
                Thread.Sleep(100);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(30000)) throw new Exception("FAIL the clipboard did not answer");
        if (error != null) throw new Exception("FAIL the clipboard: " + error.Message);
    }
}
