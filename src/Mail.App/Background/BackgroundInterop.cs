using System.Runtime.InteropServices;

namespace Mail.App.Background;

/// <summary>
/// Holds the Win32 calls of the tray icon, the tray menu, the app identity of the notifications and the single
/// instance.
/// </summary>
internal static unsafe partial class BackgroundInterop
{
    public const uint WM_NULL        = 0x0000;
    public const uint WM_CONTEXTMENU = 0x007B;
    public const uint WM_APP         = 0x8000;

    public const uint NIM_ADD        = 0x0;
    public const uint NIM_MODIFY     = 0x1;
    public const uint NIM_DELETE     = 0x2;
    public const uint NIM_SETVERSION = 0x4;
    public const uint NIF_MESSAGE    = 0x01;
    public const uint NIF_ICON       = 0x02;
    public const uint NIF_TIP        = 0x04;
    public const uint NIF_SHOWTIP    = 0x80;
    public const uint NOTIFYICON_VERSION_4 = 4;
    public const uint NIN_SELECT     = 0x0400;
    public const uint NIN_KEYSELECT  = 0x0401;

    public const uint MF_STRING      = 0x0000;
    public const uint MF_SEPARATOR   = 0x0800;
    public const uint TPM_RIGHTBUTTON = 0x0002;
    public const uint TPM_RETURNCMD  = 0x0100;

    public const int SM_CXSMICON = 49;

    /// <summary>
    /// The data of a notification area icon (NOTIFYICONDATAW). The text fields are fixed buffers, so the struct is
    /// blittable.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        public fixed char szTip[128];
        public uint dwState;
        public uint dwStateMask;
        public fixed char szInfo[256];
        public uint uVersion;
        public fixed char szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool Shell_NotifyIconW(uint message, NOTIFYICONDATAW* data);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int SetCurrentProcessExplicitAppUserModelID(string appId);

    public const int APPMODEL_ERROR_NO_PACKAGE = 15700;

    [LibraryImport("kernel32.dll")]
    public static partial int GetCurrentPackageFullName(ref uint length, char* name);

    [LibraryImport("user32.dll")]
    public static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AppendMenuW(nint menu, uint flags, nuint id, string? text);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetMenuDefaultItem(nint menu, uint item, uint byPosition);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyMenu(nint menu);

    [LibraryImport("user32.dll")]
    public static partial int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint parameters);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetCursorPos(Windowing.WindowInterop.POINT* point);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyIcon(nint icon);

    // =========================================================================
    // FILE ICONS (FileIcons)
    // =========================================================================

    public const uint FILE_ATTRIBUTE_NORMAL   = 0x80;
    public const uint SHGFI_ICON              = 0x100;
    public const uint SHGFI_LARGEICON         = 0x0;
    public const uint SHGFI_USEFILEATTRIBUTES = 0x10;
    public const uint DI_NORMAL               = 0x3;

    /// <summary>The SHFILEINFOW of SHGetFileInfoW, blittable.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SHFILEINFOW
    {
        public nint HIcon;
        public int IIcon;
        public uint Attributes;
        public fixed char DisplayName[260];
        public fixed char TypeName[80];
    }

    /// <summary>The BITMAPINFOHEADER of a 32-bpp DIB section.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint SHGetFileInfoW(string path, uint attributes, SHFILEINFOW* info, uint size, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DrawIconEx(nint dc, int x, int y, nint icon, int width, int height, uint step, nint brush, uint flags);

    [LibraryImport("gdi32.dll")]
    public static partial nint CreateCompatibleDC(nint dc);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteDC(nint dc);

    [LibraryImport("gdi32.dll")]
    public static partial nint CreateDIBSection(nint dc, BITMAPINFOHEADER* info, uint usage, void** bits, nint section, uint offset);

    [LibraryImport("gdi32.dll")]
    public static partial nint SelectObject(nint dc, nint item);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteObject(nint item);

    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForSystem();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetNamedPipeServerProcessId(nint pipe, out uint processId);
}
