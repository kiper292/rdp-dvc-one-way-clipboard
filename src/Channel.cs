// The receiver's end of an RDP dynamic virtual channel, after the file-handle mode of Microsoft's
// Simple server sample.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// Opens a channel to the plugin, in the file-handle mode that ChannelIo works on.
static class RdpChannel
{
    const uint CurrentSession = 0xFFFFFFFF, Dynamic = 1;
    const int FileHandleClass = 1;

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    static extern IntPtr WTSVirtualChannelOpenEx(uint session, string name, uint flags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSVirtualChannelQuery(IntPtr channel, int what, out IntPtr buffer, out int size);

    [DllImport("wtsapi32.dll")]
    static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSVirtualChannelClose(IntPtr channel);

    // Zero if there is no RDP connection or no plugin on the other side. The file handle belongs to the
    // channel and is closed with it.
    public static IntPtr Open(string name, out IntPtr handle)
    {
        handle = IntPtr.Zero;
        IntPtr channel = WTSVirtualChannelOpenEx(CurrentSession, name, Dynamic);
        if (channel == IntPtr.Zero) return IntPtr.Zero;
        handle = FileHandle(channel);
        if (handle != IntPtr.Zero) return channel;
        Close(channel);
        return IntPtr.Zero;
    }

    public static void Close(IntPtr channel)
    {
        WTSVirtualChannelClose(channel);
    }

    static IntPtr FileHandle(IntPtr channel)
    {
        IntPtr buffer;
        int size;
        if (!WTSVirtualChannelQuery(channel, FileHandleClass, out buffer, out size)) return IntPtr.Zero;
        try { return size == IntPtr.Size ? Marshal.ReadIntPtr(buffer) : IntPtr.Zero; }
        finally { WTSFreeMemory(buffer); }
    }
}

// Overlapped reads and writes on the file handle of one open channel. It does not close the handle.
// A thread of its own reads until the channel fails or this is disposed. Write and Dispose belong to
// one thread.
class ChannelIo : IDisposable
{
    const int WriteLimit = 5000, ReadSize = 4096;
    const int Header = 8, First = 1, Last = 2;      // of what is read; what is written has none
    const int ErrorIoPending = 997;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(IntPtr file, IntPtr buffer, int length, IntPtr read, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteFile(IntPtr file, IntPtr buffer, int length, IntPtr written, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetOverlappedResult(IntPtr file, IntPtr overlapped, out int count, bool wait);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CancelIoEx(IntPtr file, IntPtr overlapped);

    readonly IntPtr handle;
    readonly Action<byte[]> received;
    readonly WaitHandle stop;
    readonly ManualResetEvent closing = new ManualResetEvent(false);
    readonly ManualResetEvent readDone = new ManualResetEvent(false);
    readonly ManualResetEvent writeDone = new ManualResetEvent(false);
    readonly Thread reader;
    volatile bool broken;
    bool disposed;

    // received is called on the reading thread. Setting stop ends any wait.
    public ChannelIo(IntPtr handle, Action<byte[]> received, WaitHandle stop)
    {
        this.handle = handle;
        this.received = received;
        this.stop = stop;
        reader = new Thread(Read) { IsBackground = true };
        reader.Start();
    }

    // A read or a write has failed: the channel is of no more use.
    public bool Broken { get { return broken; } }

    public bool Write(string line)
    {
        byte[] data = Encoding.UTF8.GetBytes(line);
        bool ok = !broken && Transfer(true, data, writeDone, WriteLimit) == data.Length;
        if (!ok) broken = true;
        return ok;
    }

    // received is not called any more once this has returned.
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        closing.Set();
        reader.Join();
        closing.Dispose();
        readDone.Dispose();
        writeDone.Dispose();
    }

    void Read()
    {
        // Whatever happens here must not end the process: the channel is just broken.
        try
        {
            var part = new byte[ReadSize];
            var message = new MemoryStream();
            bool started = false;
            while (!closing.WaitOne(0))
            {
                int count = Transfer(false, part, readDone, Timeout.Infinite);
                if (count <= 0) break;
                if (count < Header) continue;

                int flags = BitConverter.ToInt32(part, 4);
                if ((flags & First) != 0)
                {
                    message.SetLength(0);
                    started = true;
                }
                if (!started) continue;
                message.Write(part, Header, count - Header);
                if ((flags & Last) == 0) continue;
                started = false;
                received(message.ToArray());
            }
        }
        catch (Exception) { }
        broken = true;
    }

    // One overlapped read or write. The bytes transferred, or -1 if it failed, took longer than the
    // limit or was stopped. The system gets unmanaged memory, which the garbage collector does not move.
    int Transfer(bool write, byte[] data, ManualResetEvent done, int limit)
    {
        IntPtr buffer = IntPtr.Zero, overlapped = IntPtr.Zero;
        try
        {
            buffer = Marshal.AllocHGlobal(data.Length);
            overlapped = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
            if (write) Marshal.Copy(data, 0, buffer, data.Length);
            var start = new NativeOverlapped { EventHandle = done.SafeWaitHandle.DangerousGetHandle() };
            Marshal.StructureToPtr(start, overlapped, false);

            bool atOnce = write
                ? WriteFile(handle, buffer, data.Length, IntPtr.Zero, overlapped)
                : ReadFile(handle, buffer, data.Length, IntPtr.Zero, overlapped);
            if (!atOnce && Marshal.GetLastWin32Error() != ErrorIoPending) return -1;

            bool inTime = false, succeeded;
            int count;
            try { inTime = WaitHandle.WaitAny(new WaitHandle[] { done, closing, stop }, limit) == 0; }
            finally
            {
                if (!inTime) CancelIoEx(handle, overlapped);
                // The system uses both blocks until the transfer has ended: wait for that before
                // they are freed.
                succeeded = GetOverlappedResult(handle, overlapped, out count, true);
            }
            if (!inTime || !succeeded) return -1;
            if (!write) Marshal.Copy(buffer, data, 0, count);
            return count;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(overlapped);
        }
    }
}

// Keeps a channel to the plugin open and carries the protocol's lines, on a thread of its own.
class ChannelThread
{
    const int Round = 200, ReopenAfter = 5000, StopLimit = 2000;

