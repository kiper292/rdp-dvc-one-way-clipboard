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
    // The icon's tooltip and the menu's first line. It names the program: the tray holds the icons of
    // others too.
    public static string Connection(bool connected)
    {
        return "One-way clipboard: " + (connected ? "Connected" : "Not connected");
    }

    // The text of the download item, and whether it can be pressed. busy: until the end has been told.
    public static string Download(bool connected, bool busy, bool running, out bool enabled)
    {
        enabled = running || (connected && !busy);
        return running ? "Cancel download" : "Download files\u2026";
    }

    public static string Copy(LastCopy last, DateTime at)
    {
        string time = at.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        switch (last)
        {
            case LastCopy.Set: return "Last copy: " + time;
            case LastCopy.TooBig: return "Last copy too large (" + time + ")";
            case LastCopy.Failed: return "Last copy could not be set (" + time + ")";
            default: return "No copy yet";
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

    readonly Icon grey = Clipboard(Color.FromArgb(0x80, 0x80, 0x80));
    readonly Icon blue = Clipboard(Color.FromArgb(0x1E, 0x6F, 0xFF));

    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly ToolStripMenuItem connection = new ToolStripMenuItem { Enabled = false };
    readonly ToolStripMenuItem copy = new ToolStripMenuItem { Enabled = false };
    readonly ToolStripMenuItem download = new ToolStripMenuItem();
    bool cancels;                               // what the item reads is what it does
    readonly DownloadUi downloads;
    readonly NotifyIcon icon = new NotifyIcon();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 500 };

    public Tray(Func<bool> connected, Func<long> clock)
    {
        this.connected = connected;
        downloads = new DownloadUi(connected, clock);
        // Made now: the first text can arrive at once, and BeginInvoke needs the handle.
        ui.CreateControl();

        menu.Items.Add(connection);
        menu.Items.Add(copy);
        menu.Items.Add(new ToolStripSeparator());
        download.Click += (s, e) =>
        {
            if (cancels) downloads.Cancel();
            else downloads.Begin();
        };
        menu.Items.Add(download);
        menu.Items.Add("Exit", null, (s, e) => downloads.Exit(ExitThread));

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
                System.Windows.Forms.Clipboard.SetText(text);      // Clipboard alone is the icon here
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

    // Brings the status lines and the download item up to date.
    void Fill()
    {
        connection.Text = Status.Connection(connected());
        copy.Text = Status.Copy(last, lastAt);
        bool enabled;
        cancels = downloads.Running;
        download.Text = Status.Download(connected(), downloads.Busy, cancels, out enabled);
        download.Enabled = enabled;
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

    static Icon Clipboard(Color color)
    {
        using (Bitmap bitmap = Clipboard(color, SystemInformation.SmallIconSize.Width))
            return Icon.FromHandle(bitmap.GetHicon());      // to be destroyed by us
    }

    // A clipboard with an arrow down, drawn in a space of 16 x 16 and scaled to the size.
    public static Bitmap Clipboard(Color color, int size)
    {
        var bitmap = new Bitmap(size, size);
        using (Graphics g = Graphics.FromImage(bitmap))
        using (var fill = new SolidBrush(color))
        using (var edge = new Pen(color, 1))
        using (GraphicsPath board = Rounded(2, 2, 12, 14, 1.5f))
        using (GraphicsPath clip = Rounded(5, 0.5f, 6, 3.5f, 1))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.ScaleTransform(size / 16f, size / 16f);
            g.FillPath(fill, board);
            g.FillPath(Brushes.White, clip);
            g.DrawPath(edge, clip);
            // The arrow: its shaft and its head.
            g.FillRectangle(Brushes.White, 6.725f, 5.5f, 2.55f, 4.25f);
            g.FillPolygon(Brushes.White, new[] { new PointF(4.25f, 9.325f), new PointF(11.75f, 9.325f), new PointF(8, 14) });
        }
        return bitmap;
    }

    static GraphicsPath Rounded(float x, float y, float width, float height, float radius)
    {
        var path = new GraphicsPath();
        float d = 2 * radius;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + width - d, y, d, d, 270, 90);
        path.AddArc(x + width - d, y + height - d, d, d, 0, 90);
        path.AddArc(x, y + height - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            downloads.Dispose();
            icon.Visible = false;       // or the icon stays in the tray until the mouse passes over it
            icon.Dispose();
            menu.Dispose();
            ui.Dispose();
            foreach (Icon drawn in new[] { grey, blue })
            {
                DestroyIcon(drawn.Handle);
                drawn.Dispose();
            }
        }
        base.Dispose(disposing);
    }
}
