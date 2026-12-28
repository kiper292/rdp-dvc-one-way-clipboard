// The remote PC side of the one-way clipboard: what arrives over the RDP channel goes on the clipboard.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

static class Program
{
    // The clipboard takes calls from an STA thread only.
    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        using (var window = new Form { Text = "clip-receiver", ClientSize = new Size(260, 60) })
        {
            var label = new Label { Text = "waiting", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
            window.Controls.Add(label);
            // Made now: the first text can arrive before the window is shown, and BeginInvoke needs it.
            IntPtr handle = window.Handle;

            // Called on the reading thread of the channel.
            Action<string> apply = text => window.BeginInvoke((MethodInvoker)delegate
            {
                try
                {
                    Clipboard.SetText(text);
                    label.Text = "applied " + text.Length + " characters";
                }
                // Another program holds the clipboard.
                catch (ExternalException) { label.Text = "could not set the clipboard"; }
            });
            Stopwatch watch = Stopwatch.StartNew();
            var channel = new ChannelThread(new Protocol(apply, () => { }), () => watch.ElapsedMilliseconds);
            channel.Start();
            Application.Run(window);
            channel.Stop();
        }
    }
}
