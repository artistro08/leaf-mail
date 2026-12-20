using Mail.App.Windowing;
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using static Mail.App.Windowing.WindowInterop;

namespace Mail.App.Views;

/// <summary>
/// Shows the title bar of a window: the ☰ button, the app icon, New message and the caption buttons. The search box of
/// the main window sits over its middle. A pop-out compose window shows its subject as a caption title.
/// </summary>
/// <remarks>
/// <para>
/// Copied from the TitleBar of Messages without the content area. The ☰ button toggles the navigation pane. The page
/// title and Back are over the list, not here. WinUI 2.8 has no TitleBar.
/// The window cannot draw a system caption over an island, so this control draws the caption buttons. The title bar
/// input of the window, <see cref="TitleBarInput"/>, gives the row the behavior of a caption. After each layout change,
/// the control sends the window the places of the row and the caption buttons.
/// </para>
/// <para>
/// The caption buttons take no pointer input. The input window reports hover and press, and it runs the click as the
/// system command. The Click handlers are for UI Automation, such as Narrator and the UI tests, which invokes them
/// directly.
/// </para>
/// </remarks>
public sealed partial class TitleBar : UserControl
{
    private readonly List<FrameworkElement> _passthrough = [];
    private XamlWindow? _window;
    private TitleBarLayout? _lastLayout;
    private bool _isActive = true;

    /// <summary>
    /// Creates the title bar. <see cref="Attach"/> connects it to its window.
    /// </summary>
    public TitleBar()
    {
        InitializeComponent();
        LayoutUpdated += (_, _) => RecomputeDragRegions();
    }

    /// <summary>
    /// Occurs when the user presses the ☰ button. The window then opens or closes the navigation pane.
    /// </summary>
    public event EventHandler? PaneToggleRequested;

    /// <summary>
    /// Occurs when the user presses New message.
    /// </summary>
    public event EventHandler? ComposeRequested;

    /// <summary>
    /// Gets or sets whether New message shows. It shows while the mail shows, and not on sign-in or in a pop-out.
    /// </summary>
    public bool IsComposeButtonVisible
    {
        get => ComposeButton.Visibility == Visibility.Visible;
        set => ComposeButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Gets or sets whether the ☰ button shows. Sign-in has no pane, so the button and its gaps go away there.
    /// </summary>
    public bool IsPaneToggleButtonVisible
    {
        get => MenuButton.Visibility == Visibility.Visible;
        set
        {
            MenuButton.Visibility    = value ? Visibility.Visible : Visibility.Collapsed;
            LeftEdgeColumn.Width     = new GridLength(value ? 2 : 16);
            MenuGapColumn.Width      = new GridLength(value ? 10 : 0);
        }
    }

    /// <summary>
    /// Gets or sets the caption title after the icon, such as the subject of a pop-out compose window, or an empty
    /// string for none. UI Automation names the title bar by it, as for the TitleBar of WinUI 3.
    /// </summary>
    public string Title
    {
        get => CaptionText.Text;
        set
        {
            CaptionText.Text       = value;
            CaptionText.Visibility = value.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(this, value);
        }
    }

    /// <summary>
    /// Makes this control the title bar of the window. Its row drags the window, and its caption buttons work.
    /// </summary>
    /// <param name="window">The main window.</param>
    internal void Attach(XamlWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);

        _window                        = window;
        window.CaptionButtonsChanged  += (_, state) => ShowCaptionState(state.Hovered, state.Pressed);
        window.BoundsChanged          += (_, _) => ShowMaximized();
        window.Activated              += (_, active) =>
        {
            _isActive = active;
            _ = VisualStateManager.GoToState(this, active ? "Active" : "Deactivated", false);
            ShowCaptionState(0, 0);
        };
    }

    /// <summary>
    /// Makes an element over the title bar row, such as the search box, take the pointer. The row does not drag the
    /// window there.
    /// </summary>
    /// <param name="element">The element.</param>
    internal void AddPassthrough(FrameworkElement element) => _passthrough.Add(element);

