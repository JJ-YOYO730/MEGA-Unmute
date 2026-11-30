using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MeetingAudioAgent.Core.Intake;

[SupportedOSPlatform("windows")]
internal static class WindowsAudioRecycleBin
{
    private const uint Silent = 0x0004;
    private const uint AllowUndo = 0x0040;
    private const uint NoErrorUi = 0x0400;
    private const uint WarnBeforePermanentDelete = 0x4000;
    private const uint EarlyFailure = 0x00100000;
    private const uint RecycleOnDelete = 0x00080000;

    internal static void Move(string path)
    {
        var root = Path.GetPathRoot(path) ?? throw new IOException("无法确定音频所在的磁盘");
        if (new DriveInfo(root).DriveType != DriveType.Fixed)
            throw new IOException("音频所在位置不可使用 Windows 回收站");
        var check = new RecycleBinInfo { Size = Marshal.SizeOf<RecycleBinInfo>() };
        Marshal.ThrowExceptionForHR(SHQueryRecycleBin(root, ref check));

        Exception? failure = null;
        // Shell file operations use an STA even when initiated by a library worker.
        var shellThread = new Thread(() =>
        {
            try { MoveOnShellThread(path); }
            catch (Exception error) { failure = error; }
        }) { IsBackground = true };
        shellThread.SetApartmentState(ApartmentState.STA);
        shellThread.Start();
        shellThread.Join();
        if (failure is not null) throw new IOException("Windows 回收站未接收音频", failure);
    }

    private static void MoveOnShellThread(string path)
    {
        var type = Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), throwOnError: true)!;
        var operation = (IFileOperation)Activator.CreateInstance(type)!;
        var itemType = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
        try
        {
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, ref itemType, out var item));
            try
            {
                operation.SetOperationFlags(Silent | AllowUndo | NoErrorUi | WarnBeforePermanentDelete | RecycleOnDelete | EarlyFailure);
                operation.DeleteItem(item, IntPtr.Zero);
                operation.PerformOperations();
                operation.GetAnyOperationsAborted(out var aborted);
                if (aborted) throw new IOException("Windows 回收站操作已取消");
            }
            finally { Marshal.Release(item); }
        }
        finally { Marshal.FinalReleaseComObject(operation); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RecycleBinInfo { public int Size; public long Bytes, Count; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
    private static extern int SHQueryRecycleBin(string root, ref RecycleBinInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out IntPtr item);

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(IntPtr sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(IntPtr dialog);
        void SetProperties(IntPtr properties);
        void SetOwnerWindow(IntPtr owner);
        void ApplyPropertiesToItem(IntPtr item);
        void ApplyPropertiesToItems(IntPtr items);
        void RenameItem(IntPtr item, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        void RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        void MoveItem(IntPtr item, IntPtr destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        void MoveItems(IntPtr items, IntPtr destination);
        void CopyItem(IntPtr item, IntPtr destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        void CopyItems(IntPtr items, IntPtr destination);
        void DeleteItem(IntPtr item, IntPtr sink);
        void DeleteItems(IntPtr items);
        void NewItem(IntPtr destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name,
            [MarshalAs(UnmanagedType.LPWStr)] string template, IntPtr sink);
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
