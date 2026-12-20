using Mail.App.Windowing;
using static Mail.App.Background.BackgroundInterop;

namespace Mail.App.Background;

/// <summary>
/// Shows the icon of the app in the notification area, and its menu: Open, New email, Settings and Exit.
/// </summary>
/// <remarks>
/// <para>
/// The icon uses the main window for its messages, through <see cref="XamlWindow.MessageHook"/>. That window stays
/// while it is hidden, so the icon works in the background. The icon uses NOTIFYICON_VERSION_4. Thus a click or Enter
/// comes as NIN_SELECT or NIN_KEYSELECT, and a right-click or the menu key as WM_CONTEXTMENU.
/// </para>
/// <para>
/// After an Explorer restart, Windows sends "TaskbarCreated" to every top-level window, and the icon goes on the tray
/// again, with its icon loaded at the scale of that moment. A change of the display scale loads the icon again. The
/// menu is a native Win32 popup menu.
/// </para>
/// </remarks>
internal sealed unsafe class TrayIcon : IDisposable
{
    /// <summary>The menu commands.</summary>
    internal enum Command
    {
        /// <summary>No command: the menu closed.</summary>
        None,

        /// <summary>Shows the window.</summary>
        Open,

        /// <summary>Opens a new email.</summary>
        NewEmail,

        /// <summary>Opens Settings.</summary>
        Settings,

        /// <summary>Quits the app.</summary>
        Exit,
    }

    private const uint IconId          = 1;
    private const uint CallbackMessage = WM_APP + 1;

    private static readonly uint TaskbarCreated = NativeMethods.RegisterWindowMessageW("TaskbarCreated");

    private readonly XamlWindow _window;
    private readonly string _tip;
    private nint _icon;
    private bool _shown;

    /// <summary>
    /// Creates the icon for a window. It shows on <see cref="Show"/>.
    /// </summary>
    /// <param name="window">The main window, which gets the messages of the icon.</param>
    /// <param name="tip">The hover text, which screen readers also read.</param>
    public TrayIcon(XamlWindow window, string tip)
    {
        _window            = window;
        _tip               = tip;
        window.MessageHook = OnMessage;
    }

    /// <summary>
    /// Occurs on a left-click or Enter on the icon.
    /// </summary>
    public event Action? Invoked;

    /// <summary>
    /// Occurs when the user picks a command of the menu.
    /// </summary>
    public event Action<Command>? CommandInvoked;

    /// <summary>
    /// Puts the icon on the tray. When Explorer is not ready yet, the icon comes with TaskbarCreated.
    /// </summary>
    public void Show()
    {
        if (_shown)
        {
            return;
        }

        _shown = true;
        Add();
        TestHooks.Record("tray.txt", "shown", append: false);
    }

    /// <summary>
    /// Removes the icon from the tray.
    /// </summary>
    public void Hide()
    {
        if (!_shown)
        {
            return;
        }

        _shown = false;
        NOTIFYICONDATAW data = Data(0);
        _ = Shell_NotifyIconW(NIM_DELETE, &data);
        TestHooks.Record("tray.txt", "hidden", append: false);
    }

    /// <summary>
    /// Shows the menu at a screen point and raises <see cref="CommandInvoked"/> for the pick.
    /// </summary>
    /// <param name="x">The x of the point in physical pixels.</param>
    /// <param name="y">The y of the point in physical pixels.</param>
    public void ShowMenu(int x, int y)
    {
        nint menu = CreatePopupMenu();
        _ = AppendMenuW(menu, MF_STRING, (nuint)Command.Open, "Open");
        _ = AppendMenuW(menu, MF_STRING, (nuint)Command.NewEmail, "New email");
        _ = AppendMenuW(menu, MF_STRING, (nuint)Command.Settings, "Settings");
        _ = AppendMenuW(menu, MF_SEPARATOR, 0, null);
        _ = AppendMenuW(menu, MF_STRING, (nuint)Command.Exit, "Exit");
        _ = SetMenuDefaultItem(menu, (uint)Command.Open, 0);

        // Windows closes the menu on a click outside it only when its window is in front.
        _ = WindowInterop.SetForegroundWindow(_window.Hwnd);
        var command = (Command)TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, x, y, _window.Hwnd, 0);
        _ = WindowInterop.PostMessageW(_window.Hwnd, WM_NULL, 0, 0);
        _ = DestroyMenu(menu);
        if (command != Command.None)
        {
            CommandInvoked?.Invoke(command);
        }
    }

    /// <summary>
    /// Shows the menu at the pointer.
    /// </summary>
    public void ShowMenuAtPointer()
    {
        WindowInterop.POINT point;
        _ = GetCursorPos(&point);
        ShowMenu(point.X, point.Y);
    }

    /// <summary>
    /// Removes the icon and frees its image.
    /// </summary>
    public void Dispose()
    {
        Hide();
        _window.MessageHook = null;
        if (_icon != 0)
        {
            _ = DestroyIcon(_icon);
            _icon = 0;
        }
    }

    // Loads the small icon at the scale of the taskbar now. The .ico holds an image for each size.
    private void LoadIcon()
    {
        int size  = WindowInterop.GetSystemMetricsForDpi(SM_CXSMICON, GetDpiForSystem());
        nint icon = WindowInterop.LoadImageW(0, Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"), WindowInterop.IMAGE_ICON, size, size, WindowInterop.LR_LOADFROMFILE);
        if (icon == 0)
        {
            return;
        }

        if (_icon != 0)
        {
            _ = DestroyIcon(_icon);
        }

        _icon = icon;
    }

    private void Add()
    {
        LoadIcon();

        // A copy that crashed can leave its icon. A delete first clears it, and does nothing otherwise.
        NOTIFYICONDATAW data = Data(0);
        _ = Shell_NotifyIconW(NIM_DELETE, &data);
        data = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        if (Shell_NotifyIconW(NIM_ADD, &data))
        {
            data.uVersion = NOTIFYICON_VERSION_4;
            _ = Shell_NotifyIconW(NIM_SETVERSION, &data);
        }
    }

    private NOTIFYICONDATAW Data(uint flags)
    {
        var data = new NOTIFYICONDATAW
        {
            cbSize           = (uint)sizeof(NOTIFYICONDATAW),
            hWnd             = _window.Hwnd,
            uID              = IconId,
            uFlags           = flags,
            uCallbackMessage = CallbackMessage,
            hIcon            = _icon,
        };
        _tip.AsSpan(0, Math.Min(_tip.Length, 127)).CopyTo(new Span<char>(data.szTip, 128));
        return data;
    }

    // Takes the messages of the icon. TaskbarCreated also goes on to the window.
    private bool OnMessage(uint msg, nint wParam, nint lParam)
    {
        if (msg == CallbackMessage)
        {
            switch ((uint)(lParam & 0xFFFF))
            {
                case NIN_SELECT:
                case NIN_KEYSELECT:
                    Invoked?.Invoke();
                    break;

                case WM_CONTEXTMENU:
                    ShowMenu((short)(wParam & 0xFFFF), (short)((wParam >> 16) & 0xFFFF));
                    break;
            }

            return true;
        }

        if (msg == TaskbarCreated && _shown)
        {
            Add();
        }

        // A new display scale needs the icon at the new size.
        if (msg == WindowInterop.WM_DPICHANGED && _shown)
        {
            LoadIcon();
            NOTIFYICONDATAW data = Data(NIF_ICON);
            _ = Shell_NotifyIconW(NIM_MODIFY, &data);
        }

        return false;
    }
}