    /// <summary>
    /// Gives the title bar a UI Automation element, named by its title. A UserControl has none.
    /// </summary>
    /// <returns>The automation peer of the title bar.</returns>
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    // Sends the window the current places of the row and the caption buttons. It runs after each layout pass and does
    // nothing unless something moved.
    private void RecomputeDragRegions()
    {
        if (_window is null || XamlRoot is not { } root || ActualWidth <= 0)
        {
            return;
        }

        double scale = root.RasterizationScale;
        if (ToClient(this, scale) is not { } bar || ToClient(MinimizeButton, scale) is not { } minimize
            || ToClient(MaximizeButton, scale) is not { } maximize || ToClient(CloseButton, scale) is not { } close)
        {
            return;
        }

        // The ☰ button, the icon, New message and each element from AddPassthrough are holes in the drag row. A hidden
        // element has no bounds.
        RECT[] holes = [.. _passthrough.Prepend(ComposeButton).Prepend(IconImage).Prepend(MenuButton).Where(hole => hole.Visibility == Visibility.Visible)
            .Select(hole => ToClient(hole, scale)).OfType<RECT>()];
        var layout   = new TitleBarLayout(bar, minimize, maximize, close, holes);
        if (_lastLayout is { } last && last.Bar.Equals(bar) && last.Minimize.Equals(minimize) && last.Maximize.Equals(maximize) && last.Close.Equals(close)
            && last.Passthrough.SequenceEqual(holes))
        {
            return;
        }

        _lastLayout = layout;
        _window.SetTitleBar(layout);
    }

    // Gives the bounds of an element in client pixels of the window. The island fills the client area from its top
    // left.
    private static RECT? ToClient(FrameworkElement element, double scale)
    {
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return null;
        }

        Rect bounds = element.TransformToVisual(null).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        return new RECT
        {
            Left   = (int)Math.Round(bounds.Left * scale),
            Top    = (int)Math.Round(bounds.Top * scale),
            Right  = (int)Math.Round(bounds.Right * scale),
            Bottom = (int)Math.Round(bounds.Bottom * scale),
        };
    }

    // Shows hover and press as the input window reports them. The glyphs dim while the window is inactive.
    private void ShowCaptionState(int hovered, int pressed)
    {
        ShowCaptionState(MinimizeButton, HTMINBUTTON, hovered, pressed);
        ShowCaptionState(MaximizeButton, HTMAXBUTTON, hovered, pressed);
        ShowCaptionState(CloseButton, HTCLOSE, hovered, pressed);
    }

    private void ShowCaptionState(Button button, int hit, int hovered, int pressed)
    {
        string state = pressed == hit ? "Pressed" : hovered == hit ? "PointerOver" : _isActive ? "Normal" : "Inactive";
        _ = VisualStateManager.GoToState(button, state, false);
    }

    // Maximize becomes Restore while the window is maximized.
    private void ShowMaximized()
    {
        bool maximized         = _window?.IsMaximized == true;
        MaximizeButton.Content = maximized ? "" : "";
        AutomationProperties.SetName(MaximizeButton, maximized ? "Restore" : "Maximize");
    }

    private void OnMenuClick(object sender, RoutedEventArgs e) => PaneToggleRequested?.Invoke(this, EventArgs.Empty);

    private void OnComposeClick(object sender, RoutedEventArgs e) => ComposeRequested?.Invoke(this, EventArgs.Empty);

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => RunCommand(SC_MINIMIZE);

    private void OnMaximizeClick(object sender, RoutedEventArgs e) => RunCommand(_window?.IsMaximized == true ? SC_RESTORE : SC_MAXIMIZE);

    private void OnCloseClick(object sender, RoutedEventArgs e) => RunCommand(SC_CLOSE);

    private void RunCommand(int command)
    {
        if (_window is { } window)
        {
            _ = PostMessageW(window.Hwnd, WM_SYSCOMMAND, command, 0);
        }
    }
}
