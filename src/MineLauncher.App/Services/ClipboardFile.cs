using System.Runtime.InteropServices;

namespace MineLauncher.App.Services;

/// <summary>
/// Кладёт файл в буфер обмена Windows как файл (CF_HDROP): его можно вставить в Telegram,
/// Discord или проводник, а не отправлять путь текстом.
/// </summary>
public static class ClipboardFile
{
    private const uint CfHDrop = 15;
    private const uint GmemMoveable = 0x0002;
    private const int DropFilesSize = 20;

    [StructLayout(LayoutKind.Sequential)]
    private struct DropFiles
    {
        public uint pFiles;
        public int x;
        public int y;
        public int fNC;
        public int fWide;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    /// <summary>True when Windows accepted the file into the clipboard.</summary>
    public static bool TryCopy(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        var fullPath = Path.GetFullPath(filePath);
        var pathBytes = (fullPath.Length + 2) * sizeof(char);
        var totalSize = DropFilesSize + pathBytes;

        var handle = GlobalAlloc(GmemMoveable, (UIntPtr)totalSize);
        if (handle == IntPtr.Zero)
            return false;

        var buffer = GlobalLock(handle);
        if (buffer == IntPtr.Zero)
        {
            GlobalFree(handle);
            return false;
        }

        try
        {
            var header = new DropFiles
            {
                pFiles = DropFilesSize,
                fWide = 1
            };

            Marshal.StructureToPtr(header, buffer, fDeleteOld: false);
            Marshal.Copy(fullPath.ToCharArray(), 0, IntPtr.Add(buffer, DropFilesSize), fullPath.Length);

            // Двойной нулевой терминатор: конец строки и конец списка файлов.
            Marshal.WriteInt16(IntPtr.Add(buffer, DropFilesSize + fullPath.Length * sizeof(char)), 0);
            Marshal.WriteInt16(IntPtr.Add(buffer, DropFilesSize + (fullPath.Length + 1) * sizeof(char)), 0);
        }
        finally
        {
            GlobalUnlock(handle);
        }

        if (!OpenClipboard(IntPtr.Zero))
        {
            GlobalFree(handle);
            return false;
        }

        try
        {
            if (!EmptyClipboard())
                return false;

            if (SetClipboardData(CfHDrop, handle) == IntPtr.Zero)
                return false;

            // Владение памятью перешло буферу обмена: GlobalFree здесь запрещён.
            handle = IntPtr.Zero;
            return true;
        }
        finally
        {
            CloseClipboard();
            if (handle != IntPtr.Zero)
                GlobalFree(handle);
        }
    }
}

