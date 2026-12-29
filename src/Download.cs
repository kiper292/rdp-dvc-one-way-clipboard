// One download, on a thread of its own: a channel to the plugin, and Incoming at our end of it.
using System;
using System.Collections.Generic;
using System.Threading;

class Download
{
    const int Round = 200, StopLimit = 2000, LastWait = 1000;

    readonly Func<long> clock;
    readonly AutoResetEvent wake = new AutoResetEvent(false);
    // Ends every wait, also for a write to the channel: only for a thread that does not end by itself.
    readonly ManualResetEvent stop = new ManualResetEvent(false);
    readonly Thread thread;
    internal Action<Thread> Launch = t => t.Start();

    public readonly Incoming Incoming;

    public Download(Func<long> clock)
    {
        this.clock = clock;
        Incoming = new Incoming(clock);
        thread = new Thread(Run) { IsBackground = true };
    }

    public DownloadProgress Progress { get { return Incoming.Progress; } }

    // Does not throw: a thread that cannot be started ends the download.
    public void Start()
    {
        try { Launch(thread); }
        catch (Exception e) { Incoming.NotStarted(e.Message); }
    }

    public void Stop()
    {
        Incoming.Cancel();
        wake.Set();
        if (thread.IsAlive && !thread.Join(StopLimit))
        {
            stop.Set();
            thread.Join(LastWait);      // for the unfinished file to be deleted, also at exit
        }
    }

    void Run()
    {
        // Whatever happens must not end the process: the download is just over.
        try { Session(); }
        catch (Exception) { }
        // The reader has ended and the channel is closed. This also names the end, if none has come.
        Incoming.Dispose();
    }

    // Opens a channel and serves it until the download ends or the channel is of no more use.
    void Session()
    {
        if (Incoming.Over) return;
        IntPtr handle;
        IntPtr channel = RdpChannel.Open(FileFrame.ChannelName, out handle);
        if (channel == IntPtr.Zero) return;
        try
        {
            IList<string> lines = Incoming.Opened(clock());
            using (var io = new ChannelIo(handle, message =>
            {
                Incoming.Received(message, clock());
                wake.Set();     // an acknowledgement may be due
            }, stop))
            {
                bool over = false;
                while (true)
                {
                    foreach (string line in lines)
                        if (!io.Write(line)) return;
                    if (over || io.Broken || Incoming.Dead(clock())) return;
                    WaitHandle.WaitAny(new WaitHandle[] { wake, stop }, Round);
                    // Asked before Tick: what has ended it by now is in the lines, so "cancel" is said.
                    over = Incoming.Over;
                    lines = Incoming.Tick(clock());
                }
            }
        }
        finally
        {
            RdpChannel.Close(channel);
        }
    }
}
