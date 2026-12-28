// The file channel of the main PC: a download on each channel, and the Open dialog that begins it.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ClipPlugin
{
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public class FileListener : IWTSListenerCallback
    {
        readonly Stopwatch clock;
        readonly Action<Exception> failed;

        internal FileListener(Stopwatch clock, Action<Exception> failed)
        {
            this.clock = clock;
            this.failed = failed;
        }

        public int OnNewChannelConnection(IWTSVirtualChannel channel, string data, out bool accept,
            out IWTSVirtualChannelCallback callback)
        {
            accept = false;
            callback = null;
            try
            {
                callback = new FileCallback(channel, clock, failed);
                accept = true;
                return Com.Ok;
            }
            catch (Exception) { return Com.Fail; }
        }
    }

    // One per open file channel, which is one download. The callbacks only note what came; a thread
    // of its own does the download, and it and the one that answers beats do the writing. The download
    // starts with the pick: a channel that never asks for files costs no thread of the process that
    // serves text.
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public class FileCallback : IWTSVirtualChannelCallback
    {
        const uint MessageLimit = 4000;         // in bytes, as on the text channel

        readonly IWTSVirtualChannel channel;
        readonly Outgoing outgoing;
        readonly Action<Exception> failed;
        readonly Thread download;
        int started;                            // 1 once the download's thread is

        internal FileCallback(IWTSVirtualChannel channel, Stopwatch clock, Action<Exception> failed)
        {
            this.channel = channel;
            this.failed = failed;
            Action close = null;                // of the dialog, if one was opened
            outgoing = new Outgoing(picked => Picker.TryPick(picked, out close), Write,
                () => clock.ElapsedMilliseconds, failed);
            download = new Thread(() =>
            {
                // Nothing of files may end the process: text goes through it too.
                try
                {
                    outgoing.Run();
                    if (close != null) close();
                }
                catch (Exception e) { failed(e); }
            }) { IsBackground = true };
            download.SetApartmentState(ApartmentState.MTA);
        }

        public int OnDataReceived(uint size, IntPtr buffer)
        {
            try
            {
                if (size > MessageLimit) return Com.Ok;
                byte[] data = new byte[size];
                Marshal.Copy(buffer, data, 0, data.Length);
                string line = Encoding.UTF8.GetString(data);
                outgoing.Received(line);
                if (line == "pick" && Interlocked.Exchange(ref started, 1) == 0)
                {
                    try { download.Start(); }
                    catch (Exception e) { failed(e); }
                }
                return Com.Ok;
            }
            catch (Exception) { return Com.Fail; }
        }

        public int OnClose()
        {
            try
            {
                outgoing.Close();
                return Com.Ok;
            }
            catch (Exception) { return Com.Fail; }
        }

        // The channel is not closed here: what is queued must still arrive, and the receiver closes it.
        void Write(byte[] message)
        {
            IntPtr buffer = Marshal.AllocHGlobal(message.Length);
            try
            {
                Marshal.Copy(message, 0, buffer, message.Length);
                Marshal.ThrowExceptionForHR(channel.Write((uint)message.Length, buffer, IntPtr.Zero));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    // The Open dialog, one at a time for the whole process.
    static class Picker
    {
        public static Action<Exception> Failed = e => { };     // set before mstsc is served

        static int open;                        // 1 while there is a dialog

        // False if a dialog is already open. Else picked is called once, on the dialog's thread, with
        // null if it was cancelled and nothing if it could not be shown. close ends this dialog, also one
        // that is still coming up, and does nothing once it has ended.
        public static bool TryPick(Action<string[]> picked, out Action close)
        {
            close = () => { };
            if (Interlocked.CompareExchange(ref open, 1, 0) != 0) return false;
            try
            {
                var unwanted = new ManualResetEventSlim();
                Thread thread = new Thread(() =>
                {
                    try
                    {
                        try
                        {
                            string[] paths = null;
                            try { paths = Ask(unwanted); }
                            // The type and the stack only go to the log: no path.
                            catch (Exception e)
                            {
                                paths = new string[0];
                                Failed(e);
                            }
                            finally { Interlocked.Exchange(ref open, 0); }     // before the answer goes out
                            picked(paths);
                        }
                        // Or each dialog leaves this thread's WinForms context and a handle behind.
                        finally { Application.ExitThread(); }
                    }
                    catch (Exception e) { Failed(e); }
                }) { IsBackground = true };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                close = () =>
                {
                    unwanted.Set();
                    thread.Join(2000);          // so that the next TryPick finds no dialog
                };
                return true;
            }
            catch (Exception)
            {
                Interlocked.Exchange(ref open, 0);
                throw;
            }
        }

        static string[] Ask(ManualResetEventSlim unwanted)
        {
            // The user works in mstsc, and Windows may leave a window of ours behind it, one on top too, and
            // without the keys. One that mstsc's owns comes in front of it and gets them.
            IntPtr mstsc = ActiveMstsc();
            bool tied = mstsc != IntPtr.Zero;
            IntPtr before = IntPtr.Zero;        // the owner that .NET gave our form
            int ticks = 0;
            using (var owner = new Form
            {
                FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false,
                StartPosition = FormStartPosition.CenterScreen, Size = Size.Empty
            })
            using (var dialog = new OpenFileDialog
            {
                Multiselect = true, RestoreDirectory = true,
                Title = "The remote PC asks for files: choose what to send"
            })
            // It ticks while the dialog is up, on this thread: it can reach no other dialog.
            using (var look = new System.Windows.Forms.Timer { Interval = 100 })
            {
                look.Tick += (s, e) =>
                {
                    try
                    {
                        // Until the dialog has the keys, or for a second if the user has gone elsewhere:
                        // tied together, one that hangs holds up the other.
                        IntPtr active = GetForegroundWindow();
                        bool has = active != owner.Handle && IsOurs(active);
                        if (tied && (has || ++ticks >= 10))
                        {
                            tied = false;
                            SetWindowLongPtr(owner.Handle, Owner, before);
                            ToTop(owner.Handle);
                            if (has) ToTop(active);
                        }
                        if (unwanted.IsSet) CloseDialogs();
                    }
                    catch (Exception error) { Failed(error); }
                };
                if (tied) before = SetWindowLongPtr(owner.Handle, Owner, mstsc);
                owner.Show();
                // Not before: .NET can lose it for a window that is not there yet.
                if (!tied) owner.TopMost = true;
                owner.Activate();
                look.Start();
                try
                {
                    if (unwanted.IsSet || dialog.ShowDialog(owner) != DialogResult.OK) return null;
                    return dialog.FileNames;
                }
                finally
                {
                    // The user goes on where the dialog came up, unless they have gone elsewhere since.
                    if (mstsc != IntPtr.Zero && IsOurs(GetForegroundWindow())) SetForegroundWindow(mstsc);
                }
            }
        }

        // The window of mstsc if it or one that belongs to it is the active one, else zero.
        static IntPtr ActiveMstsc()
        {
            IntPtr window = GetAncestor(GetForegroundWindow(), 3 /* GA_ROOTOWNER */);
            StringBuilder name = new StringBuilder(32);
            return GetClassName(window, name, name.Capacity) > 0 && name.ToString() == "TscShellContainerClass"
                ? window : IntPtr.Zero;
        }

        // Whether the window is one of this thread.
        static bool IsOurs(IntPtr window)
        {
            int process;
            return GetWindowThreadProcessId(window, out process) == GetCurrentThreadId();
        }

        static void ToTop(IntPtr window)
        {
            SetWindowPos(window, new IntPtr(-1) /* HWND_TOPMOST */, 0, 0, 0, 0, 0x13 /* no size, move or activation */);
        }

        // The dialog of this thread and what it has opened itself, the innermost first: the others
        // are disabled until that one is gone.
        static void CloseDialogs()
        {
            EnumThreadWindows(GetCurrentThreadId(), (window, parameter) =>
            {
                StringBuilder name = new StringBuilder(16);
                if (IsWindowVisible(window) && IsWindowEnabled(window)
                    && GetClassName(window, name, name.Capacity) > 0 && name.ToString() == "#32770")
                    PostMessage(window, 0x10 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                return true;
            }, IntPtr.Zero);
        }

        const int Owner = -8;       // GWLP_HWNDPARENT, which for a window like ours is the owner

        delegate bool EnumProc(IntPtr window, IntPtr parameter);

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, int which);
        [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr window, out int process);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, int flags);
        [DllImport("kernel32.dll")] static extern int GetCurrentThreadId();
        [DllImport("user32.dll")] static extern bool EnumThreadWindows(int thread, EnumProc each, IntPtr parameter);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr window, StringBuilder name, int size);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr window);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    }
}
