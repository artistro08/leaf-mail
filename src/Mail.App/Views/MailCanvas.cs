using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Mail.App.Core;
using Mail.App.Windowing;
using Windows.Devices.Input;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Input;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Hosting;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Rectangle = Windows.UI.Xaml.Shapes.Rectangle;

namespace Mail.App.Views;

/// <summary>
/// Shows the body of one message as tiles that the core draws, on the paper that the core gives.
/// </summary>
/// <remarks>
/// <para>
/// The mail behaves as a web page in a browser: 1 CSS px is 1 DIP and the layout width is the width of the canvas. The
/// core shrinks content that is wider than the canvas to fit, down to half its size. Content that is wider still, such
/// as a 2000 px table, makes the tiles wider, and the canvas scrolls it sideways in its own horizontal scroller (<c>MailScroll_&lt;id&gt;</c>).
/// </para>
/// <para>
/// The canvas owns one render document while it is loaded, and closes it when it unloads. Tiles are 1024 device pixels
/// high. A tile is made when it comes within one viewport of the visible part of the scroller, and released when it
/// is more than three viewports away. The scroller is the nearest <see cref="ScrollViewer"/> above the canvas that
/// scrolls up and down, so a conversation scrolls as one page. In list mode that is the scroller of the list.
/// </para>
/// <para>
/// When the width changes, <c>render_resize</c> lays out the mail again at once, as a browser does. Only one call runs
/// at a time; changes during a call give one more call after it. The new tiles show in a new layer on top of the old
/// one. The old layer goes when the new layer covers the visible part, so a resize never shows blank paper. Until then
/// the old layer shows at its own size, never scaled, so the text never changes size. A layer wider than its viewport
/// scrolls sideways.
/// </para>
/// <para>
/// One worker per canvas draws the tiles one at a time. Before each tile it picks the next missing tile in the view
/// as it is now, so a fast scroll never queues stale tiles. The tile draws on the thread pool into a pooled buffer,
/// and the UI thread copies it into a bitmap. Each tile draws inside the gate of its document, and only for the current
/// layer. A resize and the close take the same gate, so no tile draws after the close or at a width that is gone.
/// </para>
/// <para>
/// At most one old layer stays under the current one: the first old layer, or a newer one when it covers the view. A
/// replaced layer that is only partly drawn goes at once, so a long drag does not keep layers.
/// </para>
/// <para>
/// In the dark theme, with <see cref="DarkMail"/> on and no high contrast, the core draws the mail with dark colors.
/// A change of the theme, of the setting or of <see cref="ShowOriginal"/> calls <c>render_set_dark</c> in the same
/// one-at-a-time loop as a resize. It needs no new layout: the new colors show in a new layer of tiles, and the old
/// tiles go at once, so the old colors never show through.
/// </para>
/// <para>
/// The text of the mail can be selected as in a browser: a drag selects, a double-click selects a word, and Ctrl+A
/// selects all of it. The selection lives in the core and shows as rectangles over the tiles, so no tile draws again.
/// A click (a press and a release within 4 DIPs) clears the selection and opens the link under it. The selection goes
/// when the mail is laid out again at another width; a change of colors keeps it.
/// </para>
/// <para>
/// Animated GIFs play as in a browser. While "Show animations in Windows" is on, the core leaves up to 20 of
/// them out of the tiles, and each layer shows them as images over its tiles, at the boxes and clips that the core
/// gives. The images take no input. With the setting off, the tiles show the first frame.
/// </para>
/// <para>
/// where Direct3D starts (WARP included), none of the tiles above are used. The mail draws live on every frame
/// into the swap chain of a <see cref="SwapChainPanel"/>, as a browser does, through the native presenter of the core
/// (<c>mail_d2d_*</c>), on the UI thread:
/// </para>
/// <list type="bullet">
/// <item>A change of width or scale lays out again synchronously in the same frame, and the swap chain resizes and
/// presents before the frame ends. A layout that takes more than 12 ms leaves the last layout on screen, clipped and
/// never scaled, and finishes on the next frames.</item>
/// <item>The panel is pinned to the viewport of the scroller by a composition expression, so it never scrolls. The
/// scroll offset goes into the draw: in <c>ViewChanging</c>, in <c>ViewChanged</c>, and on each
/// <see cref="CompositionTarget.Rendering"/> while a scroll is in flight.</item>
/// <item>The swap chain has a matrix transform of 1 / scale, so its pixels show 1:1 and nothing stretches. It grows in
/// steps ahead of the size it needs, so a drag seldom resizes it.</item>
/// <item>Text measures and draws with DirectWrite, so the selection, the links and the image menu hit what shows. The
/// GIFs play in the presenter, so the GIF images over the tiles are not used.</item>
/// </list>
/// <para>
/// When the presenter does not start, every canvas of the process draws tiles from then on.
/// </para>
/// </remarks>
internal sealed partial class MailCanvas : Grid
{
    private const int TileHeight = 1024;

    // A failed tile gets one more try. A drawn tile clears its count, so it can draw again after a release.
    private const int MaxTileAttempts = 2;

    // The most animated GIFs that play in one mail, and the largest one (as base64 from the core).
    private const int MaxAnimated       = 20;
    private const int MaxAnimationBytes = 20 * 1024 * 1024;

    private readonly uint _account;
    private readonly long _messageId;

    // The stored signature that the canvas shows in place of a message, or null.
    private readonly string? _sendAs;
    private readonly List<Layer> _oldLayers = [];

    // The paper as the core last gave it. See ShowPaper.
    private string _corePaper = "";

    // The surface has the size of the content and scrolls sideways. It has the layers, and the selection over them.
    private readonly Grid _surface = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly Grid _tiles   = new();

    // The playing GIFs of all layers, above the tiles. The core leaves the GIFs out of the tiles, so the GIFs of an old
    // layer stay until the new layer has its own, and a resize never shows a hole. See PlayAnimations.
    private readonly Canvas _gifs = new() { IsHitTestVisible = false };
    private readonly SelectionOverlay _overlay = new() { IsHitTestVisible = false };

    // The selection calls wait in order, one at a time. A newer extend replaces one that waits, so the newest point
    // wins.
    private readonly List<(string Mode, Point At)> _selects = [];

    // The horizontal scroller of the surface.
    private readonly ScrollViewer _mailScroll;

    private Layer? _layer;
    private ScrollViewer? _scroller;
    private XamlRoot? _root;
    private bool _loaded;
    private bool _showImages;
    private bool _opening;

    // The newest render_changed that came while an open still waited for its reply, so its document was not shown yet.
    private CoreEvent? _earlyChange;
    private int _openVersion;
    private bool _resizing;
    private bool _resizeAgain;
    private Task _draw = Task.CompletedTask;

    // Live resize: while the width keeps changing, each layout runs at a lower scale, so its few visible tiles paint
    // fast and the text reflows on almost every frame of the drag, as in Spark. 150 ms after the last change the mail
    // lays out again at full scale. It is a fresh render at the new width, never a stretched old tile.
    private readonly DispatcherTimer _settle = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private bool _live;

    // LEAF_MAIL_TIMING=1 writes the time of each layout and tile to mail.log: numbers only, no mail text.
    private static readonly bool s_timing = Environment.GetEnvironmentVariable("LEAF_MAIL_TIMING") == "1";
    private bool _original;
    private bool _alreadyDark;
    private Point? _hoverAt;
    private Point _hitAt = new(double.NaN, double.NaN);
    private bool _hitting;
    private bool _inside;
    private int _cursor = PointerCursor.Arrow;
    private Point? _press;
    private bool _dragging;
    private bool _wordPress;
    private bool _selecting;

    // True while the core leaves the animated GIFs out of the tiles and the canvas plays them over the tiles.
    private bool _animate;

    // The animated GIFs of the open document by their key, so a new layer reuses them.
    private readonly Dictionary<string, Task<BitmapImage?>> _animations = new(StringComparer.Ordinal);

    // =========================================================================
    // DIRECT2D
    // =========================================================================

    // The time of a frame that layout, upload and draw share. The layout gets what the last draw left, at least
    // MinLayoutMs; past it, the last layout shows, clipped, until it is done. Images upload in what is left after it,
    // at most MaxUploadMs, so a mail with many images fills in over a few frames.
    private const double FrameBudgetMs = 12;
    private const double MinLayoutMs   = 4;
    private const double MaxUploadMs   = 4;

    // The panel grows in steps of this many DIPs, and always this much ahead of the size it needs, so a drag of the
    // window seldom resizes the swap chain, and its new size is there before the canvas grows into it.
    private const double PanelStep   = 256;
    private const double PanelMargin = 64;

    // The largest side of a swap chain in device pixels.
    private const double MaxBufferPx = 16384;

    // True once a presenter did not start: from then on every canvas draws tiles.
    private static bool s_d2dFailed;

    // The panel and its presenter. The panel sits at the top of the canvas and is pinned to the viewport of the
    // scroller by a composition expression; XAML never moves it.
    private readonly PanelHost _view = new() { IsHitTestVisible = false };
    private readonly DispatcherTimer _gifTimer = new();
    private SwapChainPanel? _panel;
    private nuint _presenter;
    private Windows.UI.Composition.CompositionPropertySet? _pin;
    private double _pinTop = double.NaN;

    // True while the open document draws through the presenter: it was opened with DirectWrite text.
    private bool _gpu;

