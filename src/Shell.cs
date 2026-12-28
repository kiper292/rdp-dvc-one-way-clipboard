// Windows' own dialogs of a download: the folder to save in, and the progress of copying.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

static class FolderPicker
{
    const uint PickFolders = 0x20, FileSystemOnly = 0x40, FileSystemPath = 0x80058000;
    const int Cancelled = unchecked((int)0x800704C7);

    // Null if it was cancelled; throws if the dialog cannot be shown.
    public static string Show(IWin32Window owner, int files)
    {
        var dialog = (IFileOpenDialog)Activator.CreateInstance(
            Type.GetTypeFromCLSID(new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")));
        try
        {
            // Windows remembers the last folder under this; Downloads is for the first time. It comes
            // first: what it brings back must not undo what is set after it.
            Guid client = new Guid("6d0f3c52-9a41-4f0e-9a57-2c1b8a7e44d3");
            dialog.SetClientGuid(ref client);
            uint options;
            dialog.GetOptions(out options);
            dialog.SetOptions(options | PickFolders | FileSystemOnly);
            SetDefault(dialog);
            dialog.SetTitle("Choose where to save " + files + " file(s)");
            dialog.SetOkButtonLabel("Save here");

            int result = dialog.Show(owner.Handle);
            if (result == Cancelled) return null;
            Marshal.ThrowExceptionForHR(result);
            IShellItem item;
            dialog.GetResult(out item);
            try
            {
                string path;
                item.GetDisplayName(FileSystemPath, out path);
                return path;
            }
            finally { Marshal.ReleaseComObject(item); }
        }
        finally { Marshal.ReleaseComObject(dialog); }
    }

    // Without a Downloads folder the dialog starts where Windows likes.
    static void SetDefault(IFileOpenDialog dialog)
    {
        try
        {
            Guid downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B"), type = typeof(IShellItem).GUID;
            IShellItem folder;
            SHGetKnownFolderItem(ref downloads, 0, IntPtr.Zero, ref type, out folder);
            try { dialog.SetDefaultFolder(folder); }
            finally { Marshal.ReleaseComObject(folder); }
        }
        catch (Exception) { }
    }

    [DllImport("shell32.dll", PreserveSig = false)]
    static extern void SHGetKnownFolderItem(ref Guid folder, uint flags, IntPtr token, ref Guid type,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
}

// The window in which Explorer copies, with pause and cancel. It does nothing to the files: it is told
// how far they are, and asked what was pressed.
class CopyDialog : IDisposable
{
    const uint EnablePause = 0x80, Running = 1;
    const int Downloading = 5, PausedStatus = 2, CancelledStatus = 3;

    readonly IOperationsProgressDialog dialog;
    bool timerPaused;
    string shown;       // the name whose places are shown

    // Throws if there is no such window to be had.
    public CopyDialog()
    {
        dialog = (IOperationsProgressDialog)Activator.CreateInstance(
            Type.GetTypeFromCLSID(new Guid("F8383852-FCD3-11d1-A6B9-006097DF5BD4")));
        try
        {
            Marshal.ThrowExceptionForHR(dialog.StartProgressDialog(IntPtr.Zero, EnablePause));
            dialog.SetOperation(Downloading);
            dialog.SetMode(Running);
        }
        catch (Exception)
        {
            Marshal.ReleaseComObject(dialog);
            throw;
        }
    }

    public bool Paused { get { return Status == PausedStatus; } }

    public bool Cancelled { get { return Status == CancelledStatus; } }

    int Status
    {
        get
        {
            int status;
            return dialog.GetOperationStatus(out status) < 0 ? 0 : status;
        }
    }

    public void Update(DownloadProgress p, string folder)
    {
        // The time that is left and the speed are not to count a pause.
        if (Paused != timerPaused)
        {
            timerPaused = !timerPaused;
            if (timerPaused) dialog.PauseTimer();
            else dialog.ResumeTimer();
        }
        if (p.Name != null && p.Name != shown)
        {
            shown = p.Name;
            Show(folder, p.Name);
        }
        dialog.UpdateProgress((ulong)p.BytesDone, (ulong)p.Bytes, (ulong)p.BytesDone, (ulong)p.Bytes,
            (ulong)p.FilesDone, (ulong)p.Files);
    }

    // From the main PC into the folder, and the file's own name: never that of the unfinished one.
    void Show(string folder, string name)
    {
        IShellItem from = null, to = null, item = null;
        try
        {
            // A made-up place: no path of the main PC is known here.
            from = Item(@"\\RDP\Main PC");
            to = Item(folder);
            item = Item(Path.Combine(folder, name));
            dialog.UpdateLocations(from, to, item);
        }
        // A name that is no file's name: what was shown stays.
        catch (Exception) { }
        finally
        {
            foreach (IShellItem used in new[] { from, to, item })
                if (used != null) Marshal.ReleaseComObject(used);
        }
    }

    // Also of a file that is not there under this name.
    static IShellItem Item(string path)
    {
        IntPtr list = SHSimpleIDListFromPath(path);
        if (list == IntPtr.Zero) return null;
        try
        {
            Guid type = typeof(IShellItem).GUID;
            IShellItem item;
            SHCreateItemFromIDList(list, ref type, out item);
            return item;
        }
        finally { Marshal.FreeCoTaskMem(list); }
    }

    public void Dispose()
    {
        dialog.StopProgressDialog();
        Marshal.ReleaseComObject(dialog);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SHSimpleIDListFromPath(string path);

    [DllImport("shell32.dll", PreserveSig = false)]
    static extern void SHCreateItemFromIDList(IntPtr list, ref Guid type,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
}

// The interfaces of the shell, with their methods in the order of the system's headers.

[ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IShellItem
{
    void BindToHandler(IntPtr context, ref Guid handler, ref Guid type, out IntPtr result);
    void GetParent(out IShellItem parent);
    void GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);
}

[ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IFileOpenDialog
{
    [PreserveSig] int Show(IntPtr owner);
    void SetFileTypes(uint count, IntPtr types);
    void SetFileTypeIndex(uint index);
    void GetFileTypeIndex(out uint index);
    void Advise(IntPtr events, out uint cookie);
    void Unadvise(uint cookie);
    void SetOptions(uint options);
    void GetOptions(out uint options);
    void SetDefaultFolder(IShellItem folder);
    void SetFolder(IShellItem folder);
    void GetFolder(out IShellItem folder);
    void GetCurrentSelection(out IShellItem item);
    void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
    void GetFileName(out IntPtr name);
    void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
    void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
    void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
    void GetResult(out IShellItem item);
    void AddPlace(IShellItem item, int place);
    void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
    void Close(int result);
    void SetClientGuid(ref Guid client);
}

[ComImport, Guid("0C9FB851-E5C9-43EB-A370-F0677B13874C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IOperationsProgressDialog
{
    [PreserveSig] int StartProgressDialog(IntPtr owner, uint flags);
    [PreserveSig] int StopProgressDialog();
    [PreserveSig] int SetOperation(int action);
    [PreserveSig] int SetMode(uint mode);
    [PreserveSig] int UpdateProgress(ulong pointsDone, ulong points, ulong bytesDone, ulong bytes, ulong itemsDone, ulong items);
    [PreserveSig] int UpdateLocations(IShellItem source, IShellItem target, IShellItem item);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
    [PreserveSig] int GetMilliseconds(out ulong elapsed, out ulong remaining);
    [PreserveSig] int GetOperationStatus(out int status);
}
