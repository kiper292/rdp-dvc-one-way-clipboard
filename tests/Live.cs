// Plays mstsc on this PC against the real clip-plugin.exe. Run bin\live.exe after build.ps1; it takes
// about a minute and a half and leaves nothing in the registry. It uses the clipboard: copy nothing
// while it runs. The clipboard's text is put back; anything else that was on it is lost.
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
    public string ChannelName;
    public IWTSListenerCallback Callback;

    public int CreateListener(string name, uint flags, IWTSListenerCallback callback, out IWTSListener listener)
    {
        ChannelName = name;
        Callback = callback;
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

static class Live
{
    const int Quiet = 1500;                     // well over the plugin's debounce of 150 ms

    static readonly string Exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "clip-plugin.exe");
    static readonly string[] Keys = { Registration.AddInKey, Registration.ClsidKey };
    static int skipped;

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
            Console.WriteLine("skip 8 a real mstsc is running, so the plugin has to stay");
            skipped++;
        }
        else
        {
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

    static void Cleanup(DateTime start)
    {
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
        Check(name, hr == 0 && mstsc.ChannelName == "rdp-clip" && mstsc.Callback != null,
            "0x" + hr.ToString("X8") + ", " + mstsc.ChannelName);
    }

    static IWTSVirtualChannelCallback Accept(FakeMstsc mstsc, string name)
    {
        bool accept = false;
        IWTSVirtualChannelCallback channel = null;
        int hr = Within(10, () => mstsc.Callback.OnNewChannelConnection(mstsc, null, out accept, out channel));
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
