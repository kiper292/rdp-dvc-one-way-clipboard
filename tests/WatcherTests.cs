using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ClipPlugin;

static partial class Tests
{
    static void WatcherTests()
    {
        string text; int calls = 0;
        Check("read: at the third try", ClipboardWatcher.TryRead(() => { if (++calls < 3) throw new ExternalException(); return "ok"; }, out text) && text == "ok");
        Check("read: gives up", !ClipboardWatcher.TryRead(() => { throw new ExternalException(); }, out text));

        int done = 0;
        Check("read: an empty text is read again 3 times, then given up", ClipboardWatcher.ReadAgain("", ref done)
            && ClipboardWatcher.ReadAgain("", ref done) && ClipboardWatcher.ReadAgain("", ref done)
            && !ClipboardWatcher.ReadAgain("", ref done));
        done = 0;
        Check("read: a text, or none, is not read again",
            !ClipboardWatcher.ReadAgain("x", ref done) && !ClipboardWatcher.ReadAgain(null, ref done) && done == 0);

        // The tests use the user's clipboard: its text goes back, whatever happens.
        string saved = Clipboard.GetText();
        try { WatchTests(); }
        finally
        {
            if (saved != "") Clipboard.SetDataObject(saved, true, 100, 100);
            else Clipboard.Clear();
        }
    }

    static void WatchTests()
    {
        string text;
        var seen = new BlockingCollection<string>();
        var failures = new BlockingCollection<Exception>();
        var thrown = new InvalidOperationException();
        Exception failure;
        bool fail = true;
        using (new ClipboardWatcher(t => { seen.Add(t ?? "(none)"); if (fail) { fail = false; throw thrown; } }, failures.Add))
        {
            Check("watcher: silent at the start", !seen.TryTake(out text, 500));
            Clipboard.SetText("1"); Clipboard.SetText("2"); Clipboard.SetText("3");
            Check("watcher: quick changes are one copy", seen.TryTake(out text, 2000) && text == "3" && !seen.TryTake(out text, 500));
            Check("watcher: an exception from copied reaches failed", failures.TryTake(out failure, 2000) && failure == thrown);
            Clipboard.SetText("3");
            Check("watcher: goes on after an exception, and reports the same text again", seen.TryTake(out text, 2000) && text == "3");
            Clipboard.SetImage(new Bitmap(4, 4));
            Check("watcher: a picture has no text", seen.TryTake(out text, 2000) && text == "(none)");
        }
        Clipboard.SetText("4");
        Check("watcher: silent after Dispose", !seen.TryTake(out text, 500));
    }
}
