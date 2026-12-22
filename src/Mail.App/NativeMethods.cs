using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32 | DllImportSearchPath.AssemblyDirectory)]

namespace Mail.App;

/// <summary>
/// Holds the Win32 calls of the single instance, the start-up error, the taskbar message of
/// <see cref="Windowing.XamlWindow"/> and the modifier keys of the mail shortcuts.
/// </summary>
internal static partial class NativeMethods
{
    public const uint MB_ICONERROR = 0x10;

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int MessageBoxW(nint owner, string text, string caption, uint type);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint RegisterWindowMessageW(string message);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AllowSetForegroundWindow(uint processId);

    [LibraryImport("user32.dll")]
    public static partial short GetKeyState(int virtualKey);

#if EnableTestHooks
    // Opens a printer by its name, for TestHooks.OpenPdfPrinter.
    [LibraryImport("gdi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateDCW(string? driver, string device, string? port, nint mode);
#endif

    /// <summary>Key up for <see cref="keybd_event"/>.</summary>
    public const uint KEYEVENTF_KEYUP = 0x2;

    // Presses a key, for Win+. that opens the emoji panel when CoreInputView can't in the island (ReactionPicker).
    [LibraryImport("user32.dll")]
    public static partial void keybd_event(byte virtualKey, byte scan, uint flags, nuint extra);
}
