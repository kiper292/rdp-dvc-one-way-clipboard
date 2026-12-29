// The main PC side of one download: has the files picked and sends them at the receiver's pace.
using System;
using System.Globalization;
using System.IO;
using System.Threading;

namespace ClipPlugin
{
    class Outgoing
    {
        const long SilentAfter = 60000;     // the receiver beats every 10 s

        // How a file to be sent is opened. A buffer of 1 byte: none, the block is the buffer.
        public Func<string, Stream> Open = path => new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1);

        readonly Func<Action<string[]>, bool> pick;
        readonly Action<byte[]> write;      // under writing only, never under gate
        readonly Func<long> clock;
        readonly Action<Exception> failed;
        bool gone;                          // a write of Run's thread failed; that thread only

        // Beats are answered beside Run: it may wait for the disk longer than the receiver waits for us.
        internal readonly ReplyQueue Replies = new ReplyQueue();
        readonly object writing = new object();     // one write at a time; taken before gate, never inside it

        readonly object gate = new object();    // for all below
        long heard;                             // when the last line came
        bool running;                           // Run is at work: else no beat is answered
        bool beat, answering;                   // one has come; an answer for it is queued
        bool asked, answered, offered, go, over;
        string[] files;                         // what was picked: null if cancelled, empty if the dialog failed
        long sent, acked;                       // bytes of file data, over all files

        // pick: false if a dialog is already open; else calls back once, on any thread, with null if it
        // was cancelled and nothing if it failed. write throws if the channel is gone; it is called on
        // two threads, one at a time. failed gets whatever else ends Run.
        public Outgoing(Func<Action<string[]>, bool> pick, Action<byte[]> write, Func<long> clock,
            Action<Exception> failed)
        {
            this.pick = pick;
            this.write = write;
            this.clock = clock;
            this.failed = failed;
            heard = clock();
        }

        // Any thread. Only notes, wakes and queues: it never waits for a write.
        public void Received(string line)
        {
            lock (gate)
            {
                heard = clock();    // unknown lines too are a sign of life
                long n;
                if (line == "beat") beat = true;
                else if (line == "pick") asked = true;
                else if (line == "go") go |= offered;
                else if (line == "cancel") over = true;
                // One that goes back or runs ahead must not move the window.
                else if (line.StartsWith("ack\t", StringComparison.Ordinal)
                    && long.TryParse(line.Substring(4), NumberStyles.None, CultureInfo.InvariantCulture, out n)
                    && n >= acked && n <= sent) acked = n;
                QueueAnswer();
                Monitor.PulseAll(gate);
            }
        }

        // Any thread. Run returns soon.
        public void Close()
        {
            lock (gate)
            {
                over = true;
                Monitor.PulseAll(gate);
            }
        }

        // On a thread of its own, until the download has ended in one way or another.
        public void Run()
        {
            try
            {
                lock (gate)
                {
                    running = true;
                    QueueAnswer();      // for a beat that came before this thread did
                }
                Serve();
            }
            catch (Exception e)
            {
                // A channel that is gone is how a download may end: there is nobody left to tell.
                if (!gone) failed(e);
            }
            finally
            {
                // Once an answer that is being written is out, no other follows.
                lock (writing)
                    lock (gate) running = false;
            }
        }

        // Under gate. At most one answer waits, however many beats come.
        void QueueAnswer()
        {
            if (!beat || !running || over || answering) return;
            Replies.Add(Answer);        // it waits for gate; if this throws, the beat is still to be answered
            beat = false;
            answering = true;
        }

        // On the queue's thread.
        void Answer()
        {
            lock (writing)
            {
                lock (gate)
                {
                    beat = answering = false;       // it answers all that have come
                    if (!running || over) return;
                }
                try { write(FileFrame.Line("beat")); }
                catch (Exception) { Close(); }      // the channel is gone
            }
        }

        void Serve()
        {
            if (!Until(() => asked)) return;
            if (!pick(Picked))
            {
                Say("busy");
                return;
            }
            if (!Until(() => answered)) return;
            if (files == null || files.Length == 0)
            {
                Say(files == null ? "none" : "error");
                return;
            }

            long total = 0;
            foreach (string path in files) total += Size(path);
            lock (gate) offered = true;     // before the line: its answer may come at once
            Say("files\t" + files.Length + "\t" + total);
            if (!Until(() => go)) return;

            byte[] block = new byte[FileFrame.BlockBytes];
            foreach (string path in files)
                if (!Until(() => true) || !Send(path, block)) return;
            if (Until(() => true)) Say("done");
        }

        void Picked(string[] paths)
        {
            lock (gate)
            {
                files = paths;
                answered = true;
                Monitor.PulseAll(gate);
            }
        }

        // One that cannot be read now is reported when its turn comes.
        static long Size(string path)
        {
            try { return new FileInfo(path).Length; }
            catch (Exception) { return 0; }
        }

        // False if the download is over.
        bool Send(string path, byte[] block)
        {
            string name = Path.GetFileName(path);
            Stream file = null;
            long left, time;
            try
            {
                file = Open(path);
                left = file.Length;
                time = File.GetLastWriteTimeUtc(path).Ticks;
            }
            catch (Exception)
            {
                if (file != null) file.Dispose();
                Say("failed\t" + name);
                return true;
            }
            using (file)
            {
                // The size of the open file: exactly that much is sent, even if it grows.
                Say("file\t" + left + "\t" + time + "\t" + name);
                while (left > 0)
                {
                    int count = (int)Math.Min(block.Length, left);
                    if (!Until(() => sent - acked + count <= FileFrame.WindowBytes)) return false;
                    if (!Fill(file, block, count))
                    {
                        Say("failed\t" + name);
                        return true;
                    }
                    lock (gate) sent += count;      // before the write: its ack may come at once
                    Write(FileFrame.Data(block, count));
                    left -= count;
                }
                Say("end");
                return true;
            }
        }

        // False if the file cannot be read to there.
        static bool Fill(Stream file, byte[] block, int count)
        {
            try
            {
                for (int done = 0, read; done < count; done += read)
                {
                    read = file.Read(block, done, count - done);
                    if (read == 0) return false;    // it was cut
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        // Waits until ready, which is asked under the lock. False if the download is over: cancelled,
        // closed or the receiver silent.
        bool Until(Func<bool> ready)
        {
            lock (gate)
                while (true)
                {
                    if (clock() - heard >= SilentAfter) over = true;
                    if (over) return false;
                    if (ready()) return true;
                    Monitor.Wait(gate, 200);        // the clock moves without a pulse
                }
        }

        void Say(string line)
        {
            Write(FileFrame.Line(line));
        }

        void Write(byte[] message)
        {
            try
            {
                lock (writing) write(message);
            }
            catch (Exception)
            {
                gone = true;
                throw;
            }
        }
    }
}
