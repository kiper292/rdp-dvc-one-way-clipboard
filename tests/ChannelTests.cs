// The channel's reads and writes, on a named pipe in place of the channel's file handle.
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

static partial class Tests
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateNamedPipe(string name, uint openMode, uint pipeMode, uint instances,
        uint outSize, uint inSize, uint timeout, IntPtr security);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Ansi)]
    static extern IntPtr WTSVirtualChannelOpenEx(uint session, string name, uint flags);

    [DllImport("wtsapi32.dll")]
    static extern bool WTSVirtualChannelClose(IntPtr channel);

    class Pipe : IDisposable
    {
        public readonly IntPtr Handle;                  // overlapped, the side under test
        public readonly NamedPipeClientStream Peer;     // the plugin's side
        public readonly BlockingCollection<string> Lines = new BlockingCollection<string>();
        public readonly ManualResetEvent Stop = new ManualResetEvent(false);
        public readonly ChannelIo Io;

        public Pipe()
        {
            string name = "rdp-clip-test-" + Guid.NewGuid().ToString("N");
            // duplex, overlapped; messages, so that one write is one read; 64 bytes of room to write
            Handle = CreateNamedPipe(@"\\.\pipe\" + name, 3 | 0x40000000, 4 | 2, 1, 64, 4096, 0, IntPtr.Zero);
            Peer = new NamedPipeClientStream(".", name, PipeDirection.InOut);
            Peer.Connect(1000);
            Io = new ChannelIo(Handle, message => Lines.Add(Encoding.UTF8.GetString(message)), Stop);
        }

        // One part as the channel delivers it: length, flags, data.
        public void Send(int flags, byte[] data, int from, int count)
        {
            byte[] part = new byte[8 + count];
            BitConverter.GetBytes(data.Length).CopyTo(part, 0);
            BitConverter.GetBytes(flags).CopyTo(part, 4);
            Array.Copy(data, from, part, 8, count);
            Peer.Write(part, 0, part.Length);
        }

        public string Next()
        {
            string line;
            return Lines.TryTake(out line, 2000) ? line : null;
        }

        public void Dispose()
        {
            Io.Dispose();
            Peer.Dispose();
            CloseHandle(Handle);
            Stop.Dispose();
        }
    }

    static bool Within(int milliseconds, Func<bool> condition)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > milliseconds) return false;
            Thread.Sleep(10);
        }
        return true;
    }

    static void ChannelTests()
    {
        ReadTests();
        WriteTests();
        ThreadTests();
    }

    static void ReadTests()
    {
        using (var p = new Pipe())
        {
            byte[] data = Encoding.UTF8.GetBytes("beat");
            p.Send(3, data, 0, data.Length);
            Check("channel: a line without its header", p.Next() == "beat");

            data = Encoding.UTF8.GetBytes("ack\t\u0436\u20ac");
            p.Send(1, data, 0, 5);      // splits a character
            p.Send(2, data, 5, data.Length - 5);
            Check("channel: a message in two parts", p.Next() == "ack\t\u0436\u20ac");

            p.Send(2, data, 0, 3);
            p.Send(3, data, 0, 3);
            Check("channel: a part without a first is dropped", p.Next() == "ack" && p.Lines.Count == 0);
            Check("channel: still whole", !p.Io.Broken);

            p.Peer.Write(new byte[1], 0, 0);
            Check("channel: a read of nothing breaks it", Within(2000, () => p.Io.Broken));
        }
        using (var p = new Pipe())
        {
            p.Peer.Dispose();
            Check("channel: a closed other end breaks it", Within(2000, () => p.Io.Broken));
        }
        using (var p = new Pipe())
        {
            Thread.Sleep(50);       // the read is pending
            Stopwatch watch = Stopwatch.StartNew();
            p.Io.Dispose();
            Check("channel: closes while a read is pending", watch.ElapsedMilliseconds < 1000);
            byte[] data = Encoding.UTF8.GetBytes("beat");
            p.Send(3, data, 0, data.Length);
            Thread.Sleep(100);
            Check("channel: nothing is received after closing", p.Lines.Count == 0);
        }
    }

    static void WriteTests()
    {
        using (var p = new Pipe())
        {
            Check("channel: a write", p.Io.Write("alert\t\u0436"));
            byte[] got = new byte[100];
            int n = p.Peer.Read(got, 0, got.Length);
            Check("channel: the line as UTF-8, nothing added", Encoding.UTF8.GetString(got, 0, n) == "alert\t\u0436" && n == 8);

            Stopwatch watch = Stopwatch.StartNew();
            bool ok = p.Io.Write(new string('x', 1000));    // the other end does not read
            long took = watch.ElapsedMilliseconds;
            Check("channel: a write gives up after 5 s", !ok && took >= 4900 && took < 7000);
            Check("channel: and breaks the channel", p.Io.Broken);
        }
        using (var p = new Pipe())
        using (new System.Threading.Timer(_ => p.Stop.Set(), null, 200, Timeout.Infinite))
        {
            Stopwatch watch = Stopwatch.StartNew();
            bool ok = p.Io.Write(new string('x', 1000));
            Check("channel: stop ends a waiting write", !ok && watch.ElapsedMilliseconds < 1000);
        }
    }

    // Only where the channel cannot open: with a plugin listening this would open a real channel to it.
    static void ThreadTests()
    {
        IntPtr probe = WTSVirtualChannelOpenEx(0xFFFFFFFF, "rdp-clip", 1);
        if (probe != IntPtr.Zero)
        {
            WTSVirtualChannelClose(probe);      // nothing was sent, so the plugin says nothing
            Console.WriteLine("skip channel thread: the plugin is listening");
            return;
        }
        var channel = new ChannelThread(new Protocol(t => { }, () => { }), () => 0);
        channel.Start();
        Thread.Sleep(300);
        Check("channel: not connected without a plugin", !channel.Connected);
        Stopwatch watch = Stopwatch.StartNew();
        channel.Stop();
        Check("channel: stops while waiting to reopen", watch.ElapsedMilliseconds < 1000);
    }
}
