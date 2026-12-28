// The tray icon and its menu. What arrives over the channel is put on the clipboard here.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// What became of the last copy that arrived.
enum LastCopy { None, Set, TooBig, Failed }

static class Status
{
    public static string Connection(bool connected) { return connected ? "connected" : "not connected"; }

    public static string Copy(LastCopy last, DateTime at)
    {
        string time = at.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        switch (last)
        {
            case LastCopy.Set: return "last copy: " + time;
            case LastCopy.TooBig: return "last copy too large (" + time + ")";
            case LastCopy.Failed: return "last copy could not be set (" + time + ")";
            default: return "no copy yet";
        }
    }
}

class Tray : ApplicationContext
{
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);

    const int Attempts = 3;

    readonly Func<bool> connected;
    readonly Control ui = new Control();        // never shown: it takes work to the tray's thread
    LastCopy last;                              // this and lastAt: on the tray's thread only
    DateTime lastAt;

    readonly Icon grey = Dot(Color.FromArgb(0x80, 0x80, 0x80));
    readonly Icon blue = Dot(Color.FromArgb(0x1E, 0x6F, 0xFF));

    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly ToolStripMenuItem connection = new ToolStripMenuItem { Enabled = false };
    readonly ToolStripMenuItem copy = new ToolStripMenuItem { Enabled = false };
    readonly NotifyIcon icon = new NotifyIcon();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 500 };

    public Tray(Func<bool> connected)
    {
        this.connected = connected;
        // Made now: the first text can arrive at once, and BeginInvoke needs the handle.
        ui.CreateControl();

        menu.Items.Add(connection);
        menu.Items.Add(copy);
        menu.Items.Add(new ToolStripSeparator());
        // Files are to come: the item keeps their place.
        menu.Items.Add(new ToolStripMenuItem("Download file\u2026") { Enabled = false, ToolTipText = "coming later" });
        menu.Items.Add("Exit", null, (s, e) => ExitThread());

        icon.ContextMenuStrip = menu;
        // The menu is filled when it opens. A button that goes down comes first: the menu is placed
        // by its size before Opening is raised.
        icon.MouseDown += (s, e) => Fill();
        menu.Opening += (s, e) => Fill();
        icon.MouseUp += OnMouseUp;
        Tick();
        Fill();
        icon.Visible = true;
        timer.Tick += (s, e) => Tick();
        timer.Start();
    }

    // May be called on any thread. Does not wait: waiting could hold up the channel's thread while
    // the program exits.
    public void Apply(string text)
    {
        ui.BeginInvoke((MethodInvoker)delegate { Note(SetText(text) ? LastCopy.Set : LastCopy.Failed); });
    }

    // May be called on any thread.
    public void TooBig()
    {
        ui.BeginInvoke((MethodInvoker)delegate { Note(LastCopy.TooBig); });
    }

    // False if the text cannot be set, as when another program holds the clipboard all along. Each
    // attempt tries for about a second.
    public static bool SetText(string text)
    {
        for (int i = 0; i < Attempts; i++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch (ExternalException) { }
            // Anything else will not be better next time, and must not reach the WinForms error dialog.
            catch (Exception) { return false; }
        }
        return false;
    }

    void Note(LastCopy result)
    {
        last = result;
        lastAt = DateTime.Now;
    }

    // Grey: copies do not get through.
    void Tick()
    {
        bool now = connected();
        icon.Icon = now ? blue : grey;
        icon.Text = Status.Connection(now);
    }

    // Brings the status lines up to date.
    void Fill()
    {
        connection.Text = Status.Connection(connected());
        copy.Text = Status.Copy(last, lastAt);
        menu.PerformLayout();
    }

    // The right button opens the menu by itself. NotifyIcon's own way of showing it also closes it on
    // a click elsewhere, and is not public.
    void OnMouseUp(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(icon, null);
    }

    static Icon Dot(Color color)
    {
        Size size = SystemInformation.SmallIconSize;
        using (var bitmap = new Bitmap(size.Width, size.Height))
        {
            using (Graphics g = Graphics.FromImage(bitmap))
            using (var brush = new SolidBrush(color))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillEllipse(brush, 1, 1, size.Width - 2, size.Height - 2);
            }
            return Icon.FromHandle(bitmap.GetHicon());      // to be destroyed by us
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            icon.Visible = false;       // or the dot stays in the tray until the mouse passes over it
            icon.Dispose();
            menu.Dispose();
            ui.Dispose();
            foreach (Icon dot in new[] { grey, blue })
            {
                DestroyIcon(dot.Handle);
                dot.Dispose();
            }
        }
        base.Dispose(disposing);
    }
}
