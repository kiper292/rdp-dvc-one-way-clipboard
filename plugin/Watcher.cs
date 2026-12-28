// Reports what is copied on the main PC.
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace ClipPlugin
{
    // Watches the clipboard on a thread of its own: the process has no message loop, and the
    // clipboard wants an STA thread.
    class ClipboardWatcher : IDisposable
    {
        const int Attempts = 3;

        readonly Thread thread;
        IntPtr window;

        // copied is called on the watcher's thread, with null if there is no text.
        public ClipboardWatcher(Action<string> copied)
        {
            Exception failure = null;
            using (var ready = new ManualResetEvent(false))
            {
                thread = new Thread(() =>
                {
                    Listener listener;
                    try
                    {
                        listener = new Listener(copied);
                        window = listener.Handle;
                    }
                    catch (Exception e)
                    {
                        failure = e;
                        return;
                    }
                    finally { ready.Set(); }
                    Application.Run();
                    GC.KeepAlive(listener);     // nothing else holds the window's procedure
                }) { IsBackground = true };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                ready.WaitOne();
            }
            if (failure != null) throw new InvalidOperationException("The clipboard cannot be watched.", failure);
        }

        // False if another program holds the clipboard all along.
        public static bool TryRead(Func<string> read, out string text)
        {
            for (int i = 0; i < Attempts; i++)
            {
                try
                {
                    text = read();
                    return true;
                }
                catch (ExternalException) { }
            }
            text = null;
            return false;
        }

        // Posted, so that a call of copied that is under way ends first. The wait for it is bounded.
        public void Dispose()
        {
            if (!thread.IsAlive) return;
            PostMessage(window, Listener.Close, IntPtr.Zero, IntPtr.Zero);
            thread.Join(2000);
        }

        [DllImport("user32.dll")]
        static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        // A message-only window that hears of changes to the clipboard.
        class Listener : NativeWindow
        {
            public const int Close = 0x10;              // WM_CLOSE
            const int ClipboardUpdate = 0x31D;          // WM_CLIPBOARDUPDATE

            [DllImport("user32.dll", SetLastError = true)]
            static extern bool AddClipboardFormatListener(IntPtr window);

            [DllImport("user32.dll")]
            static extern bool RemoveClipboardFormatListener(IntPtr window);

            readonly Action<string> copied;
            // One copy can change the clipboard several times: it is read once it has been quiet.
            readonly System.Windows.Forms.Timer quiet = new System.Windows.Forms.Timer { Interval = 150 };

            public Listener(Action<string> copied)
            {
                this.copied = copied;
                quiet.Tick += (s, e) => Report();
                CreateHandle(new CreateParams { Parent = new IntPtr(-3) });     // HWND_MESSAGE
                if (!AddClipboardFormatListener(Handle))
                {
                    var error = new Win32Exception();
                    DestroyHandle();
                    throw error;
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == ClipboardUpdate)
                {
                    quiet.Stop();
                    quiet.Start();
                }
                else if (m.Msg == Close)
                {
                    quiet.Dispose();
                    RemoveClipboardFormatListener(Handle);
                    DestroyHandle();
                    Application.ExitThread();
                }
                else base.WndProc(ref m);
            }

            void Report()
            {
                // An exception that got out of here would bring up the WinForms error dialog.
                try
                {
                    quiet.Stop();
                    string text;
                    if (TryRead(() => Clipboard.ContainsText() ? Clipboard.GetText() : null, out text)) copied(text);
                }
                catch (Exception) { }
            }
        }
    }
}
