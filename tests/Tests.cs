using System;

static partial class Tests
{
    static int failures;

    static void Check(string name, bool ok)
    {
        Console.WriteLine((ok ? "ok   " : "FAIL ") + name);
        if (!ok) failures++;
    }

    // STA for the tests that use the clipboard.
    [STAThread]
    static int Main()
    {
        ClipTests();
        ProtocolTests();
        OutgoingTests();
        IncomingTests();
        ChannelTests();
        TrayTests();
        PluginTests();
        WatcherTests();
        Console.WriteLine(failures == 0 ? "all passed" : failures + " failed");
        return failures == 0 ? 0 : 1;
    }
}