    // The size of the panel in DIPs, and of its swap chain in device pixels. 0 while the buffers are freed.
    private double _panelWidth;
    private double _panelHeight;
    private Rect _panelClip;
    private bool _buffers;

    // The presenter needs a new scene: new colors, new size after remote images, or a new document.
    private bool _sceneDirty = true;

    // The presenter lost its images (a new device): the next scene sends them all.
    private bool _resend = true;

    // The document whose scene the presenter has, and a count of the scenes, for the frame check.
    private ulong? _sceneDoc;
    private int _scenes;

    // True while a layout runs past its budget, or the last scene was laid out for another width.
    private bool _pending;

    // True while images of the last scene still wait to upload.
    private bool _uploading;

    // True from ViewChanging until the last ViewChanged of a scroll, with the offset that the scroller goes to.
    private bool _scrolling;
    private double? _scrollTarget;

    // The next CompositionTarget.Rendering brings the presenter up to date (_frameWanted) or only draws (_drawDirty).
    // Events only set these, so the panel presents at most once per screen refresh.
    private bool _frameWanted;
    private bool _drawDirty;
    private bool _forceDraw;
    private bool _rendering;
    private double _drawMs;
    private (float Top, uint Width, uint Height, float Scale, uint Paper, bool Animate, int Scene)? _lastDraw;

