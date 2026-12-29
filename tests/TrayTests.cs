using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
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
        Check("status: connection", Status.Connection(true) == "One-way clipboard: connected"
            && Status.Connection(false) == "One-way clipboard: not connected");
        Check("status: no copy", Status.Copy(LastCopy.None, at) == "No copy yet");
        Check("status: a copy", Status.Copy(LastCopy.Set, at) == "Last copy: 14:32:07");
        Check("status: too large", Status.Copy(LastCopy.TooBig, at) == "Last copy too large (14:32:07)");
        Check("status: not set", Status.Copy(LastCopy.Failed, at) == "Last copy could not be set (14:32:07)");

        MessageTests();
        DownloadItemTests();
        IconTests();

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

    static string Message(DownloadState state, string error = null, params string[] failed)
    {
        return Messages.For(new DownloadProgress { State = state, Error = error, Failed = new List<string>(failed) }, true);
    }

    static void MessageTests()
    {
        Check("message: none", Message(DownloadState.Done) == null && Message(DownloadState.Nothing) == null
            && Message(DownloadState.Cancelled) == null);
        Check("message: busy", Message(DownloadState.Busy) == "A file window is already open on the main PC.");
        Check("message: no channel", Message(DownloadState.NoChannel)
            == "The main PC does not offer files. Update clip-plugin.exe there and connect again.");
        Check("message: no channel and not connected", Messages.For(new DownloadProgress { State = DownloadState.NoChannel }, false)
            == "The main PC is not connected. Try again once the icon is blue.");
        Check("message: lost", Message(DownloadState.Lost)
            == "The connection to the main PC was lost. Finished files were kept.");
        Check("message: disk", Message(DownloadState.DiskError, "Disk full.") == "The files could not be saved: Disk full.\nFinished files were kept.");
        Check("message: no dialog", Message(DownloadState.NoDialog)
            == "The file window could not be shown on the main PC.");
        Check("message: not started", Message(DownloadState.NotStarted, "No memory.") == "The download could not be started: No memory.");
        Check("message: failed files", Message(DownloadState.Done, null, "a.txt", "b.txt")
            == "These files could not be copied:\na.txt\nb.txt");
        string[] names = Enumerable.Range(1, 13).Select(i => "f" + i).ToArray();
        Check("message: ten names", Message(DownloadState.Done, null, names.Take(10).ToArray())
            == "These files could not be copied:\n" + string.Join("\n", names.Take(10)));
        Check("message: at most ten names", Message(DownloadState.Done, null, names)
            == "These files could not be copied:\n" + string.Join("\n", names.Take(10)) + "\nand 3 more");
    }

    static void DownloadItemTests()
    {
        foreach (bool connected in new[] { false, true })
        {
            string where = connected ? "connected" : "not connected";
            bool enabled;
            string text = Status.Download(connected, false, false, out enabled);
            Check("item " + where + ": download", text == "Download files\u2026" && enabled == connected);
            text = Status.Download(connected, true, true, out enabled);
            Check("item " + where + ": cancel a running one", text == "Cancel download" && enabled);
            text = Status.Download(connected, true, false, out enabled);
            Check("item " + where + ": greyed at the end message", text == "Download files\u2026" && !enabled);
        }
    }

    static void IconTests()
    {
        Color grey = Color.FromArgb(0x80, 0x80, 0x80), blue = Color.FromArgb(0x1E, 0x6F, 0xFF);
        foreach (int size in new[] { 16, 24, 32 })
            using (Bitmap one = Tray.Clipboard(grey, size))
            using (Bitmap other = Tray.Clipboard(blue, size))
            {
                int last = size - 1;
                var pixels = from x in Enumerable.Range(0, size) from y in Enumerable.Range(0, size) select new Point(x, y);
                Check("icon " + size + ": its size", one.Width == size && one.Height == size);
                Check("icon " + size + ": grey and blue differ",
                    pixels.Any(at => one.GetPixel(at.X, at.Y) != other.GetPixel(at.X, at.Y)));
                Check("icon " + size + ": the corners are transparent", new[] { one, other }.All(b =>
                    b.GetPixel(0, 0).A == 0 && b.GetPixel(last, 0).A == 0 && b.GetPixel(0, last).A == 0
                    && b.GetPixel(last, last).A == 0));
                Check("icon " + size + ": the middle is white", new[] { one, other }.All(b =>
                    b.GetPixel(size / 2, size / 2).ToArgb() == Color.White.ToArgb()));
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

        using (var tray = new Tray(() => false, () => 0))
        {
            var worker = new Thread(() => tray.Apply("from another thread"));
            worker.Start();
            Check("tray: Apply does not wait for the tray's thread", worker.Join(1000));
            Application.DoEvents();
            Check("tray: applied on the tray's thread", Clipboard.GetText() == "from another thread");
        }
    }
}
