using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

static partial class Tests
{
    [DllImport("user32.dll")]
    static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll")]
    static extern bool CloseClipboard();

    // Holds the clipboard as another program would, on a thread of its own. Returns once it is open.
    static void HoldClipboard(int ms)
    {
        var tried = new ManualResetEvent(false);
        bool open = false;
        new Thread(() =>
        {
            // Someone else may have it for a moment.
            for (int i = 0; i < 100 && !(open = OpenClipboard(IntPtr.Zero)); i++) Thread.Sleep(20);
            bool held = open;
            tried.Set();
            if (!held) return;
            Thread.Sleep(ms);
            CloseClipboard();
        }) { IsBackground = true }.Start();
        tried.WaitOne();
        if (!open) throw new InvalidOperationException("the clipboard could not be opened");
    }

    static void TrayTests()
    {
        var at = new DateTime(2026, 12, 28, 14, 32, 7);
        Check("status: connection", Status.Connection(true) == "connected" && Status.Connection(false) == "not connected");
        Check("status: no copy", Status.Copy(LastCopy.None, at) == "no copy yet");
        Check("status: a copy", Status.Copy(LastCopy.Set, at) == "last copy: 14:32:07");
        Check("status: too large", Status.Copy(LastCopy.TooBig, at) == "last copy too large (14:32:07)");
        Check("status: not set", Status.Copy(LastCopy.Failed, at) == "last copy could not be set (14:32:07)");

        // The tests use the user's clipboard: its text goes back, whatever happens.
        string saved = Clipboard.GetText();
        try { ClipboardTests(); }
        finally
        {
            // Retried for long enough to outlast a hold that a failed check left behind.
            if (saved != "") Clipboard.SetDataObject(saved, true, 100, 100);
            else Clipboard.Clear();
        }
    }

    static void ClipboardTests()
    {
        Check("clipboard: the same text", Tray.SetText("a\tb\r\nc\n\uD83D\uDE00") && Clipboard.GetText() == "a\tb\r\nc\n\uD83D\uDE00");
        HoldClipboard(1500);        // longer than one Clipboard.SetText tries by itself
        Check("clipboard: set after a lock", Tray.SetText("after") && Clipboard.GetText() == "after");
        HoldClipboard(6000);
        Check("clipboard: gives up without an exception", !Tray.SetText("never"));
        Thread.Sleep(4000);         // until it is free again

        Check("clipboard: a refused text gives false, no exception", !Tray.SetText(""));

        using (var tray = new Tray(() => false))
        {
            var worker = new Thread(() => tray.Apply("from another thread"));
            worker.Start();
            Check("tray: Apply does not wait for the tray's thread", worker.Join(1000));
            Application.DoEvents();
            Check("tray: applied on the tray's thread", Clipboard.GetText() == "from another thread");
        }
    }
}
