// What the user sees of a download, on the tray's thread: the folder dialog, the progress and the end.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

static class Messages
{
    const int Names = 10;

    // What to say at the end of a download. Null: say nothing. connected: text gets through.
    public static string For(DownloadProgress p, bool connected)
    {
        switch (p.State)
        {
            case DownloadState.Busy: return "A file window is already open on the main PC.";
            case DownloadState.NoDialog: return "The file window could not be shown on the main PC.";
            case DownloadState.NoChannel:
                return connected ? "The main PC does not offer files. Update clip-plugin.exe there and connect again."
                    : "The main PC is not connected. Try again once the icon is blue.";
            case DownloadState.Lost: return "The connection to the main PC was lost. Finished files were kept.";
            case DownloadState.NotStarted: return "The download could not be started: " + p.Error;
            case DownloadState.DiskError:
                return "The files could not be saved: " + p.Error + "\nFinished files were kept.";
            case DownloadState.Done:
                IList<string> failed = p.Failed;
                if (failed.Count == 0) return null;
                string text = "These files could not be copied:\n" + string.Join("\n", failed.Take(Names));
                return failed.Count > Names ? text + "\nand " + (failed.Count - Names) + " more" : text;
            default: return null;
        }
    }
}

// One download at a time. The folder dialog and the messages are modal and run a message loop of
// their own, in which the timer goes on: all but the first call of a tick returns at once.
class DownloadUi : IDisposable
{
    readonly Func<bool> connected;
    readonly Func<long> clock;
    readonly Timer timer = new Timer { Interval = 100 };

    Download download;              // until its end has been told
    CopyDialog dialog;
    bool noDialog;                  // it failed: the download goes on without
    string folder;
    bool inTick;
    bool choosing, unwanted;        // the folder dialog is up; it was cancelled from the menu
    Action exit;                    // to run once no dialog of ours is open

    public DownloadUi(Func<bool> connected, Func<long> clock)
    {
        this.connected = connected;
        this.clock = clock;
        timer.Tick += (s, e) => Tick();
        SystemEvents.SessionEnded += OnSessionEnded;
    }

    // Until the end has been told.
    public bool Busy { get { return download != null; } }

    // There is something to cancel.
    public bool Running { get { return download != null && !download.Incoming.Over; } }

    // Stops a running download and closes its progress or folder dialog.
    public void Cancel()
    {
        if (!Running) return;
        download.Incoming.Cancel();
        CloseProgress();
        if (!choosing) return;
        unwanted = true;
        CloseDialogs();
    }

    public void Begin()
    {
        if (Busy || exit != null) return;
        noDialog = false;
        download = new Download(clock);
        download.Start();
        timer.Start();
    }

    // Stops the download, closes what is open and then calls done. The program cannot end from inside
    // a dialog's message loop.
    public void Exit(Action done)
    {
        if (download != null) download.Stop();      // at once: no unfinished file stays
        CloseProgress();
        if (!inTick)
        {
            done();
            return;
        }
        exit = done;
        CloseDialogs();
    }

    public void Dispose()
    {
        SystemEvents.SessionEnded -= OnSessionEnded;    // a static event keeps what subscribes
        timer.Dispose();
        CloseProgress();
        if (download != null) download.Stop();
    }

    // Signing off or shutting down ends the process without Dispose: no unfinished file is to stay.
    void OnSessionEnded(object sender, SessionEndedEventArgs e)
    {
        try
        {
            Download running = download;
            if (running != null) running.Stop();
        }
        catch (Exception) { }
    }

    void Tick()
    {
        if (inTick)
        {
            // Again each time: a dialog may have had one of its own on top.
            if (exit != null || unwanted) CloseDialogs();
            return;
        }
        if (download == null || exit != null) return;
        inTick = true;
        try { Step(); }
        // Nothing of a download may end the program: the next tick goes on.
        catch (Exception) { }
        finally { inTick = false; }
        if (exit != null) exit();
    }

    void Step()
    {
        DownloadProgress p = download.Progress;
        if (p.State == DownloadState.Picked) ChooseFolder((int)p.Files);
        else if (p.State == DownloadState.Receiving) ShowProgress(p);
        else if (p.State > DownloadState.Receiving) End(p);
    }

    // A download that has ended meanwhile takes neither folder nor cancel: the next tick tells why.
    void ChooseFolder(int files)
    {
        try
        {
            using (Form owner = Owner())
            {
                choosing = true;
                folder = FolderPicker.Show(owner, files);
            }
        }
        catch (Exception e)
        {
            download.Incoming.Cancel();
            choosing = unwanted = false;        // the message is not to be closed
            Tell("No folder could be chosen: " + e.Message);
            return;
        }
        finally { choosing = unwanted = false; }
        if (folder == null) download.Incoming.Cancel();
        else download.Incoming.Start(folder);
    }

    void ShowProgress(DownloadProgress p)
    {
        if (noDialog) return;
        try
        {
            if (dialog == null) dialog = new CopyDialog();
            if (dialog.Cancelled)
            {
                download.Incoming.Cancel();
                CloseProgress();        // now, not when the channel is closed
                return;
            }
            download.Incoming.Paused = dialog.Paused;
            dialog.Update(p, folder);
        }
        catch (Exception)
        {
            noDialog = true;
            download.Incoming.Paused = false;       // there is nothing to resume it with
            CloseProgress();
        }
    }

    void End(DownloadProgress p)
    {
        CloseProgress();
        download.Stop();        // its thread may still be deleting the unfinished file
        try
        {
            string text = Messages.For(p, connected());
            if (text != null && exit == null) Tell(text);
        }
        // Also if it cannot be shown: else no other download could start.
        finally
        {
            download = null;
            timer.Stop();
        }
    }

    void CloseProgress()
    {
        if (dialog == null) return;
        CopyDialog closing = dialog;
        dialog = null;
        try { closing.Dispose(); }
        catch (Exception) { }
    }

    static void Tell(string text)
    {
        using (Form owner = Owner())
            MessageBox.Show(owner, text, "Download files", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    // An owner that is on top brings the dialog in front of other windows.
    static Form Owner()
    {
        var owner = new Form
        {
            FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, TopMost = true,
            StartPosition = FormStartPosition.CenterScreen, Size = System.Drawing.Size.Empty
        };
        owner.Show();
        owner.Activate();
        return owner;
    }

    // The dialogs of this thread, the innermost first: the others are disabled until that one is gone.
    static void CloseDialogs()
    {
        EnumThreadWindows(GetCurrentThreadId(), (window, parameter) =>
        {
            StringBuilder name = new StringBuilder(16);
            if (IsWindowVisible(window) && IsWindowEnabled(window)
                && GetClassName(window, name, name.Capacity) > 0 && name.ToString() == "#32770")
                PostMessage(window, 0x10 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
    }

    delegate bool EnumProc(IntPtr window, IntPtr parameter);

    [DllImport("kernel32.dll")] static extern int GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool EnumThreadWindows(int thread, EnumProc each, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr window, StringBuilder name, int size);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
}