    /// <summary>
    /// Creates the canvas of a message. The document opens when the canvas is loaded and has a width.
    /// </summary>
    /// <param name="account">The account of the message.</param>
    /// <param name="messageId">The message ID.</param>
    /// <param name="showImages">True to load remote images at once.</param>
    public MailCanvas(uint account, long messageId, bool showImages)
    {
        _account    = account;
        _messageId  = messageId;
        _showImages = showImages;
        Background  = new SolidColorBrush(Paper);
        AutomationProperties.SetAutomationId(this, "MailCanvas_" + messageId.ToString(CultureInfo.InvariantCulture));
        AutomationProperties.SetName(this, "Message");

        _surface.Children.Add(_view);
        _surface.Children.Add(_tiles);
        _surface.Children.Add(_gifs);
        _surface.Children.Add(_overlay);
        _overlay.Fill = Application.Current.Resources.TryGetValue("AccentFillColorSelectedTextBackgroundBrush", out object brush) ? brush as Brush : null;
        AutomationProperties.SetAutomationId(_overlay, "Selection_" + messageId.ToString(CultureInfo.InvariantCulture));

        // The scroller takes the keyboard focus for Ctrl+C and Ctrl+A. The ring shows only after key input.
        _mailScroll = new ScrollViewer
        {
            Content                       = _surface,
            HorizontalScrollMode          = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode            = ScrollMode.Disabled,
            VerticalScrollBarVisibility   = ScrollBarVisibility.Disabled,
            ZoomMode                      = ZoomMode.Disabled,
            IsTabStop                     = true,
            UseSystemFocusVisuals         = true,
        };
        AutomationProperties.SetAutomationId(_mailScroll, "MailScroll_" + messageId.ToString(CultureInfo.InvariantCulture));
        AutomationProperties.SetName(_mailScroll, "Message content");
        Children.Add(_mailScroll);

        // The mail does not scroll up and down, so the page keys scroll the conversation around it.
        _mailScroll.AddHandler(KeyDownEvent, new KeyEventHandler(OnPageKey), handledEventsToo: true);

        // A click puts the focus in the mail. The reader must not scroll to the top of a tall mail for it.
        _mailScroll.BringIntoViewRequested += (_, e) => e.Handled = !InputMode.Keyboard;

        Loaded             += OnLoaded;
        Unloaded           += OnUnloaded;
        SizeChanged        += OnSizeChanged;
        _settle.Tick       += (_, _) =>
        {
            _settle.Stop();
            _live = false;
            Relayout();
        };
        _gifTimer.Tick     += (_, _) =>
        {
            _gifTimer.Stop();
            _forceDraw = true;
            RequestDraw();
        };
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPointerPressed), handledEventsToo: true);
        AddHandler(PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), handledEventsToo: true);
        AddHandler(DoubleTappedEvent, new DoubleTappedEventHandler(OnDoubleTapped), handledEventsToo: true);
        PointerCaptureLost += (_, _) => (_press, _dragging) = (null, false);
        // A touch pan that the scroller takes over cancels the touch press, so the press does not stay for the mouse.
        AddHandler(PointerCanceledEvent, new PointerEventHandler((_, _) => (_press, _dragging) = (null, false)), handledEventsToo: true);
        AddHandler(PointerMovedEvent, new PointerEventHandler(OnPointerMoved), handledEventsToo: true);
        PointerExited      += (_, _) => (_inside, _cursor, _hoverAt, _hitAt) = (false, PointerCursor.Arrow, null, new Point(double.NaN, double.NaN));
        ContextRequested   += OnContextRequested;
        ActualThemeChanged += (_, _) => Recolor();
    }

    /// <summary>
    /// Creates the canvas of a stored signature of an account, for the compose pane. The core lays out its sanitized
    /// copy; the app never has the HTML.
    /// </summary>
    /// <param name="account">The account of the signature.</param>
    /// <param name="sendAs">The sendAs address of the signature.</param>
    /// <param name="showImages">True to load remote images at once.</param>
    public MailCanvas(uint account, string sendAs, bool showImages)
        : this(account, 0, showImages)
    {
        _sendAs = sendAs;
        AutomationProperties.SetAutomationId(this, "SignatureCanvas");
        AutomationProperties.SetName(this, "Signature");
        AutomationProperties.SetAutomationId(_mailScroll, "SignatureScroll");
        AutomationProperties.SetName(_mailScroll, "Signature content");
    }

    /// <summary>
    /// Occurs when the setting "Dark mode for emails" changes.
    /// </summary>
    internal static event Action? DarkMailChanged;

    /// <summary>
    /// Gets or sets the setting "Dark mode for emails". It applies only in the dark theme. On by default.
    /// </summary>
    internal static bool DarkMail
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                DarkMailChanged?.Invoke();
            }
        }
    } = true;

    /// <summary>
    /// Occurs when the paper or the colors of the mail change: after an open and after each change of colors.
    /// </summary>
    public event Action? ColorsChanged;

    /// <summary>
    /// Gets the paper under the mail, as the core gives it. Transparent until the document opens.
    /// </summary>
    public Color Paper { get; private set; } = Colors.Transparent;

    /// <summary>
    /// Gets a value indicating whether the dark colors apply: the dark theme, no high contrast and the setting on.
    /// </summary>
    public bool DarkApplies => DarkMail && ActualTheme == ElementTheme.Dark && !HighContrast.HighContrast;

    /// <summary>
    /// Gets a value indicating whether the user can switch between dark and original colors. Mail that is already dark
    /// has nothing to switch.
    /// </summary>
    public bool CanSwitchColors => DarkApplies && !_alreadyDark;

    /// <summary>
    /// Gets or sets a value indicating whether the mail shows its original colors where dark colors apply. The choice
    /// lasts as long as the canvas.
    /// </summary>
    public bool ShowOriginal
    {
        get => _original;
        set
        {
            _original = value;
            Recolor();
        }
    }

    // The high contrast state of Windows.
    private static Windows.UI.ViewManagement.AccessibilitySettings HighContrast { get; } = new();

    // The "Show animations in Windows" setting. Off, GIFs show their first frame.
    private static Windows.UI.ViewManagement.UISettings UiSettings { get; } = new();

    // True when the next tiles must show dark colors.
    private bool WantsDark => DarkApplies && !_original;

    /// <summary>
    /// Occurs after each open of the document, with the reply of the core.
    /// </summary>
    public event Action<RenderDoc>? Opened;

    /// <summary>
    /// Occurs when the document does not open, with the text for the user.
    /// </summary>
    public event Action<string>? Failed;

    /// <summary>
    /// Occurs with true when an open has waited <see cref="ReaderPane.LoadingDelay"/> for the core, so the message shows
    /// its loading ring, and with false when the open ends.
    /// </summary>
    public event Action<bool>? LoadingChanged;

    /// <summary>
    /// Occurs when the document has a new layout: after an open, a resize, or remote images that arrived.
    /// </summary>
    public event Action? LayoutChanged;

    /// <summary>
    /// Gets or sets a value indicating whether the quoted history of the message shows. The canvas of a message
    /// starts with it hidden; a signature has none. Set it before the canvas loads, or use <see cref="ShowQuote"/>.
    /// </summary>
    public bool QuoteShown { get; set; } = true;

    /// <summary>
    /// Gets a value indicating whether the message has quoted history that trails it, shown or hidden.
    /// </summary>
    public bool HasQuote { get; private set; }

    /// <summary>
    /// Gets the top of the 32 DIP gap before the shown history in DIPs, or null when no history shows.
    /// </summary>
    public double? QuoteTop => _layer is { QuoteTop: { } top } layer ? top / layer.Scale : null;

    /// <summary>
    /// Opens the document again with its history shown or hidden.
    /// </summary>
    /// <param name="show">True to show the history.</param>
    public void ShowQuote(bool show)
    {
        QuoteShown = show;
        Open();
    }

    /// <summary>
    /// Opens the document again with remote images. The old tiles stay until the new tiles cover them.
    /// </summary>
    public void ShowImages()
    {
        _showImages = true;
        Open();
    }

    /// <summary>
    /// Occurs when a new selection starts in the mail, so the other messages clear theirs.
    /// </summary>
    public event Action? SelectionStarted;

    /// <summary>
    /// Gets a value indicating whether text of the mail is selected.
    /// </summary>
    public bool HasSelection { get; private set; }

    /// <summary>
    /// Removes the selection.
    /// </summary>
    public void ClearSelection()
    {
        if (HasSelection)
        {
            Select("clear");
        }
    }

    /// <summary>
    /// Selects all the text of the mail.
    /// </summary>
    public void SelectAll()
    {
        SelectionStarted?.Invoke();
        Select("all");
    }

    /// <summary>
    /// Copies the selected text, after the selection calls that still wait.
    /// </summary>
    public void CopySelection() => Select("copy");

    /// <inheritdoc/>
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    // =========================================================================
    // LIFETIME
    // =========================================================================

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        for (DependencyObject? parent = VisualTreeHelper.GetParent(this); parent is not null && _scroller is null; parent = VisualTreeHelper.GetParent(parent))
        {
            _scroller = parent is ScrollViewer { VerticalScrollMode: not ScrollMode.Disabled } scroller ? scroller : null;
        }

        if (_scroller is not null)
        {
            _scroller.ViewChanged  += OnViewChanged;
            _scroller.ViewChanging += OnViewChanging;
        }

        _root = XamlRoot;
        _root.Changed += OnRootChanged;
        DarkMailChanged += Recolor;
        HighContrast.HighContrastChanged += OnHighContrastChanged;
        LayoutUpdated += OnLayoutUpdated;
        CoreClient.EventRaised += OnCoreEvent;
        if (ActualWidth >= 1)
        {
            Open();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        LayoutUpdated -= OnLayoutUpdated;
        CoreClient.EventRaised -= OnCoreEvent;
        DarkMailChanged -= Recolor;
        HighContrast.HighContrastChanged -= OnHighContrastChanged;
        _openVersion++;
        _opening = false;
        LoadingChanged?.Invoke(false);
        if (_scroller is not null)
        {
            _scroller.ViewChanged  -= OnViewChanged;
            _scroller.ViewChanging -= OnViewChanging;
            _scroller = null;
        }

        if (_root is not null)
        {
            _root.Changed -= OnRootChanged;
            _root = null;
        }

        CloseDoc();
        ReleasePresenter();
        _tiles.Children.Clear();
        _oldLayers.Clear();
        _animations.Clear();
        _gifs.Children.Clear();
    }

    // Opens the document at the current width. A newer open or an unload makes this one stale, and a stale document
    // closes at once.
    // A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    private async void Open()
    {
        int version  = ++_openVersion;
        _opening     = true;
        _earlyChange = null;
        _animate     = false;
        _animations.Clear();
        _gifs.Children.Clear();
        CloseDoc();
        ShowLoadingLater(version);

        // The presenter draws the document when Direct3D starts; else the tiles do.
        _gpu = EnsurePresenter();

        float width   = (float)ActualWidth;
        float scale   = (float)(_root?.RasterizationScale ?? 1);
        bool wantDark = WantsDark;
        RenderDoc? reply;

        // Test runs record each open with its image choice, so a test can prove that a preview never loads images.
        TestHooks.Record("render-open.txt", $"{_messageId} {(_showImages ? "images" : "no-images")}", append: true);
        try
        {
            reply = await CoreClient.CallAsync<RenderDoc>(new RenderOpenRequest(_account, _messageId, width, scale, _showImages, wantDark,
                _sendAs is null ? null : new SignatureDoc(_account, _sendAs), QuoteShown, DirectWrite: _gpu));
        }
        catch (CoreException ex)
        {
            if (version == _openVersion)
            {
                _opening = false;
                LoadingChanged?.Invoke(false);
                Failed?.Invoke(ex.Message);
            }

            return;
        }

        if (version == _openVersion)
        {
            LoadingChanged?.Invoke(false);
        }

        if (version != _openVersion)
        {
            if (reply is not null)
            {
                Close(new OpenDoc(reply.Doc));
            }

            return;
        }

        // Animated GIFs play over the tiles. The core must leave them out before the first tile draws. The
        // presenter plays them itself.
        if (reply is not null && UiSettings.AnimationsEnabled && !_gpu)
        {
            _animate = await StartAnimationsAsync(reply.Doc);
            if (version != _openVersion)
            {
                Close(new OpenDoc(reply.Doc));
                return;
            }
        }

        _opening          = false;
        CoreEvent? early  = _earlyChange;
        _earlyChange      = null;
        if (reply is null)
        {
            return;
        }

        _alreadyDark = reply.AlreadyDark;
        HasQuote = reply.HasQuote;
        ShowLayer(new Layer(new OpenDoc(reply.Doc), width, reply.Width, scale, reply.Height, wantDark, reply.Dark, reply.QuoteTop));
        if (early is { Doc: { } earlyDoc, Width: { } earlyWidth, Height: { } earlyHeight } && earlyDoc == reply.Doc)
        {
            OnDocChanged(earlyWidth, earlyHeight, early.QuoteTop);
        }

        ShowPaper(reply.Paper);
        Opened?.Invoke(reply);

        // The width, the display scale or the colors can change during the call.
        if ((float)ActualWidth != width || (float)(_root?.RasterizationScale ?? 1) != scale || WantsDark != wantDark)
        {
            Relayout();
        }
    }

    // Remote images that arrive after the open change the size of the document.
    private void OnCoreEvent(CoreEvent coreEvent)
    {
        if (coreEvent is not { Event: "render_changed", Doc: { } doc, Width: { } width, Height: { } height })
        {
            return;
        }

        if (_layer?.Doc.Id == doc)
        {
            OnDocChanged(width, height, coreEvent.QuoteTop);
        }
        else if (_opening && (_earlyChange?.Doc is not { } kept || doc >= kept))
        {
            // Its open reply is not in yet. The reply applies it once the document shows. Document ids only grow, so
            // a late event of the old document does not replace one of the document that opens.
            _earlyChange = coreEvent;
        }
    }

    /// <summary>
    /// Takes the new size of the open document after its remote images arrived: the tiles go, and the ones in view
    /// draw again. The layout width and the scale stay.
    /// </summary>
    /// <param name="width">The new width of a tile row in device pixels.</param>
    /// <param name="height">The new height in device pixels.</param>
    /// <param name="quoteTop">The new top of the gap before shown history in device pixels, or null.</param>
    public void OnDocChanged(uint width, uint height, uint? quoteTop)
    {
        if (_layer is not { } layer || layer.Doc.Closed)
        {
            return;
        }

        // Content that fits has the viewport width. Wider content has a whole number of DIPs.
        float contentWidth = width == (uint)MathF.Ceiling(layer.Width * layer.Scale) ? layer.Width : MathF.Round(width / layer.Scale);
        RetireLayer(layer);
        ShowLayer(new Layer(layer.Doc, layer.Width, contentWidth, layer.Scale, height, layer.WantsDark, layer.Dark, quoteTop));
    }

    // Tells of the loading ring when the open still waits after the delay. A UI entry point is async void. See Open.
    private async void ShowLoadingLater(int version)
    {
        await Task.Delay(ReaderPane.LoadingDelay);
        if (version == _openVersion && _opening)
        {
            LoadingChanged?.Invoke(true);
        }
    }

    // The tiles of the document stay on screen as an old layer.
    private void CloseDoc()
    {
        if (_layer is not { } layer)
        {
            return;
        }

        RetireLayer(layer);
        _layer = null;
        (_pending, _uploading, _frameWanted) = (false, false, false);
        UpdateRendering();
        Close(layer.Doc);
    }

    // The flag is set inside the gate of the document. Thus a tile that starts later sees it and does not draw.
    // A UI entry point is async void. See Open.
    private static async void Close(OpenDoc doc)
    {
        try
        {
            await doc.Gate.WaitAsync();
            doc.Closed = true;
            _ = doc.Gate.Release();
            await CoreClient.CallAsync(new RenderCloseRequest(doc.Id));
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
        }
    }

    // =========================================================================
    // RESIZE
    // =========================================================================

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_loaded || e.NewSize.Width < 1 || e.NewSize.Width == e.PreviousSize.Width)
        {
            return;
        }

        if (_layer is null)
        {
            if (!_opening)
            {
                Open();
            }

            return;
        }

        // The presenter lays out, resizes its swap chain and presents now, in this frame.
        if (_gpu)
        {
            UpdateFrame();
            return;
        }

        // A drag of the window or the pane sends many sizes: until they stop, the layouts are live. See _live.
        _live = true;
        _settle.Stop();
        _settle.Start();
        FitLayers();
        Relayout();
    }

    // The scale of a layout: the scale of the screen, or during a live resize a lower one, at least 0.75 and at most
    // the screen's. 1.5 gives 0.75, a quarter of the pixels to paint; 1 keeps 0.75; 2 gives 1.
    private float TargetScale(float screen) => _live ? Math.Min(screen, Math.Max(0.75f, screen * 0.5f)) : screen;

    // The event comes on another thread.
    private void OnHighContrastChanged(Windows.UI.ViewManagement.AccessibilitySettings sender, object args) =>
        _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, Recolor);

    // The header shows the new choice at once. The tiles and the paper follow when the core replies.
    private void Recolor()
    {
        if (_layer is null)
        {
            ColorsChanged?.Invoke();
        }
        else
        {
            ShowPaper(_corePaper);
        }
        Relayout();
    }

    // The paper of the core, as #rrggbb, goes under the tiles. Empty paper means the mail has no background of its
    // own. It is transparent, so the window shows through, only where the mail's colors suit the window: the tiles
    // show dark colors, or the theme is light without high contrast. "Show original", dark mail off and high contrast
    // on a dark window keep white paper, so dark text never sits on a dark window.
    private void ShowPaper(string paper)
    {
        _corePaper = paper;
        bool suits = _layer is { Dark: true } || (ActualTheme != ElementTheme.Dark && !HighContrast.HighContrast);
        Paper = paper is ['#', .. var hex] && hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb)
            ? Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)
            : suits ? Colors.Transparent : Colors.White;
        Background = new SolidColorBrush(Paper);
        ColorsChanged?.Invoke();
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_layer is { } layer && (float)sender.RasterizationScale != layer.Scale)
        {
            if (_gpu)
            {
                RequestFrame();
            }
            else
            {
                Relayout();
            }
        }
    }

    // The canvas takes the height of the current layer, and the surface its content width. Every layer shows at its own
    // size: a layer laid out at another width stays 1:1, cut off at the right edge, until a new layer covers it, so the
    // text never changes size during a resize.
    private void FitLayers()
    {
        float width = (float)ActualWidth;
        if (_layer is { } current)
        {
            _surface.Width = current.Fits && width >= 1 ? width : current.ContentWidth;
            Height         = current.HeightPx / current.Scale;
        }
    }

    // Lays out the document again at the current width and scale, and asks for the current colors. A change during the
    // call runs once after it.
    // A UI entry point is async void. See Open.
    private async void Relayout()
    {
        if (_resizing)
        {
            _resizeAgain = true;
            return;
        }

        _resizing = true;
        try
        {
            do
            {
                _resizeAgain = false;
                long start   = Stopwatch.GetTimestamp();
                await RelayoutOnceAsync();

                // During a drag each layout shows before the next one starts: its visible tiles draw first. Without
                // this, new widths could keep the gate and no layout would ever show until the drag ends.
                if (_live)
                {
                    DrawTiles();
                    await _draw;
                }

                if (s_timing)
                {
                    AppLog.Note($"resize frame: {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms, live {_live}");
                }
            }
            while (_resizeAgain);
        }
        finally
        {
            _resizing = false;
        }

        UpdateTiles();
    }

    private async Task RelayoutOnceAsync()
    {
        if (_layer is not { } layer || _root is null)
        {
            return;
        }

        // The gate keeps tiles out during the call. A tile that waits for the gate sees the new layer and does not draw.
        await layer.Doc.Gate.WaitAsync();
        try
        {
            // With the presenter, only the colors change here. Width and scale go through Frame.
            float width   = _gpu ? layer.Width : (float)ActualWidth;
            float scale   = _gpu ? layer.Scale : TargetScale((float)_root.RasterizationScale);
            bool wantDark = WantsDark;
            bool resize   = width != layer.Width || scale != layer.Scale;
            if (layer != _layer || layer.Doc.Closed || width < 1 || (!resize && wantDark == layer.WantsDark))
            {
                return;
            }

            RenderColors? colors = null;
            RenderHeight? reply  = new(layer.HeightPx, layer.ContentWidth);
            try
            {
                if (wantDark != layer.WantsDark)
                {
                    colors = await CoreClient.CallAsync<RenderColors>(new RenderSetDarkRequest(layer.Doc.Id, wantDark));
                }

                if (resize)
                {
                    long start = Stopwatch.GetTimestamp();
                    reply      = await CoreClient.CallAsync<RenderHeight>(new RenderResizeRequest(layer.Doc.Id, width, scale));
                    if (s_timing)
                    {
                        AppLog.Note($"resize layout: {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms at {width:F0} x {scale:F2}");
                    }
                }
            }
            catch (CoreException ex)
            {
                // A document that closed during the call is not an error.
                if (layer == _layer && !layer.Doc.Closed)
                {
                    AppLog.Error(ex, handled: true);
                }

                return;
            }

            // With the presenter, a frame can lay out again during the call: the new colors go on the layout that shows,
            // the paper first, so the next frame draws on it.
            if (_gpu && colors is not null && _layer is { } shown && shown.Doc == layer.Doc)
            {
                var recolored = new Layer(shown.Doc, shown.Width, shown.ContentWidth, shown.Scale, shown.HeightPx, wantDark, colors.Dark, shown.QuoteTop);
                _layer = recolored;
                ShowPaper(colors.Paper);
                ShowLayer(recolored);
            }
            else if (reply is not null && layer == _layer)
            {
                bool dark = colors?.Dark ?? layer.Dark;
                if (resize)
                {
                    // The core drops the selection with the old layout. ShowLayer clears it here.
                    RetireLayer(layer);
                }
                else
                {
                    // Only the colors change. The old tiles go at once, so no old colors show through; the new paper
                    // shows until the new tiles draw.
                    DropAllLayers();
                }

                ShowLayer(new Layer(layer.Doc, width, reply.Width, scale, reply.Height, wantDark, dark, resize ? reply.QuoteTop : layer.QuoteTop));
                if (colors is not null)
                {
                    ShowPaper(colors.Paper);
                }
            }
        }
        finally
        {
            _ = layer.Doc.Gate.Release();
        }
    }

    // =========================================================================
    // TILES
    // =========================================================================

    // ponytail: vello tile path kept for tests/fallback; delete once D2D path has parity
    private void ShowLayer(Layer layer)
    {
        // A new layout, such as a new open or a new width, moves the text. The selection goes with the old layout.
        if (_layer is not { } old || old.Doc != layer.Doc || old.Width != layer.Width || old.Scale != layer.Scale || old.HeightPx != layer.HeightPx)
        {
            ShowSelection([]);
        }

        // The presenter needs the new size or colors as a scene, on the next frame.
        if (_gpu)
        {
            _layer      = layer;
            _sceneDirty = true;
            LayoutChanged?.Invoke();
            FitLayers();
            ReportLayers();
            ReportLayout(layer);
            RequestFrame();
            return;
        }

        _layer = layer;
        _tiles.Children.Add(layer.Canvas);
        LayoutChanged?.Invoke();
        FitLayers();
        ReportLayers();
        UpdateTiles();
        if (_animate)
        {
            PlayAnimations(layer);
        }
    }

    // =========================================================================
    // ANIMATED IMAGES
    // =========================================================================

    // Tells the core to leave the animated GIFs out of the tiles. False when it did not.
    private static async Task<bool> StartAnimationsAsync(ulong doc)
    {
        try
        {
            return await CoreClient.CallAsync<RenderAnimated>(new RenderAnimatedRequest(doc)) is not null;
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
            return false;
        }
    }

    // Puts each animated GIF of the layer over its tiles, as an image that plays at the box and under the clips that
    // the core gives. The images are in the canvas of the layer, so they scroll, scale and go with it, and take no
    // pointer input: links, selection and the image menu work through them. A UI entry point is async void. See Open.
    private async void PlayAnimations(Layer layer)
    {
        RenderAnimated? list;
        try
        {
            list = await CoreClient.CallAsync<RenderAnimated>(new RenderAnimatedRequest(layer.Doc.Id));
        }
        catch (Exception ex) when (ex is CoreException or System.Text.Json.JsonException)
        {
            if (layer == _layer && !layer.Doc.Closed)
            {
                AppLog.Error(ex, handled: true);
                layer.AnimationsReady = true;
                DropAnimationsBefore(layer);
            }

            return;
        }

        int index = 0;
        foreach (AnimatedImage image in (list?.Images ?? []).Take(MaxAnimated))
        {
            if (image.Rect is not [float x, float y, float width, float height] || image.Visible is not [float shownX, float shownY, float shownWidth, float shownHeight])
            {
                continue;
            }

            BitmapImage? bitmap = await AnimationAsync(layer.Doc.Id, image.Key);
            if (layer != _layer || layer.Doc.Closed)
            {
                return;
            }

            if (bitmap is null)
            {
                continue;
            }

            double scale = layer.Scale;
            var view     = new Image
            {
                Source           = bitmap,
                Stretch          = Stretch.Fill,
                Width            = width / scale,
                Height           = height / scale,
                IsHitTestVisible = false,
                Visibility       = Visibility.Collapsed,
                Clip             = new RectangleGeometry { Rect = new Rect((shownX - x) / scale, (shownY - y) / scale, shownWidth / scale, shownHeight / scale) },
            };
            Canvas.SetLeft(view, x / scale);
            Canvas.SetTop(view, y / scale);
            AutomationProperties.SetAutomationId(view, $"AnimatedImage_{_messageId.ToString(CultureInfo.InvariantCulture)}_{index++.ToString(CultureInfo.InvariantCulture)}");
            _gifs.Children.Add(view);
            layer.Animations.Add(view);
        }

        // The bitmaps are decoded before they come back, so the new GIFs show in the same frame as the old ones go: once
        // the tiles of the layer cover the view, so a GIF never moves ahead of its text. See DropCoveredLayers.
        layer.AnimationsReady = true;
        if (layer == _layer && !layer.Doc.Closed && Covers(layer))
        {
            ShowAnimations(layer);
        }
    }

    // Shows the GIFs of the layer and takes the GIFs of the other layers off the surface.
    private void ShowAnimations(Layer layer)
    {
        foreach (Image view in layer.Animations)
        {
            view.Visibility = Visibility.Visible;
        }

        DropAnimationsBefore(layer);
    }

    // Takes the GIFs of every layer but `layer` off the surface: the old layers, and a newer layer that stopped early.
    private void DropAnimationsBefore(Layer layer)
    {
        foreach (UIElement old in _gifs.Children.Where(child => child is not Image image || !layer.Animations.Contains(image)).ToList())
        {
            _ = _gifs.Children.Remove(old);
        }
    }

    // The playing bitmap of the GIF `key`, made once per document, or null when it does not load. Layers that ask at
    // the same time share one load. A load that failed is forgotten, so the next layer tries again. The key names the
    // document, so a load that ends after Open or Unload never shows in another document.
    private async Task<BitmapImage?> AnimationAsync(ulong doc, string key)
    {
        string id = doc.ToString(CultureInfo.InvariantCulture) + "/" + key;
        if (!_animations.TryGetValue(id, out Task<BitmapImage?>? load))
        {
            load             = LoadAnimationAsync(doc, key);
            _animations[id] = load;
        }

        BitmapImage? bitmap = await load;
        if (bitmap is null && _animations.TryGetValue(id, out Task<BitmapImage?>? same) && same == load)
        {
            _ = _animations.Remove(id);
        }

        return bitmap;
    }

    // Loads the bytes of the GIF `key` from the core and makes its playing bitmap, or null.
    private static async Task<BitmapImage?> LoadAnimationAsync(ulong doc, string key)
    {
        try
        {
            RenderAnimationBytes? reply = await CoreClient.CallAsync<RenderAnimationBytes>(new RenderAnimationBytesRequest(doc, key));
            if (reply is null || reply.Data.Length > MaxAnimationBytes)
            {
                return null;
            }

            byte[] bytes = reply.Data;
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            _ = await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch (Exception ex) when (ex is CoreException or FormatException or System.Runtime.InteropServices.COMException or System.Text.Json.JsonException)
        {
            AppLog.Error(ex, handled: true);
            return null;
        }
    }

    // With the presenter, the end of a scroll draws at its final offset and stops the frame loop.
    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_gpu && !e.IsIntermediate)
        {
            (_scrolling, _scrollTarget) = (false, null);
        }

        UpdateTiles();
    }

    // The presenter draws at the offset that the scroller is about to show, on the next frame, and runs a frame loop
    // until the scroll ends. The tiles need nothing here.
    private void OnViewChanging(object? sender, ScrollViewerViewChangingEventArgs e)
    {
        if (!_gpu)
        {
            return;
        }

        (_scrolling, _scrollTarget) = (true, e.NextView.VerticalOffset);
        RequestDraw();
    }

    private void OnLayoutUpdated(object? sender, object e) => UpdateTiles();

    // Releases the far tiles and starts the worker for the missing near ones. Tiles also draw between the calls of a
    // resize, so the text re-wraps while the user drags. With the presenter, it draws the frame instead.
    private void UpdateTiles()
    {
        if (_gpu)
        {
            RequestDraw();
            return;
        }

        if (_layer is not { } layer || _scroller is null || !_loaded)
        {
            return;
        }

        ClipToView();
        (int keepFirst, int keepLast) = TilesInView(layer, viewports: 3);
        // A Dictionary allows Remove while it enumerates, so the scroll path allocates no key list.
        foreach ((int index, Image tile) in layer.Tiles)
        {
            if (index < keepFirst || index > keepLast)
            {
                _ = layer.Canvas.Children.Remove(tile);
                _ = layer.Tiles.Remove(index);
            }
        }

        DropCoveredLayers();
        DrawTiles();
    }

    // Clips the canvas to the part that its scroller shows. The scroller clips too; this also holds the tiles, the old
    // layers and the GIFs inside the view while a relayout or a resize of the window runs, so no tile draws past the
    // reader or the window.
    private void ClipToView()
    {
        if (_scroller is null)
        {
            return;
        }

        double top = -TransformToVisual(_scroller).TransformPoint(default).Y;
        var view   = new Rect(0, Math.Max(0, top), Math.Max(0, ActualWidth), Math.Max(0, Math.Min(_scroller.ViewportHeight, _scroller.ViewportHeight + top)));
        if (Clip?.Rect != view)
        {
            Clip = new RectangleGeometry { Rect = view };
        }
    }

    // The first and last tile within the given number of viewports above and below the visible part.
    private (int First, int Last) TilesInView(Layer layer, double viewports)
    {
        if (_scroller is null || ActualWidth <= 0)
        {
            return (0, -1);
        }

        double top      = -TransformToVisual(_scroller).TransformPoint(default).Y;
        double viewport = _scroller.ViewportHeight;
        double toDevice = layer.Scale;
        int count       = (int)((layer.HeightPx + TileHeight - 1) / TileHeight);
        int first       = (int)Math.Floor((top - (viewports * viewport)) * toDevice / TileHeight);
        int last        = (int)Math.Floor((top + viewport + (viewports * viewport)) * toDevice / TileHeight);
        return (Math.Max(0, first), Math.Min(count - 1, last));
    }

    // Hides the tiles of old layers under a new tile. Mail with no background of its own (empty paper from the core)
    // has transparent tiles, whatever paper the canvas puts under them, so the old text would show through.
    private void HideOldTilesUnder(Image tile)
    {
        if (_corePaper.Length != 0)
        {
            return;
        }

        double top    = Canvas.GetTop(tile);
        double bottom = top + tile.Height;
        foreach (Layer old in _oldLayers)
        {
            foreach (Image image in old.Tiles.Values)
            {
                double imageTop = Canvas.GetTop(image);
                if (imageTop < bottom && imageTop + image.Height > top)
                {
                    image.Visibility = Visibility.Collapsed;
                }
            }
        }
    }

    // Removes the old layers once the current layer covers the visible part. In test runs, the item status then tells
    // the layout width and the colors of the current layer.
    private void DropCoveredLayers()
    {
        if (_layer is not { } layer)
        {
            return;
        }

        if (!Covers(layer))
        {
            return;
        }

        ReportLayout(layer);
        foreach (Layer old in _oldLayers)
        {
            _ = _tiles.Children.Remove(old.Canvas);
        }

        _oldLayers.Clear();
        if (layer.AnimationsReady)
        {
            ShowAnimations(layer);
        }

        ReportLayers();
    }

    // True when the tiles of the layer cover the visible part.
    private bool Covers(Layer layer)
    {
        (int first, int last) = TilesInView(layer, viewports: 0);
        for (int index = first; index <= last; index++)
        {
            if (!layer.Tiles.ContainsKey(index))
            {
                return false;
            }
        }

        return true;
    }

    // Keeps a replaced layer on screen only when it is needed: as the only old layer, or in place of the old layer when
    // it covers the view. Otherwise it goes at once.
    private void RetireLayer(Layer layer)
    {
        // A layer of the presenter has no tiles: the presenter keeps its last scene until the next one.
        if (_gpu)
        {
            return;
        }

        // The GIFs of the layer stay above the tiles until the new layer plays its own. See PlayAnimations.
        if (Covers(layer))
        {
            foreach (Layer old in _oldLayers)
            {
                _ = _tiles.Children.Remove(old.Canvas);
            }

            _oldLayers.Clear();
        }

        if (_oldLayers.Count == 0)
        {
            _oldLayers.Add(layer);
        }
        else
        {
            _ = _tiles.Children.Remove(layer.Canvas);

            // The tiles that the removed layer hid show again. See HideOldTilesUnder.
            foreach (Image image in _oldLayers.SelectMany(old => old.Tiles.Values))
            {
                image.Visibility = Visibility.Visible;
            }
        }

        ReportLayers();
    }

    // Removes every layer from the surface.
    private void DropAllLayers()
    {
        _tiles.Children.Clear();
        _oldLayers.Clear();
        ReportLayers();
    }

    // In test runs, the canvas tells the layout width and the colors of the layer that shows.
    private void ReportLayout(Layer layer)
    {
        string status = $"layout:{layer.Width.ToString("F0", CultureInfo.InvariantCulture)};colors:{(layer.Dark ? "dark" : "original")}";
        if (TestHooks.DataDir is not null && AutomationProperties.GetItemStatus(this) != status)
        {
            AutomationProperties.SetItemStatus(this, status);
        }
    }

    // In test runs, the scroller tells the count of layers on the surface.
    private void ReportLayers()
    {
        if (TestHooks.DataDir is not null)
        {
            // The presenter always shows one layout.
            int layers = _gpu ? (_layer is null ? 0 : 1) : _tiles.Children.Count;
            AutomationProperties.SetItemStatus(_mailScroll, "layers:" + layers.ToString(CultureInfo.InvariantCulture));
        }
    }

    // The worker: draws one tile at a time until no tile near the view is missing. Only one worker runs.
    // A UI entry point is async void. See Open.
    private void DrawTiles()
    {
        if (_draw.IsCompleted)
        {
            _draw = DrawTilesAsync();
        }
    }

    private async Task DrawTilesAsync()
    {
        try
        {
            while (NextTile() is (Layer layer, int index))
            {
                await DrawTileAsync(layer, index);
            }
        }
        catch (Exception ex)
        {
            // The task is awaited only during a drag: the error must not go unseen.
            AppLog.Error(ex, handled: false);
            throw;
        }
    }

    // The next missing tile: first in the visible part, then within one viewport of it.
    private (Layer Layer, int Index)? NextTile()
    {
        if (_layer is not { } layer || _scroller is null || !_loaded)
        {
            return null;
        }

        foreach (double viewports in (ReadOnlySpan<double>)[0, 1])
        {
            // During a drag only the visible part draws, so the next width comes sooner.
            if (viewports > 0 && _live)
            {
                break;
            }

            (int first, int last) = TilesInView(layer, viewports);
            for (int index = first; index <= last; index++)
            {
                if (!layer.Tiles.ContainsKey(index) && layer.Attempts.GetValueOrDefault(index) < MaxTileAttempts)
                {
                    return (layer, index);
                }
            }
        }

        return null;
    }

    // The buffer is rented only inside the gate, so a waiting tile holds no memory.
    private async Task DrawTileAsync(Layer layer, int index)
    {
        uint y      = (uint)index * TileHeight;
        uint height = Math.Min(TileHeight, layer.HeightPx - y);
        int length  = layer.WidthPx * (int)height * 4;
        OpenDoc doc = layer.Doc;
        byte[]? pixels = null;
        int code       = -1;
        layer.Attempts[index] = layer.Attempts.GetValueOrDefault(index) + 1;

        await doc.Gate.WaitAsync();
        try
        {
            if (!doc.Closed && layer == _layer)
            {
                byte[] buffer = pixels = ArrayPool<byte>.Shared.Rent(length);
                long start    = Stopwatch.GetTimestamp();
                code          = await Task.Run(() => CoreClient.RenderTile(doc.Id, y, height, buffer.AsSpan(0, length)));
                if (s_timing)
                {
                    AppLog.Note($"tile paint: {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms, {layer.WidthPx} x {height}");
                }
            }
        }
        finally
        {
            _ = doc.Gate.Release();
        }

        try
        {
            if (layer != _layer || pixels is null)
            {
                return;
            }

            if (code != 0)
            {
                AppLog.Note($"Tile {index} of message {_messageId} failed with code {code}.");
                return;
            }

            var bitmap = new WriteableBitmap(layer.WidthPx, (int)height);
            pixels.CopyTo(0, bitmap.PixelBuffer, 0, length);
            bitmap.Invalidate();

            var image = new Image
            {
                Source  = bitmap,
                Width   = layer.WidthPx / layer.Scale,
                Height  = height / layer.Scale,
                Stretch = Stretch.Fill,
            };
            Canvas.SetTop(image, y / layer.Scale);

            // In test runs, a tile can be found, so a test can tell that the tiles drew.
            if (TestHooks.DataDir is not null)
            {
                AutomationProperties.SetAutomationId(image, $"MailTile_{_messageId.ToString(CultureInfo.InvariantCulture)}_{index.ToString(CultureInfo.InvariantCulture)}");
            }

            layer.Canvas.Children.Add(image);
            layer.Tiles[index] = image;
            _ = layer.Attempts.Remove(index);
            HideOldTilesUnder(image);
            DropCoveredLayers();
        }
        finally
        {
            if (pixels is not null)
            {
                ArrayPool<byte>.Shared.Return(pixels);
            }
        }
    }

    // =========================================================================
    // DIRECT2D
    // =========================================================================

    // Makes the panel and its presenter, once per load of the canvas. False when Direct3D does not start, now or before
    // in this process: the canvas then draws tiles, as every canvas after it.
    private bool EnsurePresenter()
    {
        if (_presenter != 0)
        {
            return true;
        }

        if (s_d2dFailed)
        {
            return false;
        }

        var panel = new SwapChainPanel { IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        nuint presenter = TestHooks.FailD3d ? 0 : CoreClient.D2dCreate(((WinRT.IWinRTObject)panel).NativeObject.ThisPtr);
        if (presenter == 0)
        {
            s_d2dFailed = true;
            AppLog.Note("The Direct2D presenter did not start. The mail draws in tiles.");
            return false;
        }

        _view.Children.Add(panel);
        ElementCompositionPreview.SetIsTranslationEnabled(panel, true);
        panel.CompositionScaleChanged += (_, _) => RequestDraw();
        (_panel, _presenter) = (panel, presenter);
        (_panelWidth, _panelHeight, _panelClip, _buffers) = (0, 0, default, false);
        (_sceneDirty, _resend, _sceneDoc, _lastDraw, _pin, _pinTop) = (true, true, null, null, null, double.NaN);
        AutomationProperties.SetAutomationId(_view, "MailPanel_" + _messageId.ToString(CultureInfo.InvariantCulture));
        return true;
    }

    // Removes the panel and frees the presenter and its swap chain.
    private void ReleasePresenter()
    {
        _gifTimer.Stop();
        (_scrolling, _pending, _uploading, _frameWanted, _drawDirty, _gpu) = (false, false, false, false, false, false);
        UpdateRendering();
        if (_presenter == 0)
        {
            return;
        }

        if (_panel is not null)
        {
            ElementCompositionPreview.GetElementVisual(_panel).StopAnimation("Translation");
            _ = _view.Children.Remove(_panel);
        }

        CoreClient.D2dDestroy(_presenter);
        (_panel, _presenter, _pin, _buffers) = (null, 0, null, false);
    }

    // Brings the presenter up to date for this frame and draws, synchronously on the UI thread: a new width or scale
    // lays out again now, a new layout or new colors give a new scene, waiting images upload in what is left of the
    // frame, and then the frame draws. A layout past its budget leaves the last scene on screen, drawn at its own size
    // and clipped, and the frame loop asks again on the next frames. SizeChanged calls it directly, so a resize
    // presents in its own frame; everything else asks for it on the next CompositionTarget.Rendering.
    private void UpdateFrame()
    {
        _frameWanted = false;
        if (!_gpu || _layer is not { } layer || layer.Doc.Closed || _presenter == 0 || _root is null || !_loaded || ActualWidth < 1)
        {
            (_pending, _uploading) = (false, false);
            UpdateRendering();
            return;
        }

        float width   = (float)ActualWidth;
        float scale   = (float)_root.RasterizationScale;
        bool newDoc   = _sceneDoc != layer.Doc.Id;
        uint flags    = (_sceneDirty || newDoc ? 1u : 0u) | (_resend || newDoc ? 2u : 0u);
        double budget = Math.Max(MinLayoutMs, FrameBudgetMs - _drawMs);
        long start    = Stopwatch.GetTimestamp();
        int code      = CoreClient.D2dUpdate(_presenter, layer.Doc.Id, width, scale, flags, (uint)budget, out D2dLayout result);
        if (s_timing)
        {
            AppLog.Note($"frame update: {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms at {width:F0} x {scale:F2}, code {code}");
        }

        _pending = code == 2;
        if (code == 0)
        {
            (_sceneDoc, _sceneDirty, _resend, _uploading) = (layer.Doc.Id, false, false, true);
            _scenes++;
            ApplyLayout(layer, result);

            // A scene for a width or scale that is gone already: the next frame lays out again.
            _pending = result.Width != width || result.Scale != scale;
        }
        else if (code < -1 && !PresenterFailed(code))
        {
            return;
        }

        // The images of the scene go up in what the layout left of the frame. Each one that lands draws.
        double left = FrameBudgetMs - _drawMs - Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (_uploading && _sceneDoc == layer.Doc.Id && left > 0)
        {
            int waiting = CoreClient.D2dUpload(_presenter, layer.Doc.Id, (uint)(Math.Min(MaxUploadMs, left) * 1000));
            if (waiting < -1 && !PresenterFailed(waiting))
            {
                return;
            }

            _uploading = waiting > 0;
            _scenes++;
        }

        UpdateRendering();
        Draw();
    }

    // Handles a failure code of the presenter: -4 (a new device) sends the scene again with its images, -5 (no device)
    // and any other failure draw the mail in tiles. False when the canvas left the presenter.
    private bool PresenterFailed(int code)
    {
        if (code == -4)
        {
            (_resend, _sceneDirty, _frameWanted, _lastDraw) = (true, true, true, null);
            UpdateRendering();
            return true;
        }

        FallBackToTiles(code);
        return false;
    }

    // Leaves the presenter for the rest of the run, as when it does not start, and opens the document again for the
    // tiles: it measured its text with DirectWrite, and the tiles draw only the text that parley measured.
    private void FallBackToTiles(int code)
    {
        if (!_gpu)
        {
            return;
        }

        if (!s_d2dFailed)
        {
            s_d2dFailed = true;
            AppLog.Note($"The Direct2D presenter failed with code {code}. The mail draws in tiles.");
        }

        ReleasePresenter();
        Open();
    }

    // Takes the size of a new scene as the current layer. The selection goes with the old layout.
    private void ApplyLayout(Layer layer, D2dLayout result)
    {
        if (result.Width == layer.Width && result.Scale == layer.Scale && result.ContentWidth == layer.ContentWidth
            && result.Height == layer.HeightPx && result.QuoteTop == layer.QuoteTop)
        {
            return;
        }

        if (result.Width != layer.Width || result.Scale != layer.Scale || result.Height != layer.HeightPx)
        {
            ShowSelection([]);
        }

        var next = new Layer(layer.Doc, result.Width, result.ContentWidth, result.Scale, result.Height, layer.WantsDark, layer.Dark, result.QuoteTop);
        _layer   = next;
        LayoutChanged?.Invoke();
        FitLayers();
        ReportLayout(next);
    }

    // Draws the part of the document that shows: at the offset that the scroller goes to during a scroll, else at its
    // offset now. The panel is pinned to the viewport, so only the rows that the presenter draws move. A frame that
    // would be the same as the last does not draw, unless forced (the next frame of a GIF). While the canvas is out of
    // view, the buffers are freed. A frame that the swap chain cannot take yet draws on the next refresh instead.
    private void Draw()
    {
        bool force             = _forceDraw;
        (_drawDirty, _forceDraw) = (false, false);
        if (!_gpu || _layer is not { } layer || _presenter == 0 || _panel is null || !_loaded || layer.Doc.Closed || _sceneDoc != layer.Doc.Id)
        {
            return;
        }

        // The clip of the tiles is updated by XAML and would lag the pinned panel. The panel has its own clip.
        if (Clip is not null)
        {
            Clip = null;
        }

        // The swap chain follows the scale that the panel shows at, so its pixels stay 1:1 also while a layout for a
        // new scale is not done, or under a scaled parent.
        double scale  = _panel.CompositionScaleX > 0 ? _panel.CompositionScaleX : layer.Scale;
        double height = layer.HeightPx / layer.Scale;
        double viewTop;
        double viewport;
        if (_scroller is not null)
        {
            // The top of the canvas in the content, measured against the content itself: the place in the viewport
            // lags the offset by a frame during a scroll (the offset changes before the layout moves the content), and
            // a wrong top shifts the pinned panel, which leaves a white strip at the top or the bottom of the view.
            double contentTop = _scroller.Content is UIElement root
                ? TransformToVisual(root).TransformPoint(default).Y
                : _scroller.VerticalOffset + TransformToVisual(_scroller).TransformPoint(default).Y;
            double offset     = _scrolling && _scrollTarget is { } target ? target : _scroller.VerticalOffset;
            viewTop           = offset - contentTop;
            viewport          = _scroller.ViewportHeight;
            Pin(contentTop);
        }
        else
        {
            (viewTop, viewport) = (0, height);
        }

        if (viewport <= 0 || ActualWidth <= 0 || viewTop >= height || viewTop + viewport <= 0)
        {
            FreeBuffers();
            return;
        }

        // The panel covers the content width and the visible height, ahead in steps. Its clip keeps it to the viewport.
        double maxDip  = MaxBufferPx / scale;
        double content = double.IsNaN(_surface.Width) ? ActualWidth : _surface.Width;
        double width   = Math.Min(maxDip, Grow(_panelWidth, content));
        double tall    = Math.Min(maxDip, Grow(_panelHeight, Math.Min(viewport, height)));
        if (width != _panelWidth || tall != _panelHeight)
        {
            (_panelWidth, _panelHeight) = (width, tall);
            _panel.Width                = width;
            _panel.Height               = tall;
        }

        var clip = new Rect(0, 0, width, Math.Min(tall, viewport));
        if (clip != _panelClip)
        {
            _panelClip   = clip;
            _panel.Clip  = new RectangleGeometry { Rect = clip };
        }

        float top    = (float)Math.Max(0, viewTop);
        uint widthPx = (uint)Math.Ceiling(width * scale);
        uint tallPx  = (uint)Math.Ceiling(tall * scale);
        Color paper  = Paper;
        uint argb    = ((uint)paper.A << 24) | ((uint)paper.R << 16) | ((uint)paper.G << 8) | paper.B;
        bool animate = UiSettings.AnimationsEnabled;
        var frame    = (top, widthPx, tallPx, (float)scale, argb, animate, _scenes);
        if (!force && _lastDraw == frame)
        {
            return;
        }

        long start = Stopwatch.GetTimestamp();
        int code   = CoreClient.D2dDraw(_presenter, top, widthPx, tallPx, (float)scale, argb, animate, out float next);
        _drawMs    = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (s_timing)
        {
            AppLog.Note($"frame draw: {_drawMs:F1} ms, {widthPx} x {tallPx}, code {code}");
        }

        _buffers = true;
        if (code == 1)
        {
            // The last frame is still queued: this one draws on the next refresh.
            (_drawDirty, _forceDraw) = (true, force);
            UpdateRendering();
            return;
        }

        if (code != 0)
        {
            _ = PresenterFailed(code);
            return;
        }

        _lastDraw = frame;
        _gifTimer.Stop();
        if (next > 0)
        {
            _gifTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(16, next));
            _gifTimer.Start();
        }

        // In test runs, the panel tells whether a GIF plays in it.
        if (TestHooks.DataDir is not null)
        {
            AutomationProperties.SetItemStatus(_view, next > 0 ? "animating" : "still");
        }
    }

    // Asks for the presenter to be brought up to date on the next frame. See UpdateFrame.
    private void RequestFrame()
    {
        _frameWanted = true;
        UpdateRendering();
    }

    // Asks for a draw on the next frame. Many asks in one frame give one present.
    private void RequestDraw()
    {
        if (!_gpu)
        {
            return;
        }

        _drawDirty = true;
        UpdateRendering();
    }

    // The size of the panel along one side: the size that it has, or a new one in steps when the needed size comes
    // within the margin of it or falls far below it.
    private static double Grow(double have, double need) =>
        need + PanelMargin > have || need < have - (4 * PanelStep) ? Math.Ceiling((need + PanelMargin) / PanelStep) * PanelStep : have;

    // Pins the panel to the top of the viewport of the scroller, on the compositor: its translation follows the scroll
    // offset of the scroller frame by frame, and stops at the top of the canvas. `contentTop` is the top of the canvas
    // in the content of the scroller.
    private void Pin(double contentTop)
    {
        if (_panel is null || _scroller is null)
        {
            return;
        }

        if (_pin is null)
        {
            Windows.UI.Composition.Visual visual         = ElementCompositionPreview.GetElementVisual(_panel);
            Windows.UI.Composition.Compositor compositor = visual.Compositor;
            _pin                  = compositor.CreatePropertySet();
            _pin.InsertScalar("ContentTop", (float)contentTop);
            Windows.UI.Composition.ExpressionAnimation follow = compositor.CreateExpressionAnimation("Vector3(0, Max(0, -scroll.Translation.Y - pin.ContentTop), 0)");
            follow.SetReferenceParameter("scroll", ElementCompositionPreview.GetScrollViewerManipulationPropertySet(_scroller));
            follow.SetReferenceParameter("pin", _pin);
            visual.StartAnimation("Translation", follow);
            _pinTop = contentTop;
        }
        else if (Math.Abs(contentTop - _pinTop) > 0.01)
        {
            _pin.InsertScalar("ContentTop", (float)contentTop);
            _pinTop = contentTop;
        }
    }

    // Frees the swap chain buffers while the canvas is out of view. The next draw makes them again.
    private void FreeBuffers()
    {
        if (!_buffers || _presenter == 0)
        {
            return;
        }

        _ = CoreClient.D2dDraw(_presenter, 0, 0, 0, 1, 0, false, out _);
        (_buffers, _panelWidth, _panelHeight, _lastDraw) = (false, 0, 0, null);
        _gifTimer.Stop();
    }

    // Runs the frame loop on CompositionTarget.Rendering while there is something to do: a frame or a draw asked for, a
    // layout not done, images to upload, or a scroll in flight.
    private void UpdateRendering()
    {
        bool want = _gpu && _loaded && (_scrolling || _pending || _uploading || _frameWanted || _drawDirty);
        if (want == _rendering)
        {
            return;
        }

        _rendering = want;
        if (want)
        {
            Windows.UI.Xaml.Media.CompositionTarget.Rendering += OnRendering;
        }
        else
        {
            Windows.UI.Xaml.Media.CompositionTarget.Rendering -= OnRendering;
        }
    }

    // One frame of the loop, with at most one present: the presenter brought up to date when it needs it, else a draw
    // at the scroll offset now.
    private void OnRendering(object? sender, object e)
    {
        if (_frameWanted || _pending || _sceneDirty || _uploading)
        {
            UpdateFrame();
        }
        else if (_drawDirty || _scrolling)
        {
            Draw();
        }

        UpdateRendering();
    }

    // =========================================================================
    // LINKS
    // =========================================================================

    // A left press starts a selection at the point and takes the pointer, so a drag can leave the canvas.
    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(_surface);
        if (_layer is null || !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        // Touch scrolls and does not select. The press is still kept, so a tap on a link opens it on release.
        _press     = point.Position;
        _dragging  = false;
        _wordPress = false;
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
        {
            return;
        }

        // Handled: a scroller around the mail would else give the focus to the header of the message.
        e.Handled = true;
        _         = CapturePointer(e.Pointer);
        _         = _mailScroll.Focus(FocusState.Pointer);
        SelectionStarted?.Invoke();
        Select("start", point.Position);
    }

    // A release within 4 DIPs of the press is a click: it clears the selection and opens the link under it.
    // A UI entry point is async void. See Open.
    private async void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_press is not { } press)
        {
            return;
        }

        Point at  = e.GetCurrentPoint(_surface).Position;
        bool drag = _dragging;
        (_press, _dragging) = (null, false);
        ReleasePointerCapture(e.Pointer);
        // The release of a double-click keeps the word that it selected.
        if (drag || _wordPress || _layer is not { } layer || Math.Abs(at.X - press.X) > 4 || Math.Abs(at.Y - press.Y) > 4)
        {
            return;
        }

        ClearSelection();
        if (LinkOf(await HitAsync(layer, at)) is { } uri)
        {
            await OpenLinkAsync(uri);
        }
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_layer is not null)
        {
            _wordPress = true;
            Select("word", e.GetPosition(_surface));
        }
    }

    // The page keys on the focused mail page the reader around it. The scroller of the mail would else take them and
    // do nothing.
    private void OnPageKey(object sender, KeyRoutedEventArgs e) => e.Handled |= HorizontalScroll.PageOuter(this, e.Key);

    // Right-click, Shift+F10 or the menu key. A right-click never clears the selection, so Copy works
    // from anywhere. From the keyboard the menu shows at the selection. A right-click on an image adds Copy image and
    // Save image.
    // A UI entry point is async void. See Open.
    private async void OnContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        if (_layer is not { } layer)
        {
            return;
        }

        bool pointer = e.TryGetPosition(_surface, out Point at);
        if (!pointer)
        {
            at = _overlay.Children.OfType<Rectangle>().Select(rect => new Point(Canvas.GetLeft(rect), Canvas.GetTop(rect) + rect.Height)).FirstOrDefault();
        }

        Uri? link    = pointer ? LinkOf(await HitAsync(layer, at)) : null;
        byte[]? image = pointer ? await ImageAsync(layer, at) : null;
        TextMenu.Show(_surface, at, link, HasSelection, CopySelection, SelectAll, image);
    }

    // The PNG of the image at a point of the mail, or null.
    private static async Task<byte[]?> ImageAsync(Layer layer, Point at)
    {
        try
        {
            RenderImage? image = await CoreClient.CallAsync<RenderImage>(new RenderImageRequest(layer.Doc.Id, (float)(at.X * layer.Scale), (float)(at.Y * layer.Scale)));
            return image?.Png;
        }
        catch (CoreException)
        {
            // The document closed during the call, such as on a resize.
            return null;
        }
    }

    // Puts a selection call in the line and runs the line when it is not running.
    private void Select(string mode, Point at = default)
    {
        if (mode == "extend" && _selects.Count > 0 && _selects[^1].Mode == "extend")
        {
            _selects[^1] = (mode, at);
        }
        else
        {
            _selects.Add((mode, at));
        }

        if (!_selecting)
        {
            RunSelects();
        }
    }

    // Sends the selection calls one at a time. "copy" copies the selected text at that place in the line.
    // A UI entry point is async void. See Open.
    private async void RunSelects()
    {
        _selecting = true;
        while (_selects.Count > 0 && _layer is { } layer)
        {
            (string mode, Point at) = _selects[0];
            _selects.RemoveAt(0);
            try
            {
                if (mode == "copy")
                {
                    TextMenu.Copy((await CoreClient.CallAsync<RenderText>(new RenderSelectionTextRequest(layer.Doc.Id)))?.Text ?? "");
                    continue;
                }

                RenderSelection? reply = await CoreClient.CallAsync<RenderSelection>(
                    new RenderSelectRequest(layer.Doc.Id, mode, (float)(at.X * layer.Scale), (float)(at.Y * layer.Scale)));
                if (reply is not null && _layer?.Doc == layer.Doc)
                {
                    ShowSelection(reply.HasSelection ? reply.Rects : [], layer.Scale);
                }
            }
            catch (CoreException ex)
            {
                // The document closed during the call, such as on a new open. Its selection is gone.
                AppLog.Error(ex, handled: true);
            }
        }

        _selects.Clear();
        _selecting = false;
    }

    // Draws the rectangles of the selection, in device pixels of the document, over the tiles.
    private void ShowSelection(List<float[]> rects, float scale = 1)
    {
        HasSelection = rects.Count > 0;
        _overlay.Children.Clear();
        foreach (float[] box in rects)
        {
            var rect = new Rectangle { Width = box[2] / scale, Height = box[3] / scale, Fill = _overlay.Fill, Opacity = 0.4 };
            Canvas.SetLeft(rect, box[0] / scale);
            Canvas.SetTop(rect, box[1] / scale);
            _overlay.Children.Add(rect);
        }

        // In test runs, the overlay tells its count of rectangles.
        if (TestHooks.DataDir is not null)
        {
            AutomationProperties.SetItemStatus(_overlay, "rects:" + rects.Count.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static async Task<RenderHit?> HitAsync(Layer layer, Point at)
    {
        try
        {
            return await CoreClient.CallAsync<RenderHit>(new RenderHitRequest(layer.Doc.Id, (float)(at.X * layer.Scale), (float)(at.Y * layer.Scale)));
        }
        catch (CoreException)
        {
            // The document closed during the call, such as on a resize.
            return null;
        }
    }

    // Only web and mail links open. The core gives only those, and this check keeps the rule here too.
    private static Uri? LinkOf(RenderHit? hit) =>
        hit?.Href is { } href && Uri.TryCreate(href, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https" or "mailto" ? uri : null;

    // A drag sends extend. Without a press, the island does not show the hand or the text cursor, so the canvas asks
    // the core what is under the pointer. It asks only after a move of 2 DIPs or more, with one call at a time, and the
    // newest position wins. Until the answer comes, the cursor of the last answer shows.
    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        _inside     = true;
        Point point = e.GetCurrentPoint(_surface).Position;
        if (_press is { } press)
        {
            _dragging |= Math.Abs(point.X - press.X) > 4 || Math.Abs(point.Y - press.Y) > 4;
            // A touch drag is a pan: it ends the tap and selects nothing.
            if (_dragging && e.Pointer.PointerDeviceType != PointerDeviceType.Touch)
            {
                PointerCursor.Show(PointerCursor.IBeam);
                Select("extend", point);
            }

            return;
        }

        if (_cursor != PointerCursor.Arrow)
        {
            PointerCursor.Show(_cursor);
        }

        if (_layer is null || (Math.Abs(point.X - _hitAt.X) < 2 && Math.Abs(point.Y - _hitAt.Y) < 2))
        {
            return;
        }

        _hoverAt = point;
        if (!_hitting)
        {
            FindHoveredLink();
        }
    }

    // A UI entry point is async void. See Open.
    private async void FindHoveredLink()
    {
        _hitting = true;
        while (_hoverAt is { } point && _layer is { } layer)
        {
            _hoverAt = null;
            _hitAt   = point;
            RenderHit? hit = await HitAsync(layer, point);
            int cursor     = hit switch
            {
                { Href: not null } => PointerCursor.Hand,
                { Text: true }     => PointerCursor.IBeam,
                _                  => PointerCursor.Arrow,
            };
            if (_inside && _press is null && cursor != _cursor)
            {
                _cursor = cursor;
                PointerCursor.Show(cursor);
            }
        }

        _hitting = false;
    }

    /// <summary>
    /// Opens a link in the browser or the mail app. A UI test run writes it to <c>opened-link.txt</c> in its data folder
    /// instead. A page of the fake Google server then opens without a browser.
    /// </summary>
    /// <param name="uri">The link.</param>
    /// <returns>A task that completes when the link is handed on.</returns>
    internal static async Task OpenLinkAsync(Uri uri)
    {
        if (TestHooks.DataDir is { } dataDir)
        {
            await File.AppendAllTextAsync(Path.Combine(dataDir, "opened-link.txt"), uri.OriginalString);
            _ = TestHooks.OpenInFakeBrowser(uri);
            return;
        }

        _ = await Launcher.LaunchUriAsync(uri);
    }

    // The rectangles of the selection over the tiles. It has a UI Automation element, so a test can find it.
    private sealed partial class SelectionOverlay : Canvas
    {
        public Brush? Fill { get; set; }

        // True when the point is in one of the rectangles.
        public bool Contains(Point at) => Children.OfType<Rectangle>().Any(rect =>
            at.X >= Canvas.GetLeft(rect) && at.X <= Canvas.GetLeft(rect) + rect.Width && at.Y >= Canvas.GetTop(rect) && at.Y <= Canvas.GetTop(rect) + rect.Height);

        protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
    }

    // Holds the panel of the presenter. It has a UI Automation element (MailPanel_<id>), so a test can see that the
    // presenter draws and whether a GIF plays.
    private sealed partial class PanelHost : Canvas
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
    }

    // An open render document. A tile draws inside the gate, and the close sets Closed inside it.
    private sealed class OpenDoc(ulong id)
    {
        public ulong Id { get; } = id;

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public bool Closed { get; set; }
    }

    // The tiles of one layout and colors of a document: one viewport width, scale and color request.
    private sealed class Layer(OpenDoc doc, float width, float contentWidth, float scale, uint heightPx, bool wantsDark, bool dark, uint? quoteTop)
    {
        public OpenDoc Doc { get; } = doc;

        // The top of the gap before shown history in device pixels, or null.
        public uint? QuoteTop { get; } = quoteTop;

        // True when the layer asked for dark colors.
        public bool WantsDark { get; } = wantsDark;

        // True when the tiles show dark colors. Mail that is already dark keeps its colors.
        public bool Dark { get; } = dark;

        // The viewport width of the layout in DIPs.
        public float Width { get; } = width;

        // The width of the content in DIPs: the viewport width, or more for wide mail.
        public float ContentWidth { get; } = contentWidth;

        // True when the content is not wider than the viewport. The core then gives the viewport width.
        public bool Fits => ContentWidth <= Width + 0.5f;

        public float Scale { get; } = scale;

        // The width of a tile row in device pixels. The core rounds up the same way, in single precision.
        public int WidthPx { get; } = (int)MathF.Ceiling(contentWidth * scale);

        public uint HeightPx { get; } = heightPx;

        public Canvas Canvas { get; } = new() { IsHitTestVisible = false };

        // The animated GIFs that play over the tiles of the layer.
        public List<Image> Animations { get; } = [];

        // True once PlayAnimations put all the GIFs of the layer on the surface, or gave up.
        public bool AnimationsReady { get; set; }

        public Dictionary<int, Image> Tiles { get; } = [];

        public Dictionary<int, int> Attempts { get; } = [];
    }
}