    readonly Protocol protocol;
    readonly Func<long> clock;
    readonly ManualResetEvent stop = new ManualResetEvent(false);
    readonly Thread thread;
    volatile bool open;

    public ChannelThread(Protocol protocol, Func<long> clock)
    {
        this.protocol = protocol;
        this.clock = clock;
        thread = new Thread(Run) { IsBackground = true };
    }

    // A channel is open and the plugin has answered on it.
    public bool Connected { get { return open && protocol.Answered; } }

    public void Start() { thread.Start(); }

    public void Stop()
    {
        stop.Set();
        thread.Join(StopLimit);
    }

    void Run()
    {
        do
        {
            // No channel, or a broken one: try again in a while.
            try { Session(); }
            catch (Exception) { }
        }
        while (!stop.WaitOne(ReopenAfter));
    }

    // Opens a channel and serves it until it breaks, the plugin stops answering or we are stopped.
    void Session()
    {
        IntPtr handle;
        IntPtr channel = RdpChannel.Open("rdp-clip", out handle);
        if (channel == IntPtr.Zero) return;     // no RDP connection, or no plugin on the other side
        try
        {
            // Before the reader starts, so that no reply can come before it. The reader of the
            // channel before has ended, so none of its lines can come after it.
            IList<string> lines = protocol.Opened(clock());
            using (var io = new ChannelIo(handle,
                message => protocol.Received(Encoding.UTF8.GetString(message), clock()), stop))
            {
                // Not open any more before the wait for the reader that disposing is.
                try
                {
                    while (!io.Broken && !protocol.Dead(clock()))
                    {
                        foreach (string line in lines)
                            if (!io.Write(line)) return;
                        open = true;
                        if (stop.WaitOne(Round)) return;
                        lines = protocol.Tick(clock());
                    }
                }
                finally { open = false; }
            }
        }
        finally
        {
            RdpChannel.Close(channel);
        }
    }
}
