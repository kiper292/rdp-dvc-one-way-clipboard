// clip-receiver.exe: a tray icon in the RDP session. What is copied on the main PC arrives over the RDP
// channel and is put on the clipboard here.
using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Forms;

static class Program
{
    // The clipboard takes calls from an STA thread only.
    [STAThread]
    static void Main()
    {
        bool first;
        using (new Mutex(true, @"Local\rdp-clip-receiver", out first))
        {
            if (!first) return;
            Application.EnableVisualStyles();

            Stopwatch watch = Stopwatch.StartNew();
            Func<long> clock = () => watch.ElapsedMilliseconds;
            ChannelThread channel = null;
            using (var tray = new Tray(() => channel != null && channel.Connected, clock))
            {
                channel = new ChannelThread(new Protocol(tray.Apply, tray.TooBig), clock);
                channel.Start();
                Application.Run(tray);
                channel.Stop();
            }
        }
    }
}
