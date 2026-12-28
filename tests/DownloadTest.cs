// download-test.exe <folder>: one download into the folder, without a dialog on this PC. Gone once the
// tray can start downloads.
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

static class DownloadTest
{
    static int Main(string[] args)
    {
        if (args.Length != 1 || !Directory.Exists(args[0]))
        {
            Console.WriteLine("usage: download-test.exe <existing folder>");
            return 2;
        }
        Stopwatch watch = Stopwatch.StartNew();
        var download = new Download(() => watch.ElapsedMilliseconds);
        download.Start();
        DownloadState? last = null;
        long started = 0;
        DownloadProgress p;
        do
        {
            Thread.Sleep(50);
            p = download.Progress;
            if (p.State == last) continue;
            last = p.State;
            Console.WriteLine("{0,7:0.0} s  {1}", watch.Elapsed.TotalSeconds, p.State);
            if (p.State == DownloadState.Picked)
            {
                Console.WriteLine("files: {0}, bytes: {1}", p.Files, p.Bytes);
                started = watch.ElapsedMilliseconds;
                download.Incoming.Start(Path.GetFullPath(args[0]));
            }
        }
        while (p.State <= DownloadState.Receiving);
        double seconds = started == 0 ? 0 : (watch.ElapsedMilliseconds - started) / 1000.0;
        download.Stop();

        if (p.Error != null) Console.WriteLine("error: " + p.Error);
        foreach (string name in p.Failed) Console.WriteLine("failed: " + name);
        Console.WriteLine("{0} bytes in {1:0.00} s, {2:0.00} MB/s", p.BytesDone, seconds,
            seconds > 0 ? p.BytesDone / seconds / 1000000 : 0);
        return p.State == DownloadState.Done ? 0 : 1;
    }
}
