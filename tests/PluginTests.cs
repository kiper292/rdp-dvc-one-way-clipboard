using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using ClipPlugin;
using Microsoft.Win32;

static partial class Tests
{
    static void PluginTests()
    {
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
        var callback = new ChannelCallback(null, channels, sender, Stopwatch.StartNew());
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
