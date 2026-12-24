using System.Diagnostics;
using System.Globalization;
using Mail.App.Core;
using Mail.App.Windowing;
using Windows.Devices.Input;
using Windows.System;
using Windows.UI.Input;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Muxc = Microsoft.UI.Xaml.Controls;

namespace Mail.App.Views;

/// <summary>
/// Shows the main window: the title bar with the search box, and the body below it. The body shows sign-in until an
/// account exists, then the mail: the views, the labels and the accounts on the left, and the island on the right.
/// </summary>
/// <remarks>
/// <para>
/// The window is a <see cref="XamlWindow"/>: a Win32 window that hosts this content in a XAML Island, with synced
/// resizing and Mica. The title bar is the <see cref="TitleBar"/> of the app.
/// </para>
/// <para>
/// With more than one account, the Accounts section of the pane filters every view to one account, or shows all
/// accounts merged. The filter stays while the view changes. Sign-in shows in the body for the first account, for Add
/// account and for a new password of one account.
/// </para>
/// <para>
/// The island holds the top bar, the list and the reader, or Settings. The top bar shows the title of the view and the
/// actions of the context: Compose and the view toggle with no thread open, else the actions of the open thread.
/// The search box shows its results in the island as the Search view. Esc or an empty box shows the view again.
/// </para>
/// <para>
/// The Gmail shortcuts come through <see cref="XamlWindow.KeyPressed"/>, so they work wherever the focus is.
/// <see cref="Shortcuts"/> maps each key to a command, and the command bar (Ctrl+K) runs the same commands by name.
/// The shortcuts do nothing while a text box, the command bar, a menu, a flyout or a dialog has the focus.
/// </para>
/// </remarks>
public sealed partial class MainWindow : UserControl
{
    // Effective pixels.
    private const double MinWindowWidth  = 800;
    private const double MinWindowHeight = 560;

    // The list column of the split view, as in Spark: 362 px while the reader keeps at least 590 px, and never less
    // than 300 px.
    private const double MaxListWidth    = 464;
    private const double MinListWidth    = 362;
    private const double MinReaderWidth  = 590;

    private const int VkShift   = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu    = 0x12;

    private readonly XamlWindow _window = new(XamlWindowKind.Main);
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _toastTimer  = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _undoDeadline = new();
    private readonly DispatcherTimer _countdown    = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly Muxc.NavigationViewItemHeader _labelsHeader = new() { Content = "Labels", Visibility = Visibility.Collapsed };
    private readonly List<Muxc.NavigationViewItem> _labelItems = [];
    private readonly Muxc.NavigationViewItemHeader _accountsHeader = new() { Content = "Accounts", Visibility = Visibility.Collapsed };
    private readonly List<Muxc.NavigationViewItem> _accountItems = [];

    // The tag of the view that shows. A closed pane keeps its label item, so the item stays selected.
    private string? _paneKeep;
    private bool _gatekeeper;
    private bool _labelsQueued;
    private int _labelsCall;
    private int _suggestCall;

    // The text of the search box at the last Esc. The box raises TextChanged late, so a change event for this text
    // after Esc is old and opens nothing.
    private string? _escapedText;
    private FrameworkElement? _suggestionList;
    private string? _submitted;
    private bool _mailShown;
    private uint? _scope;
    private object? _lastView;
    private SummaryItem? _openRow;
    private uint? _reconnecting;
    private int _reconnectCall;
    private bool _googleConfigured = true;
    private readonly Dictionary<uint, string> _reconnectErrors = [];

    // The actions of the session that Undo takes back, the newest last. See LastUndo.
    private readonly List<UndoStep> _undoSteps = [];

    // The clicks on Undo that still run, so a fast second Z waits for the first. See OnUndoClick.
    private int _undoClicks;

    // "Send emails by default from" (last_used or an address) and the address of the last send, for a new message.
    private string _defaultFrom = "last_used";
    private string _lastFrom    = "";

    // The start and the length of the hold that the send toast shows.
    private long _holdStarted;
    private TimeSpan _hold;
    private readonly Shortcuts _shortcuts = new();
    private readonly CommandBar _commands = new();
    private Dictionary<string, uint> _commandUse = [];
    private bool _quitting;

    // The draft in its own window after Pop out, or null. One compose at a time: the dock or this window.
    private ComposeWindow? _popOut;

    // The longest wait for the draft saves when the window closes, and whether that wait runs.
    private static readonly TimeSpan DraftSaveBound = TimeSpan.FromSeconds(5);
    private bool _closeSaving;

    // The history of the island. While a page of the history shows, _restoring keeps the sidebar and the search box
    // from making a new page.
    private readonly NavStack _nav = new(SmartEntry());
    private bool _restoring;
    private SummaryItem? _pageRow;

    // The row that a thread page opens when an action that started on its thread takes the thread out of the list.
    // After the action ends, After holds the count of list loads that had started, so the first load after it clears
    // the row and a later sync never opens it.
    private ((uint Account, long ThreadId) Page, SummaryItem Next, int? After)? _pageNext;
    private bool _pageGone;
    private int _pageCall;
    private string _listTitle = "";
    private string _listGlyph = "";
    private string _scopeText = "";
    private bool _xButtonHandled;
    private bool _settingsShown;
    private bool _viewModeKnown;

    /// <summary>
    /// Creates the window with an empty body. The App then calls <see cref="ShowAccounts"/>.
    /// </summary>
    public MainWindow()
    {
        InitializeComponent();
        RootGrid.RequestedTheme = TestHooks.Theme switch
        {
            "light" => ElementTheme.Light,
            "dark"  => ElementTheme.Dark,
            _       => ElementTheme.Default,
        };

        foreach (NavItem view in NavItems.All)
        {
            Nav.MenuItems.Add(NewNavItem(view));
        }

        // Accounts and labels: the items follow their header and come from the core. Accounts come first, so they
        // stay on screen with many labels.
        Nav.MenuItems.Add(_accountsHeader);
        Nav.MenuItems.Add(_labelsHeader);
        Nav.ItemInvoked += OnNavItemInvoked;
        CoreClient.EventRaised += coreEvent =>
        {
            if (coreEvent.Event == "changed")
            {
                RequestLabels();
            }

            // A contacts change brings or takes the profile photo of the account, or sets it to Reconnect. A Google
            // sign-in adds or changes an account. New signatures change Settings.
            if (coreEvent.Event is "contacts_status" or "signatures_status" || coreEvent is { Event: "google_sign_in", State: "connected" })
            {
                ReloadAccounts();
            }

            if (coreEvent.Event == "send_failed")
            {
                ShowSendFailed(coreEvent);
            }
        };

        MailList.ThreadOpened          += ShowReader;
        MailList.ThreadPageRequested   += row => _ = GoAsync(ThreadEntry(row), row: row);
        MailList.DraftRequested        += row => OpenCompose("draft", row.Summary.Id, row.Summary.Account, row.Summary.DraftId);
        MailList.BundleRequested       += section => _ = GoAsync(new NavEntry(NavKind.Bundle, _nav.Current.View, _scope, null, section, null, null));
        Reader.ReactionSent            += (token, holdMs, id, emoji) =>
            OfferUndo(new UndoStep("Reaction sent", (ulong[])[token], Stopwatch.GetTimestamp(), TimeSpan.FromMilliseconds(holdMs)) { Reaction = (id, emoji) });
        Reader.OwnReactionClicked      += (id, emoji) =>
        {
            // Your own chip undoes its own reaction while its hold runs; after the hold, or for another reaction, it does
            // nothing.
            if (LastUndo()?.Reaction == (id, emoji))
            {
                OnUndoClick(UndoButton, new RoutedEventArgs());
            }
        };
        MailList.OpenRowRefreshed      += row =>
        {
            // A preview that Accept made a normal view stays one while the list still has the row of New Senders.
            if (!OnPage && row.IsNewSender == _openRow?.IsNewSender)
            {
                ShowThreadActions(row);
            }

            // A reply that the user sent, or new mail from elsewhere, shows in the open conversation at once.
            Reader.Refresh(row);
        };
        MailList.RowsShown             += ShowRowsOfPage;
        MailList.ActionStarted         += KeepPageNext;
        MailList.ActionCompleted       += () =>
        {
            if (_pageNext is { After: null } kept)
            {
                _pageNext = kept with { After = MailList.LoadStarts };
            }
        };
        MailList.TitleChanged          += (title, glyph) =>
        {
            _listTitle = title;
            _listGlyph = glyph;
            ShowTitle();
        };
        MailList.NewSendersRequested   += () => GoTo(NavItems.NewSenders);
        MailArea.SizeChanged           += (_, _) => ShowListWidth();
        MailList.SignInAgainRequested  += SignInAgain;
        MailList.LabelPickerRequested  += ShowLabelPicker;
        MailList.ActionCompleted       += RequestLabels;
        MailList.UndoOffered           += (text, tokens, started, thread) => OfferUndo(new UndoStep(text, tokens, started) { Thread = thread });
        _commands.Commands             = CommandList;
        _commands.Rank                 = id => (int)Math.Min(_commandUse.GetValueOrDefault(id), int.MaxValue);
        _commands.SearchMail           = Search;
        _commands.OpenChanged          += open => CommandDim.Visibility = Shown(open);
        RootGrid.SizeChanged           += (_, _) => PlaceCommandAnchor();
        _toastTimer.Tick               += (_, _) => HideToast();
        _undoDeadline.Tick             += (_, _) => HideToast();
        _countdown.Tick                += (_, _) => ShowCountdown();
        UndoToast.Tapped               += OnUndoToastTapped;
        UndoToast.PointerEntered       += (_, _) => HoldToast(true);
        UndoToast.PointerExited        += (_, _) => HoldToast(HasToastFocus());
        UndoToast.PointerCanceled      += (_, _) => HoldToast(HasToastFocus());
        UndoToast.GotFocus             += (_, _) => HoldToast(true);
        UndoToast.LostFocus            += (_, _) => HoldToast(HasToastFocus());
        Composer.Closed                += () =>
        {
            ShowDock();
            if (Composer.HadFocus && _popOut is null)
            {
                MailList.FocusList();
            }
        };
        Composer.HeadingChanged        += ShowDock;
        Composer.MinimizedChanged      += ShowDock;
        Composer.PopOutRequested       += PopOut;
        Composer.Sent                  += ShowSendToast;
        Composer.SignInAgainRequested  += SignInAgain;
        MailArea.SizeChanged           += (_, _) => ShowDock();
        ReaderColumn.SizeChanged       += (_, _) => ShowDock();
        ComposeDock.Shadow             = new ThemeShadow();
        ComposeDock.Translation        = new System.Numerics.Vector3(0, 0, 32);

        // Raised with the shadow of the dock. Over the dock and its shadow when it must share the place with the
        // dock. See ShowToastPlace.
        UndoToast.Shadow               = new ThemeShadow();
        UndoToast.Translation          = new System.Numerics.Vector3(0, 0, 48);
        Reader.ReplyRequested          += (kind, id, account) => OpenCompose(kind, id, account);

        // Drafts under the messages of a thread
        Reader.IsDraftOpen             = draftId => Drafts().Any(pane => pane.IsOpen && pane.DraftId == draftId);
        Reader.DraftEditRequested      += draft => OpenCompose("draft", draft.Id, draft.Account, draft.DraftId);
        Reader.DraftRemoved            += () => ShowToast("Draft removed");
        Reader.DraftSent               += (token, holdMs) =>
            OfferUndo(new UndoStep("Message Sent", (ulong[])[token], Stopwatch.GetTimestamp(), TimeSpan.FromMilliseconds(holdMs)));
        ContactCard.Compose            = (account, to) => OpenCompose("new", null, account, to: to);
        ContactCard.Search             = SearchFor;
        ContactCard.RunSender          = (action, account, address, category) => MailList.RunSender(action, account, address, category);
        ContactCard.Toast              = ShowToast;
        Reader.BackRequested           += () => _ = GoAsync(null, move: -1);
        Reader.ColorsChanged           += ShowDarkToggle;
        Reader.PreviewActionRequested  += RunPreviewAction;
        SettingsArea.GatekeeperChanged += on =>
        {
            _gatekeeper = on;
            MailList.RequestReload();
        };
        SettingsArea.SignedOut         += _ => ReloadAccounts();
        SettingsArea.AddAccountRequested += AddAccount;
        SettingsArea.AccountColorChanged += () => ReloadAccounts(reloadSettings: false);
        SettingsArea.GoogleClientChanged += configured =>
        {
            _googleConfigured = configured;
            ShowReconnect();
        };
        SettingsArea.HasDraftFrom        = account => Drafts().Any(draft => draft.HasChanges && draft.Account == account);
        // A draft during a send cannot save. The saves wait at most DraftSaveBound, so the dialog does not wait long.
        SettingsArea.SaveDraftsFrom      = async account =>
        {
            ComposePane[] drafts = [.. Drafts().Where(draft => draft.HasChanges && draft.Account == account)];
            if (drafts.Any(draft => draft.IsBusy))
            {
                return false;
            }

            Task<bool[]> saves = Task.WhenAll(drafts.Select(draft => draft.SaveAsync()));
            return await Task.WhenAny(saves, Task.Delay(DraftSaveBound)) == saves && (await saves).All(ok => ok);
        };
        SettingsArea.SwitchesChanged     += settings => SwitchesChanged?.Invoke(settings);
        SettingsArea.DefaultFromChanged  += CacheFrom;
        SettingsArea.ViewModeChanged     += list =>
        {
            ShowViewMode(list ? MailViewMode.List : MailViewMode.Split);
            SaveViewMode();
        };

        // The stored mode can differ from the live one after a failed save, so the box shows the live mode.
        SettingsArea.SettingsLoaded      += () => SettingsArea.ShowViewMode(ViewMode == MailViewMode.List);

        _window.Content   = this;
        _window.Title     = "Leaf Mail";
        AppTitleBar.Attach(_window);
        AppTitleBar.AddPassthrough(SearchBox);
        AppTitleBar.PaneToggleRequested += (_, _) => Nav.IsPaneOpen = !Nav.IsPaneOpen;
        AppTitleBar.ComposeRequested    += (_, _) => OpenCompose("new", null, NewMailAccount());
        MailList.BackRequested          += () => _ = GoAsync(null, move: -1);
        _nav.Changed                    += ShowTitle;
        // Escape runs before the box, which would take it to close its suggestions.
        SearchBox.PreviewKeyDown += OnSearchKeyDown;
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            Search(SearchBox.Text.Trim());
        };

        // A pane over the content closes on a press outside it. A press on the title bar row does not reach the
        // light-dismiss layer of the pane, so it closes the pane here.
        _window.FramePressed += (_, _) =>
        {
            if (Nav.IsPaneOpen && Nav.DisplayMode != Muxc.NavigationViewDisplayMode.Expanded)
            {
                Nav.IsPaneOpen = false;
            }
        };

        PointerCursor.Use(Splitter, PointerCursor.SizeWestEast);
        Splitter.ValueRequested += width => SetListWidth(width, save: true);
        _ = Nav.RegisterPropertyChangedCallback(Muxc.NavigationView.IsPaneOpenProperty, (_, _) => ShowPaneSections());

        // The back and forward buttons of the mouse. Over the island the pointer comes first, and the mouse app
        // command of the same press follows, so that one runs nothing.
        RootGrid.AddHandler(PointerPressedEvent, new PointerEventHandler(OnRootPointerPressed), handledEventsToo: true);
        TestHooks.ShowFocus(RootGrid);
        _window.AppCommand += (_, app) =>
        {
            if (app.Mouse && _xButtonHandled)
            {
                _xButtonHandled = false;
                return;
            }

            RunAppCommand(app.Command);
        };

        _window.Resize(1280, 820);
        _window.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        _window.Closing    += OnWindowClosing;
        _window.Closed     += (_, _) => Closed?.Invoke(this, EventArgs.Empty);
        _window.KeyPressed += OnKeyPressed;

        RootGrid.Loaded += (_, _) =>
        {
            ApplyMinimumSize();
            ApplyFrameTheme();
            RootGrid.XamlRoot.Changed += (_, _) => ApplyMinimumSize();
        };
        RootGrid.ActualThemeChanged += (_, _) => ApplyFrameTheme();
    }

    /// <summary>
    /// Occurs after the window closes. The window is gone after this event.
    /// </summary>
    public event EventHandler? Closed;

    /// <summary>
    /// Occurs after a switch of the Background section of Settings changed, with the settings that the core stored.
    /// </summary>
    internal event Action<Settings>? SwitchesChanged;

    /// <summary>
    /// Gets the window, which also gets the messages of the tray icon.
    /// </summary>
    internal XamlWindow Window => _window;

    /// <summary>
    /// Gets or sets whether Close hides the window and the app keeps running, as "Run in the background" says.
    /// </summary>
    internal bool RunInBackground { get; set; }

    /// <summary>
    /// Gets the layout of the island: the list with the reader (split), or the list alone with the open conversation
    /// in it (list). The Mail view setting and Toggle view of the command bar switch it, and the core keeps the choice.
    /// </summary>
    internal MailViewMode ViewMode { get; private set; } = MailViewMode.Split;

    /// <summary>
    /// Shows the window and brings it to the front.
    /// </summary>
    public void Activate() => _window.Activate();

    /// <summary>
    /// Shows the window minimized, without the focus, as a start at sign-in with the tray icon hidden does.
    /// </summary>
    internal void ShowMinimized() => _window.ShowMinimized();

    /// <summary>
    /// Closes the window and quits the app, also with "Run in the background" on. A changed draft shows the window
    /// first, so the user can keep it.
    /// </summary>
    internal void Quit()
    {
        _quitting = true;
        if (Drafts().Any(draft => draft.HasChanges))
        {
            Activate();
        }

        _window.RequestClose();
    }

    /// <summary>
    /// Tells whether the window is in front and shows the Smart Inbox of an account, so new mail there needs no
    /// notification.
    /// </summary>
    /// <param name="account">The account of the new mail.</param>
    /// <returns>True when the user sees that Smart Inbox now.</returns>
    internal bool IsShowingSmart(uint account) =>
        _window.IsVisible && !_window.IsMinimized && Mail.App.Background.BackgroundInterop.GetForegroundWindow() == _window.Hwnd
        && _mailShown && Body.Content is null && SettingsArea.Visibility != Visibility.Visible && SearchBox.Text.Length == 0
        && !OnPage && _nav.Current is { Kind: NavKind.View, View: NavItems.Smart } && (_scope is null || _scope == account);

    /// <summary>
    /// Shows the window on the Smart Inbox of all accounts.
    /// </summary>
    internal void OpenSmart()
    {
        Activate();
        if (!_mailShown)
        {
            return;
        }

        ShowBody(null);
        _ = GoAsync(SmartEntry());
    }

    /// <summary>
    /// Shows the window with a thread as its own page, as a click on its notification does. The page loads the thread
    /// by its ID, so the thread need not show in any list, such as in a bundle. The Smart Inbox is the page
    /// before it, also in the split view. This is the one way to open a thread by its ID.
    /// </summary>
    /// <param name="account">The account of the thread.</param>
    /// <param name="threadId">The Gmail thread ID.</param>
    // A UI entry point is async void. See LoadSettings.
    internal async void OpenThreadPage(uint account, long threadId)
    {
        // Ids only, no mail text.
        AppLog.Note($"OpenThreadPage account {account} thread {threadId} shown {_mailShown} page {_pageRow?.ThreadKey}");
        Activate();
        if (!_mailShown)
        {
            return;
        }

        // The page of this thread shows already: it loads the new message of the notification.
        if (_pageRow is { } page && page.ThreadKey == (account, threadId) && Body.Content is null)
        {
            Reader.Refresh(page);
            return;
        }

        // Any other open message gives way: the notification's thread opens in its place, as in Spark.
        ShowBody(null);
        if (await GoAsync(SmartEntry()))
        {
            _ = await GoAsync(new NavEntry(NavKind.Thread, NavItems.Smart, null, null, null, account, threadId));
        }
    }

    /// <summary>
    /// Shows the window with a new email, as the tray menu does.
    /// </summary>
    internal void NewEmail()
    {
        Activate();
        if (_mailShown && Body.Content is null)
        {
            OpenCompose("new", null, NewMailAccount());
        }
    }

    /// <summary>
    /// Shows the window on Settings, as the tray menu does.
    /// </summary>
    internal void OpenSettings()
    {
        Activate();
        if (_mailShown)
        {
            ShowBody(null);
            GoTo("settings");
        }
    }

    /// <summary>
    /// Runs an action of the list on one thread, such as Done from a notification. Done gives the undo toast as in the
    /// list.
    /// </summary>
    /// <param name="action">The action of the core: <c>archive</c> or <c>mark_read</c>.</param>
    /// <param name="account">The account of the message.</param>
    /// <param name="id">The message ID.</param>
    /// <returns>The call of the core.</returns>
    internal Task RunOnThread(string action, uint account, long id) => MailList.RunOnMessage(action, account, id);

    /// <summary>
    /// Shows the first sign-in when no account works, and the mail of the accounts otherwise. An account whose store
    /// did not open only shows in Settings.
    /// </summary>
    /// <param name="accounts">The accounts of the core.</param>
    internal void ShowAccounts(IReadOnlyList<Account> accounts)
    {
        List<Account> healthy  = [.. accounts.Where(account => !account.Broken)];
        AccountColors.Accounts = healthy;

        // The core cancels the sign-in of an account that goes, and sends no event, so the wait stops here.
        if (GoogleSignIn.WaitingFor is uint waiting && !accounts.Any(account => account.Number == waiting))
        {
            GoogleSignIn.Cancel();
        }
        if (healthy.Count == 0)
        {
            Composer.Close();
            _popOut?.Pane.Close();
            MailList.CloseThread();
            ShowThreadPage(null, null);
            _nav.Reset(SmartEntry());
            _settingsShown          = false;
            SettingsArea.Visibility = Visibility.Collapsed;
            _mailShown              = false;
            ReconnectBar.Visibility = Visibility.Collapsed;
            ShowBody(new SignInPage(_ => ReloadAccounts()));
            return;
        }

        // A draft or a filter of an account that is gone goes too.
        foreach (ComposePane draft in Drafts().Where(draft => draft.IsOpen && !healthy.Any(account => account.Number == draft.Account)))
        {
            draft.Close();
        }

        if (_scope is uint scope && !healthy.Any(account => account.Number == scope))
        {
            _scope = null;
            MailList.ShowScope(null);
        }

        // The history forgets the pages of an account that is gone. On such a page, the Smart Inbox shows.
        bool Missing(uint? number) => number is uint value && !healthy.Any(account => account.Number == value);
        bool Gone(NavEntry entry) => Missing(entry.Scope) || Missing(entry.Account);
        _nav.Forget(Gone);
        if (_mailShown && Gone(_nav.Current))
        {
            _nav.Replace(SmartEntry());
            Show(_nav.Current, restore: false, null);
        }

        ShowAccountItems(healthy);
        MarkScope();
        ShowReconnect();
        MailList.AccountsChanged();
        RequestLabels();
        if (!_mailShown)
        {
            _mailShown = true;
            _scope     = null;
            ShowBody(null);
            MarkScope();
            MailList.ShowScope(null);

            // The mail shows after the view mode is known, so the split view does not show first for list mode
            _viewModeKnown = false;
            _nav.Reset(SmartEntry());
            MailList.ShowView(NavItems.Smart);
            Show(_nav.Current, restore: false, null);
            MailArea.Visibility = Visibility.Collapsed;
            LoadSettings();
        }
    }

    // Reads the accounts again, after a sign-in, a sign-out or a color pick. A failed read keeps the window as it is.
    // A color pick does not load Settings again: the card already shows the color, and new cards animate.
    // A UI entry point is async void. See LoadSettings.
    private async void ReloadAccounts(bool reloadSettings = true)
    {
        AccountsReply? reply;
        try
        {
            reply = await CoreClient.CallAsync<AccountsReply>(new AccountsRequest());
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
            return;
        }

        ShowAccounts(reply?.Accounts ?? []);
        if (reloadSettings && SettingsArea.Visibility == Visibility.Visible)
        {
            SettingsArea.Load();
        }
    }

    // Shows a page, such as sign-in, in place of the mail, or the mail again for null.
    private void ShowBody(UIElement? page)
    {
        Body.Content         = page;
        Nav.Visibility       = page is null ? Visibility.Visible : Visibility.Collapsed;
        SearchBox.Visibility = Nav.Visibility;
        AppTitleBar.IsPaneToggleButtonVisible = page is null;
        AppTitleBar.IsComposeButtonVisible    = page is null;
        ShowTitle();
    }

    // Add account shows sign-in with Cancel. Both go back to where the user was. The link to set up Google sign-in
    // goes to its section in Settings.
    private void AddAccount() => ShowBody(new SignInPage(_ =>
    {
        ShowBody(null);
        ReloadAccounts();
    }, cancel: () => ShowBody(null), setUpGoogle: ShowGoogleSettings));

    // Shows the mail again, then the Google sign-in section of Settings.
    private void ShowGoogleSettings()
    {
        ShowBody(null);
        GoTo("settings");
        SettingsArea.ShowGoogleSection();
    }

    // The notice over the mail names the first account whose Google sign-in stopped working. It stays until that
    // account signs in again or goes. While the browser shows the Google page, the notice says so and offers Cancel.
    // The last error of each account stays until its next try. Without a Google client, Reconnect is off.
    // A UI entry point is async void. See LoadSettings.
    private async void ShowReconnect()
    {
        ShowReconnectNow();
        try
        {
            _googleConfigured = (await CoreClient.CallAsync<OauthConfigReply>(new OauthConfigGetRequest()))?.Configured == true;
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
        }

        ShowReconnectNow();
    }

    private void ShowReconnectNow()
    {
        Account? account = AccountColors.Accounts.FirstOrDefault(account => account.NeedsReconnect);
        foreach (uint fixedAccount in _reconnectErrors.Keys.Where(number => !AccountColors.Accounts.Any(a => a.Number == number && a.NeedsReconnect)).ToList())
        {
            _ = _reconnectErrors.Remove(fixedAccount);
        }

        AccountMenuItem.InfoBadge = account is null ? null : NewReconnectBadge();
        ReconnectBar.Visibility   = Shown(account is not null);
        if (account is null || _reconnecting == account.Number)
        {
            return;
        }

        string text   = $"{account.Email} needs you to sign in again.";
        string? error = _googleConfigured ? _reconnectErrors.GetValueOrDefault(account.Number) : "Add the Google client ID and client secret first.";
        ReconnectBar.Tag          = account.Number;
        ReconnectButton.IsEnabled = _googleConfigured;
        ShowReconnectText(error is null ? text : $"{text} {error}", "Reconnect");
    }

    private static Muxc.InfoBadge NewReconnectBadge()
    {
        var badge = new Muxc.InfoBadge { Style = (Style)Application.Current.Resources["CautionIconInfoBadgeStyle"] };
        AutomationProperties.SetName(badge, "Needs sign-in");
        return badge;
    }

    private void ShowReconnectText(string message, string button)
    {
        ReconnectBar.Message = message;
        AutomationProperties.SetName(ReconnectBar, message);
        ReconnectButton.Content = button;
    }

    // Cancel stops only the sign-in of the account that the notice names. When the notice names another account, its
    // Reconnect starts the sign-in of that account.
    private void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        if (ReconnectBar.Tag is not uint account)
        {
            return;
        }

        if (_reconnecting == account)
        {
            GoogleSignIn.Cancel();
        }
        else
        {
            Reconnect(account);
        }
    }

    // Signs in a Google account again. The accounts load again after the sign-in, so the notice goes. A failed
    // sign-in shows its reason in the notice.
    // A UI entry point is async void. See LoadSettings.
    private async void Reconnect(uint account)
    {
        int call                  = ++_reconnectCall;
        _reconnecting             = account;
        _ = _reconnectErrors.Remove(account);
        ReconnectBar.Tag          = account;
        ReconnectBar.Visibility   = Visibility.Visible;
        ReconnectButton.IsEnabled = true;
        ShowReconnectText("Finish signing in in your browser.", "Cancel");
        try
        {
            CoreEvent? result = await GoogleSignIn.RunAsync(account);
            if (result?.State == "error")
            {
                _reconnectErrors[account] = result.Error?.Message ?? "Google sign-in didn't finish.";
            }
        }
        catch (CoreException ex)
        {
            _reconnectErrors[account] = ex.Message;
        }

        // A newer reconnect that canceled this one still waits.
        if (call != _reconnectCall)
        {
            return;
        }

        _reconnecting = null;
        ShowReconnectNow();
    }

    private static Muxc.NavigationViewItem NewNavItem(NavItem view)
    {
        var item = new Muxc.NavigationViewItem { Content = view.Title, Tag = view.View, Icon = new FontIcon { Glyph = view.Glyph } };
        AutomationProperties.SetAutomationId(item, view.AutomationId);
        return item;
    }

    // The list owns the open thread. The reader and the top bar only follow it. The dock keeps its draft over another
    // thread.
    private void ShowReader(SummaryItem? row)
    {
        // A thread page owns the reader. The split view shows its open thread again after the page.
        if (OnPage)
        {
            return;
        }

        ReaderEmpty.Visibility = row is null ? Visibility.Visible : Visibility.Collapsed;
        Reader.Show(row);
        ShowThreadActions(row);
    }

    // Trash is read-only. A New Senders row is a read-only preview with only Accept and Block. Spam has Not spam and
    // More. A load of the list can change the row, such as Pinned, so the labels follow each load.
    private void ShowThreadActions(SummaryItem? row)
    {
        _openRow                 = row;
        ThreadActions.Visibility = Shown(row is not null);
        ShowActionsWidth();
        if (row is null)
        {
            return;
        }

        PreviewActions.Visibility = Shown(row.IsNewSender);
        ReplyActions.Visibility   = Shown(row.View != NavItems.Trash && !row.IsSpam && !row.IsNewSender);
        ReplyDivider.Visibility   = Shown(row.CanTriage || row.IsSpam);
        TriageActions.Visibility  = Shown(row.CanTriage);
        SpamButton.Visibility     = Shown(row.CanReportSpam || row.IsSpam);
        MoreButton.Visibility     = Shown(row.CanTriage || row.IsSpam);
        SetAction(DoneButton, row.ArchiveGlyph, row.ArchiveLabel, " (E)");
        SetAction(PinButton, row.PinGlyph, row.PinLabel, " (S)");
        SetAction(SpamButton, row.IsSpam ? "\uE7A7" : "\uE730", row.IsSpam ? "Not spam" : "Report spam", row.IsSpam ? "" : " (!)");

        // A kept draft can outlive its row. Then only the reply box works.
        bool listed = MailList.Contains(row);
        foreach (Button button in (Button[])[DoneButton, PinButton, SnoozeButton, TrashButton, SpamButton, MoreButton])
        {
            button.IsEnabled = listed;
        }
    }

    private static void SetAction(Button button, string glyph, string label, string key)
    {
        button.Content = glyph;
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label + key);
    }

    private static Visibility Shown(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private void OnReplyClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string kind)
        {
            RequestReply(kind);
        }
    }

    // The list runs the action, so it keeps its selected and open thread.
    private void OnThreadActionClick(object sender, RoutedEventArgs e)
    {
        if (_openRow is { } row && sender is FrameworkElement { Tag: string action } button)
        {
            MailList.RunRowAction(action, row, button);
        }
    }

    private void OnSpamClick(object sender, RoutedEventArgs e)
    {
        if (_openRow is { } row)
        {
            MailList.RunRowAction(row.IsSpam ? "not_spam" : "report_spam", row, SpamButton);
        }
    }

    // The sun/moon button follows the open conversation: it shows while a message can switch colors.
    private void ShowDarkToggle()
    {
        DarkToggleButton.Visibility = Shown(Reader.CanSwitchColors);
        bool original               = Reader.ShowsOriginal;
        SetAction(DarkToggleButton, original ? "\uE708" : "\uE706", original ? "Show dark colors" : "Show original colors", "");
    }

    private void OnDarkToggleClick(object sender, RoutedEventArgs e) => Reader.SetOriginal(!Reader.ShowsOriginal);

    // The same menu as a right-click on the row, then Print and Save as PDF. A conversation of two or more messages
    // adds Expand all emails and Collapse all emails at the end.
    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        if (_openRow is not { } row)
        {
            return;
        }

        List<MenuFlyoutItemBase> more =
        [
            MailListView.MenuItem("MenuPrint", "Print\u2026", "\uE749", Reader.Print, "Ctrl+P"),
            MailListView.MenuItem("MenuSavePdf", "Save as PDF\u2026", "\uEA90", Reader.SaveAsPdf),
        ];
        if (Reader.MessageCount > 1)
        {
            more.Add(MailListView.MenuItem("MenuExpandAll", "Expand all emails", "\uE8A9", Reader.ExpandAll));
            more.Add(MailListView.MenuItem("MenuCollapseAll", "Collapse all emails", "\uE7B3", Reader.CollapseAll));
        }

        MailList.ShowRowMenu(row, MoreButton, more);
    }

    // =========================================================================
    // GATEKEEPER PREVIEW
    // =========================================================================

    private void OnPreviewAcceptClick(object sender, RoutedEventArgs e) => RunPreviewAction("accept");

    private void OnPreviewBlockClick(object sender, RoutedEventArgs e) => RunPreviewAction("block");

    // True while the reader shows the row as a Gatekeeper preview: on its page, or open in the split view.
    private bool IsPreview(SummaryItem row) => row.IsNewSender && (_pageRow ?? _openRow)?.ThreadKey == row.ThreadKey;

    // Accept, Accept and open or Block of the open preview, from its sender card, the top bar, or a shortcut.
    // Accept and open turns the preview into the normal view, which marks the mail read (Spark: Accept and Open).
    // Accept and Block leave it: Back on a page, the reader closes in the split view. Each gives its undo toast.
    private void RunPreviewAction(string action)
    {
        if ((_pageRow ?? _openRow) is not { IsNewSender: true } row)
        {
            return;
        }

        if (action == "accept_open")
        {
            AcceptOpen(row);
            return;
        }

        if (action == "block")
        {
            MailList.RunSender("block", row);
        }
        else
        {
            MailList.AcceptSender(row);
        }

        // These go Back, not to the next row that the action noted.
        _pageNext = null;
        if (OnPage)
        {
            _ = GoAsync(null, move: -1);
        }
        else
        {
            MailList.CloseThread();
        }
    }

    // T and Accept and open: accepts the sender of a New Senders row and opens its mail as a normal view, which marks
    // it read. An open preview becomes that view in its place. Else list mode opens a thread page.
    private void AcceptOpen(SummaryItem row)
    {
        MailList.AcceptSender(row);
        var open = new SummaryItem(row.Summary, NavItems.Smart);
        if (OnPage && _pageRow?.ThreadKey == row.ThreadKey)
        {
            _nav.Current.Preview = false;
            _nav.Current.Listed  = false;
            _pageRow             = open;
        }
        else if (ViewMode == MailViewMode.List && !OnPage)
        {
            _ = GoAsync(ThreadEntry(open), row: open);
            return;
        }
        else
        {
            MailList.HoldThread(open);
        }

        Reader.Show(open);
        ShowThreadActions(open);
    }

    // Toggle view of the command bar. Settings shows the new mode.
    private void ToggleViewMode()
    {
        ShowViewMode(ViewMode == MailViewMode.Split ? MailViewMode.List : MailViewMode.Split);
        SettingsArea.ShowViewMode(ViewMode == MailViewMode.List);
        SaveViewMode();
    }

    // List mode opens each thread as its own page. A thread page stays a page in both modes. A change in Settings only
    // changes the layout: Settings shows, so no open thread is in view.
    private void ShowViewMode(MailViewMode mode)
    {
        bool changed = mode != ViewMode;
        if (changed && _nav.Current.View != "settings")
        {
            // The open thread and its draft stay on screen: the split reader becomes a thread page, and a thread page
            // becomes the split reader.
            if (mode == MailViewMode.List && !OnPage && MailList.OpenThreadRow is { } open)
            {
                (_nav.Current.Offset, _nav.Current.Row, _nav.Current.Bundle) = MailList.Place;
                NavEntry entry                          = ThreadEntry(open);
                _ = _nav.Push(entry);
                ShowThreadPage(entry, open);
            }
            else if (mode == MailViewMode.Split && _pageRow is { } page)
            {
                MailList.KeepThread(page);
                _        = _nav.Back();
                ViewMode = mode;
                LeaveThreadPage();
            }
        }

        if (changed)
        {
            ViewMode = mode;
            MailList.ShowListMode(mode == MailViewMode.List);
            ShowLayout();
        }
    }

    // Split: the list from the top of the island, the divider and the reader area. List: the list spans the island.
    // A thread page: the reader area spans the island in both modes.
    private void ShowLayout()
    {
        bool list    = ViewMode == MailViewMode.List;
        bool page    = OnPage;
        bool full    = list || page;
        ReaderColumn.Visibility = Shown(!full);
        MailList.Visibility     = Shown(!full || !page);
        ReaderArea.Visibility   = Shown(!full || page);
        ReaderArea.Margin       = new Thickness(full ? 0 : 1, 0, 0, 0);
        Grid.SetColumnSpan(MailList, list ? 2 : 1);

        // The list starts at the top of the island in both modes, with its title over the rows.
        Grid.SetColumn(ReaderArea, full ? 0 : 1);
        Grid.SetColumnSpan(ReaderArea, full ? 2 : 1);

        // The actions follow the reader, so a full page gives them its whole width and none is cut.
        Grid.SetColumn(TopBarActions, full ? 0 : 1);
        Grid.SetColumnSpan(TopBarActions, full ? 2 : 1);
        ShowListWidth();
        ShowDock();
    }

    // The width of the list column in the split view, and the layout of the list and the reader (PageEdge). The buttons
    // of the top bar line up with the right edge of the text of the rows and of the message cards of a full page.
    private void ShowListWidth()
    {
        double width = MailArea.ActualWidth;
        bool list    = ViewMode == MailViewMode.List;
        double room            = Math.Max(MinListWidth, Math.Min(MaxListWidth, width - MinReaderWidth));
        ListColumn.Width       = new GridLength(Math.Min(_listWidth, room));
        Splitter.Show(ListColumn.Width.Value, MinListWidth, room);
        Splitter.Visibility    = Shown(!list && !OnPage);
        Reader.SetPage(OnPage);
        // The last button ends on the right edge of the row highlights and cards (PageEdge.Box), as Back starts on their left
        // ends on the right edge of the text. Back and the row sit at PageEdge.BarTop on every page.
        TopBarActions.Padding  = new Thickness(8, PageEdge.BarTop, PageEdge.Box, 12);
        ShowActionsWidth();
        MailList.SetLayout(split: !list);
    }

    private void OnThreadActionsSizeChanged(object sender, SizeChangedEventArgs e) => ShowActionsWidth();

    // The reader keeps the room of the actions free in its header row: their width and the right padding of the bar.
    private void ShowActionsWidth() =>
        Reader.SetActionsWidth(ThreadActions.Visibility == Visibility.Visible ? ThreadActions.ActualWidth + TopBarActions.Padding.Right : 0);

    // =========================================================================
    // SPLITTER
    // =========================================================================

    // The width that the user picked for the list, from 362 to 464. A narrow island makes the list narrower, to keep
    // 590 for the reader, but never below 362. Then the reader gets narrower.
    private double _listWidth = MinListWidth;
    private double? _dragFrom;
    private bool _splitterHover;

    // Only the left button of a mouse drags. Touch and pen drag as they press.
    private void OnSplitterPressed(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(MailArea);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _dragFrom = point.Position.X - ListColumn.ActualWidth;
        _         = Splitter.Focus(FocusState.Pointer);
        _         = Splitter.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnSplitterMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragFrom is not double from)
        {
            return;
        }

        SetListWidth(e.GetCurrentPoint(MailArea).Position.X - from, save: false);
        e.Handled = true;
    }

    private void OnSplitterReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragFrom is null)
        {
            return;
        }

        _dragFrom = null;
        Splitter.ReleasePointerCaptures();
        ShowSplitterLine();
        SaveListWidth();
    }

    private void OnSplitterHover(object sender, RoutedEventArgs e) => ShowSplitterLine();

    private void OnSplitterEntered(object sender, PointerRoutedEventArgs e)
    {
        _splitterHover = true;
        ShowSplitterLine();
    }

    private void OnSplitterExited(object sender, PointerRoutedEventArgs e)
    {
        _splitterHover = false;
        ShowSplitterLine();
    }

    // The line shows while the pointer is on the splitter, while it drags, and while the splitter has the focus.
    private void ShowSplitterLine() =>
        SplitterLine.Opacity = _splitterHover || _dragFrom is not null || Splitter.FocusState != FocusState.Unfocused ? 1 : 0;

    private void OnSplitterKeyDown(object sender, KeyRoutedEventArgs e)
    {
        int step = e.Key switch
        {
            VirtualKey.Left  => -8,
            VirtualKey.Right => 8,
            _                => 0,
        };
        if (step == 0)
        {
            return;
        }

        SetListWidth(_listWidth + step, save: true);
        e.Handled = true;
    }

    // Keeps the picked width in its range. A width that the island cannot give stays picked for a wider island.
    private void SetListWidth(double width, bool save)
    {
        _listWidth = Math.Round(Math.Clamp(width, MinListWidth, MaxListWidth));
        ShowListWidth();
        if (save)
        {
            SaveListWidth();
        }
    }

    // A UI entry point is async void. A failed save keeps the width for this session only.
    private async void SaveListWidth()
    {
        try
        {
            _ = await CoreClient.CallAsync<Settings>(new SettingsRequest(ListWidth: (uint)_listWidth));
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
        }
    }

    // A failed save keeps the mode for this session only.
    // A UI entry point is async void. See LoadSettings.
    private async void SaveViewMode()
    {
        try
        {
            _ = await CoreClient.CallAsync<Settings>(new SettingsRequest(ViewMode: ViewMode == MailViewMode.List ? "list" : "split"));
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
        }
    }

    // =========================================================================
    // UNDO TOAST
    // =========================================================================

    // The core sends a change to Gmail 5 s after the call, and Undo must come before that. The toast closes 0.5 s
    // earlier, so a late click still has time.
    private static readonly TimeSpan UndoWindow = TimeSpan.FromSeconds(4.5);

    /// <summary>
    /// One action that Undo takes back.
    /// </summary>
    /// <param name="Text">The text of its toast.</param>
    /// <param name="Tokens">The undo tokens of the core, one for each account of the action.</param>
    /// <param name="Started">The <see cref="Stopwatch"/> time at which the action started.</param>
    /// <param name="Hold">The hold of a message that the core sends later (a send or a reaction). It can't be undone after
    /// it. Null for an action that stays undoable for the session.</param>
    private sealed record UndoStep(string Text, IReadOnlyList<ulong> Tokens, long Started, TimeSpan? Hold = null)
    {
        /// <summary>Gets the thread that the action took out of the list, which the undo shows again, or null.</summary>
        public (uint Account, long ThreadId)? Thread { get; init; }

        /// <summary>Gets the compose that the undo of a send opens again, or null.</summary>
        public ComposeState? Sent { get; init; }

        /// <summary>Gets the message and the emoji of a held reaction, so only its own chip undoes it, or null.</summary>
        public (long Id, string Emoji)? Reaction { get; init; }

        /// <summary>Gets the time left to show the toast of the action, zero or less when it is over.</summary>
        public TimeSpan Left => (Hold ?? UndoWindow) - Stopwatch.GetElapsedTime(Started);
    }

    // The newest action that can still be undone. A held message that went drops out.
    private UndoStep? LastUndo()
    {
        _ = _undoSteps.RemoveAll(step => step.Hold is not null && step.Left <= TimeSpan.Zero);
        return _undoSteps.LastOrDefault();
    }

    // Adds an action to the undo steps and shows its toast. Z, Ctrl+Z and the Undo command undo the steps from the newest
    // to the oldest at any time in the session, also after the toast. The toast of a held message stays for the whole
    // hold, and a send toast (Sent) also has the countdown ring and the divider. A held message that went only says so.
    private void OfferUndo(UndoStep step)
    {
        TimeSpan left = step.Left;
        bool over     = left <= TimeSpan.Zero;
        if (over && step.Hold is not null)
        {
            ShowToast(step.Text);
            return;
        }

        _undoSteps.Add(step);
        ShowToast(step.Text, over ? UndoWindow : left, undo: true, ring: step.Sent is not null, stays: step.Hold is not null);
    }

    private void ShowToast(string text) => ShowToast(text, UndoWindow, undo: false);

    // One toast at a time: a new one replaces the old one. It closes after 3 s, but not while the pointer or the keyboard
    // focus is on it, and always at the end of its time. One that stays closes only then.
    private void ShowToast(string text, TimeSpan left, bool undo, bool ring = false, bool stays = false)
    {
        UndoText.Text               = text;
        UndoText.Margin             = new Thickness(0, 0, undo && !ring ? 16 : 0, 0);
        UndoButton.Visibility       = Shown(undo);
        UndoCountdownBox.Visibility = Shown(ring);
        UndoDivider.Visibility      = Shown(ring);
        UndoToast.Visibility        = Visibility.Visible;
        _countdown.Stop();
        if (ring)
        {
            ShowCountdown();
            _countdown.Start();
        }

        _commands.Refresh();
        ShowToastPlace();
        AutomationProperties.SetName(UndoToast, text);
        FrameworkElementAutomationPeer.CreatePeerForElement(UndoToast)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

        _undoDeadline.Stop();
        _undoDeadline.Interval = left;
        _undoDeadline.Start();
        _toastTimer.Stop();
        if (!stays && !HasToastFocus())
        {
            _toastTimer.Start();
        }
    }

    // The core holds a sent message for the Undo Send Timer. The toast "Message Sent" stays for the whole hold, and
    // its ring runs from full to empty. A click anywhere on it undoes the send. Its account is now "Last used", as the
    // core keeps it.
    private void ShowSendToast(ComposeState state, ulong token, ulong holdMs)
    {
        _holdStarted = Stopwatch.GetTimestamp();
        _hold        = TimeSpan.FromMilliseconds(holdMs);
        _lastFrom    = AccountColors.EmailOf(state.Account);
        OfferUndo(new UndoStep("Message Sent", (ulong[])[token], _holdStarted, _hold) { Sent = state });
    }

    // The ring holds the part of the hold that is left, and the whole seconds left are in its middle.
    private void ShowCountdown()
    {
        TimeSpan left       = _hold - Stopwatch.GetElapsedTime(_holdStarted);
        double part         = _hold > TimeSpan.Zero ? Math.Clamp(left / _hold, 0, 1) : 0;
        UndoCountdown.Value = part * UndoCountdown.Maximum;
        UndoSeconds.Text    = Math.Max(0, Math.Ceiling(left.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
    }

    // Only the send toast itself undoes on a tap; a later text toast over a held send does not.
    private void OnUndoToastTapped(object sender, TappedRoutedEventArgs e)
    {
        if (UndoCountdownBox.Visibility == Visibility.Visible)
        {
            OnUndoClick(sender, e);
        }
    }

    // A send that did not go: offline it waits in the queue, and a refused one went to Drafts. No Undo.
    private void ShowSendFailed(CoreEvent failed)
    {
        string subject = string.IsNullOrEmpty(failed.Subject) ? "(no subject)" : failed.Subject;
        ShowToast(failed.Kind == "refused"
            ? $"Couldn't send “{subject}”. It's in Drafts."
            : "Not sent yet. Leaf Mail will send it when you're back online.");
    }

    // Stops the 3 s timer while the toast is in use, and starts it again for the full time after. The undo window
    // still closes the toast.
    private void HoldToast(bool held)
    {
        if (UndoToast.Visibility != Visibility.Visible || UndoCountdownBox.Visibility == Visibility.Visible)
        {
            return;
        }

        _toastTimer.Stop();
        if (!held)
        {
            _toastTimer.Start();
        }
    }

    private bool HasToastFocus() => UndoButton.FocusState != FocusState.Unfocused;

    // A toast that closes with the focus on Undo gives the focus back to the list. Z still undoes its action.
    private void HideToast()
    {
        bool hadFocus = HasToastFocus();
        _toastTimer.Stop();
        _undoDeadline.Stop();
        _countdown.Stop();
        UndoToast.Visibility = Visibility.Collapsed;
        _commands.Refresh();
        if (hadFocus)
        {
            MailList.FocusList();
        }
    }

    // Undoes the newest action, and one more action for each further click or key press that comes while it runs.
    // A UI entry point is async void. See LoadSettings.
    private async void OnUndoClick(object sender, RoutedEventArgs e)
    {
        if (++_undoClicks > 1)
        {
            return;
        }

        try
        {
            for (; _undoClicks > 0; _undoClicks--)
            {
                await UndoLastAsync();
            }
        }
        finally
        {
            _undoClicks = 0;
        }
    }

    // Tries every token of the newest action. The core sends a changed event after an undo, so the list loads again by
    // itself. A held message that went, or a change that a later action changed again, cannot be undone. When only some
    // tokens fail, the toast says that part of the action was undone. Else the toast offers the action before it.
    private async Task UndoLastAsync()
    {
        if (_undoSteps.LastOrDefault() is not { } step)
        {
            return;
        }

        _undoSteps.RemoveAt(_undoSteps.Count - 1);
        HideToast();
        var failures = new List<CoreException>();
        foreach (ulong token in step.Tokens)
        {
            try
            {
                await CoreClient.CallAsync(new UndoRequest(token));
            }
            catch (CoreException ex)
            {
                failures.Add(ex);
            }
        }

        if (failures.Count == 0)
        {
            if (step.Sent is { } sent)
            {
                await OpenUnsent(sent);
            }

            // An undone reaction leaves its chip, and an undone draft send turns its card on again.
            Reader.DraftSendUndone(step.Tokens);
            Reader.RefreshOpen();
            if (step.Thread is { } thread)
            {
                ShowUndone(thread);
            }

            if (LastUndo() is { } next)
            {
                ShowToast($"Undone. Next: {next.Text}", UndoWindow, undo: true);
            }

            return;
        }

        bool gone = failures.All(ex => ex.Kind == "gone");
        ShowToast(failures.Count == step.Tokens.Count
            ? (gone ? "Can't undo anymore." : failures[0].Message)
            : (gone ? "Undid only part of it. The rest can't be undone anymore." : $"Undid only part of it. {failures[0].Message}"));
    }

    // Shows the thread that an undo brought back: the list selects it, so J and K go on from it, and it takes the place of
    // an open thread page, such as the next thread that opened after Delete.
    private void ShowUndone((uint Account, long ThreadId) thread)
    {
        if (_settingsShown)
        {
            return;
        }

        MailList.ShowAgain(thread);
        if (!OnPage)
        {
            return;
        }

        NavEntry entry = _nav.Current with { Account = thread.Account, ThreadId = thread.ThreadId, Listed = false, FromList = true, Preview = false };
        _nav.Replace(entry);
        ShowThreadPage(entry, null);
    }

    // An undone send opens in the dock again, with the focus at the end of the body. The open compose closes first,
    // as its Close does, and that saves it. When that save fails, the undone message goes to the free place: its own
    // window, or the dock when the open compose is the window.
    private async Task OpenUnsent(ComposeState state)
    {
        if (_settingsShown && !await GoAsync(ViewEntry(LastMailView(), _scope)))
        {
            OpenPopOut(state, undone: true).Activate();
            return;
        }

        if (_popOut is { } window && !await window.Pane.CloseAsync())
        {
            Composer.Import(state, undone: true);
            Composer.FocusField();
            return;
        }

        if (!await Composer.CloseAsync())
        {
            OpenPopOut(state, undone: true).Activate();
            return;
        }

        Composer.Import(state, undone: true);
        Composer.FocusField();
    }

    // =========================================================================
    // SEARCH
    // =========================================================================

    // Only text that the user types searches. A page of the history puts its own query in the box.
    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        // A late event for text that changed since, such as after Esc cleared the box, opens nothing.
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput || !args.CheckCurrent() || sender.Text == _escapedText)
        {
            return;
        }

        _escapedText = null;

        // Typing that changes the text ends the hold on the submitted text, so the suggestions show again for it.
        if (sender.Text != _submitted)
        {
            _submitted = null;
        }

        _searchTimer.Stop();
        _searchTimer.Start();
        ShowSuggestions();
    }

    // Each row of the suggestions gets the AutomationId SearchSuggestion_<n> on its container. The list is a part of
    // the template of the box, in its popup. The box is collapsed at the start, so the template is there only once
    // the box shows. A popup does not take the theme of the page that holds it, so the list gets it here.
    private void PrepareSuggestionList()
    {
        if (_suggestionList is null && TemplatePart(SearchBox, "SuggestionsPopup") is Popup { Child: FrameworkElement child } && TemplatePart(child, "SuggestionsList") is ListViewBase list)
        {
            _suggestionList                = child;
            list.ContainerContentChanging += (_, args) => AutomationProperties.SetAutomationId(args.ItemContainer, $"SearchSuggestion_{args.ItemIndex}");
        }

        if (_suggestionList is not null)
        {
            _suggestionList.RequestedTheme = RootGrid.ActualTheme;
        }
    }

    // Finds an element of a template by its name.
    private static FrameworkElement? TemplatePart(DependencyObject root, string name)
    {
        if (root is FrameworkElement element && element.Name == name)
        {
            return element;
        }

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (TemplatePart(VisualTreeHelper.GetChild(root, i), name) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    // An empty box shows Spark's tips when the user puts the focus in it: a click or Tab. A focus that the app
    // sets, such as at the start, shows no tips.
    private void OnSearchGotFocus(object sender, RoutedEventArgs e)
    {
        if (SearchBox.Text.Length == 0 && e.OriginalSource is Control { FocusState: FocusState.Pointer or FocusState.Keyboard })
        {
            ShowSuggestions();
        }
    }

    // A click on a suggestion, or Enter on one, gives it as the chosen suggestion. Else Enter searches the text.
    // A contacts search that is still running does not open the list again, and nor does a late change event of
    // the text that was submitted.
    private void OnSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        _searchTimer.Stop();
        _suggestCall++;
        // An empty box keeps its tips: Enter in it holds nothing.
        _submitted                     = SearchBox.Text.Length > 0 ? SearchBox.Text : null;
        SearchBox.IsSuggestionListOpen = false;
        if (args.ChosenSuggestion is SearchSuggestion chosen)
        {
            PickSuggestion(chosen);
            return;
        }

        Search(args.QueryText.Trim());
    }

    // The pick puts its keyword in the box, with the caret at the end. A full keyword, such as "is: Unread", runs the
    // search at once. Else the focus stays in the box for the value.
    private void PickSuggestion(SearchSuggestion chosen)
    {
        SearchBox.Text = chosen.Insert;
        _ = SearchBox.Focus(FocusState.Programmatic);
        if (SearchBox.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is TextBox box)
        {
            box.SelectionStart = box.Text.Length;
        }

        if (chosen.Runs)
        {
            _submitted                     = chosen.Insert;
            SearchBox.IsSuggestionListOpen = false;
            Search(chosen.Insert.Trim());
            return;
        }

        ShowSuggestions();
    }

    // The suggestions for the text of the box: the tips, the keys, the values, and the contacts after from:, to: and
    // cc: (the contacts search of the account filter). A UI entry point is async void. A failed contacts search shows
    // the other suggestions.
    private async void ShowSuggestions()
    {
        int call    = ++_suggestCall;
        string text = SearchBox.Text;
        List<SearchSuggestion> list = [];
        if (SearchSuggestions.ContactQuery(text, out string head, out string value))
        {
            try
            {
                List<ContactMatch>? matches = await CoreClient.CallAsync<List<ContactMatch>>(new ContactsSearchRequest(_scope, value));
                list.AddRange((matches ?? []).Take(6).Select(match => match.Name.Length > 0
                    ? new SearchSuggestion(match.Name, match.Email, head + match.Email, true)
                    : new SearchSuggestion(match.Email, "", head + match.Email, true)));
            }
            catch (CoreException ex)
            {
                AppLog.Error(ex, handled: true);
            }

            // The user typed on during the call.
            if (call != _suggestCall)
            {
                return;
            }
        }
        else
        {
            list.AddRange(SearchSuggestions.For(text, _labelItems.Select(LabelName).ToList()));
        }

        // The box opens its list when the items change, so the text that was submitted keeps the old items.
        if (text == _submitted)
        {
            SearchBox.IsSuggestionListOpen = false;
            return;
        }

        // The box raises TextChanged late, so typing then a quick Esc that left the box must not open the list.
        bool inBox = SearchBox.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focused && InputMode.IsInside(focused, SearchBox);
        PrepareSuggestionList();
        SearchBox.ItemsSource          = list;
        SearchBox.IsSuggestionListOpen = inBox && list.Count > 0;
    }

    // Escape in the search box, in three steps: it closes the suggestions (and drops a contact lookup that still
    // runs), else it clears the text and stays in the box, else it leaves the box for what shows: the reader on a
    // thread page, else the selected row or the list, else the nav pane. It runs before the box, so the box never
    // takes the key for itself. A UI entry point is async void.
    private async void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape)
        {
            return;
        }

        e.Handled = true;
        _searchTimer.Stop();
        _escapedText = SearchBox.Text;
        if (SearchBox.IsSuggestionListOpen)
        {
            _suggestCall++;
            SearchBox.IsSuggestionListOpen = false;
            return;
        }

        if (SearchBox.Text.Length > 0)
        {
            // The box opens its list again for its old items when the text changes, so the items go first.
            _suggestCall++;
            SearchBox.ItemsSource = null;
            SearchBox.Text        = "";
            _escapedText          = "";
            return;
        }

        // An empty box goes back to the list before the search, then leaves when that page shows: the reader of a
        // thread page (straight away, or when its conversation shows), else the selected row or the list, else the nav
        // pane.
        if (_nav.Current.Kind == NavKind.Search)
        {
            await GoAsync(null, move: -1);
        }

        if (OnPage && Reader.FocusConversation())
        {
            return;
        }

        if (MailArea.Visibility != Visibility.Visible || !MailList.FocusSelectedOrList())
        {
            _ = InputMode.Focus(Nav);
        }
    }

    // Puts the query in the search box and runs it, as the "Search Emails from" row of the contact card does.
    private void SearchFor(string query)
    {
        SearchBox.Text = query;
        Search(query);
    }

    // The first letters of a search make a Search page. More letters change its query in place. An empty box goes
    // back to the page before the search. A search from Settings shows its results in the last mail view.
    private void Search(string query)
    {
        NavEntry current = _nav.Current;
        if (current.Kind == NavKind.Search)
        {
            if (query.Length == 0)
            {
                _ = GoAsync(null, move: -1);
                return;
            }

            _nav.Replace(new NavEntry(NavKind.Search, current.View, current.Scope, query, null, null, null));
            MailList.Search(query);
            return;
        }

        if (query.Length > 0)
        {
            _ = GoAsync(new NavEntry(NavKind.Search, current.View == "settings" ? LastMailView() : current.View, _scope, query, null, null, null));
        }
    }

    // The kind is reply (R or the Reply button), reply_all (Shift+R) or forward (F). The answer is for the newest
    // message of the open conversation. See OpenCompose.
    private void RequestReply(string kind) => Reader.Reply(kind);

    // =========================================================================
    // COMPOSE DOCK
    // =========================================================================

    // One compose at a time: the open draft closes first, in the dock or in its window, as its Close does. Close
    // saves it without a question. When that save fails, or a send of it runs, the new draft does not open and the
    // open draft gets the focus. Then the draft opens in the dock. The kind "draft" opens the saved draft of a row of
    // Drafts; when a pane shows that draft already, it only gets the focus. While a dialog shows, nothing opens.
    // A UI entry point is async void. See LoadSettings.
    private async void OpenCompose(string kind, long? id, uint account, string? draftId = null, string? to = null)
    {
        if (HasOpenDialog())
        {
            _ = VisualTreeHelper.GetOpenPopupsForXamlRoot(RootGrid.XamlRoot).Select(popup => popup.Child).OfType<ContentDialog>().First().Focus(FocusState.Programmatic);
            return;
        }

        if (draftId is not null && Drafts().FirstOrDefault(pane => pane.IsOpen && pane.DraftId == draftId) is { } shown)
        {
            if (shown == Composer)
            {
                shown.Restore();
            }
            else
            {
                _popOut?.Activate();
                shown.FocusField();
            }

            return;
        }

        // The dock is in the mail area, so Settings gives way to the last mail view first, as the tray New email asks.
        if (_settingsShown && !await GoAsync(ViewEntry(LastMailView(), _scope)))
        {
            return;
        }

        if (_popOut is { } window)
        {
            window.Activate();
            if (!await window.Pane.CloseAsync())
            {
                return;
            }
        }

        if (!await Composer.CloseAsync())
        {
            return;
        }

        if (kind == "draft" && id is long row)
        {
            Composer.OpenDraft(account, row);
        }
        else
        {
            Composer.Open(kind, id, account, to);
        }
    }

    // The dock shows while its pane is open. It never covers the top bar: 600 high, or less to stay 16 under it. In
    // the split view it stays in the reader column: 560 wide, or the column less 32. There it stays 120 under the top
    // bar, so the subject and the sender of the first message stay in view. A column narrower than 392 gives the
    // width of the area less 32, as in list mode. Minimized: the 320 x 40 strip. UI Automation names it by the kind
    // of the draft.
    private void ShowDock()
    {
        ComposeDock.Visibility = Shown(Composer.IsOpen);
        Reader.ShowDraftStates();
        AutomationProperties.SetName(ComposeDock, Composer.Title);
        double reader = ReaderColumn.Visibility == Visibility.Visible ? ReaderColumn.ActualWidth - 32 : 0;
        bool split    = reader >= 360;
        double width  = Math.Min(560, split ? reader : MailArea.ActualWidth - 32);
        double height = Math.Min(600, MailArea.ActualHeight - MailArea.RowDefinitions[0].ActualHeight - (split ? 136 : 32));
        ComposeDock.Width  = Composer.IsMinimized ? 320 : Math.Max(0, width);
        ComposeDock.Height = Composer.IsMinimized ? 40 : Math.Max(0, height);
        // ShowDock runs from SizeChanged, inside the layout pass: the toast measures itself after it.
        _ = XamlHost.Dispatcher.TryEnqueue(DispatcherQueuePriority.Low, ShowToastPlace);
#if EnableTestHooks
        ShowDockBorder();
#endif
    }

#if EnableTestHooks
    // Test hook: the item status of the dock names the theme brush of its border, so a UI test can check it.
    private void ShowDockBorder()
    {
        string[] themes = ComposeDock.ActualTheme == ElementTheme.Light ? ["Light"] : ["Dark", "Default"];
        string name     = "";
        foreach (string key in (string[])["SurfaceStrokeColorDefaultBrush", "SurfaceStrokeColorFlyoutBrush"])
        {
            if (name.Length == 0
                && themes.Select(theme => ThemeResource(Application.Current.Resources, theme, key)).FirstOrDefault(found => found is not null) is SolidColorBrush brush
                && ComposeDock.BorderBrush is SolidColorBrush border
                && brush.Color == border.Color)
            {
                name = key;
            }
        }

        AutomationProperties.SetItemStatus(ComposeDock, "Border " + name);
    }

    // A resource of a theme dictionary of the dictionary or of its merged dictionaries, or null.
    private static object? ThemeResource(ResourceDictionary dictionary, string theme, string key)
    {
        if (dictionary.ThemeDictionaries.TryGetValue(theme, out object? themed) && themed is ResourceDictionary resources && resources.TryGetValue(key, out object? value))
        {
            return value;
        }

        return dictionary.MergedDictionaries.Select(merged => ThemeResource(merged, theme, key)).FirstOrDefault(found => found is not null);
    }
#endif

    // The undo toast is in the middle of the bottom. With the dock open it goes to the middle of the free part at the
    // left of the dock. When it does not fit there, it shows over the dock.
    private void ShowToastPlace()
    {
        double free = MailArea.ActualWidth - ComposeDock.Width - 32;
        UndoToast.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        double toast = UndoToast.DesiredSize.Width - UndoToast.Margin.Left;
        bool beside  = Composer.IsOpen && toast + 32 <= free;
        UndoToast.HorizontalAlignment = beside ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        UndoToast.Margin              = new Thickness(beside ? (free - toast) / 2 : 0, 0, 0, 20);
    }

    // Moves the draft of the dock into its own window: the draft is saved, a new pane there takes the state, then the
    // dock closes. After a failed save the text moves too, and the new pane tries again.
    // A UI entry point is async void. See LoadSettings.
    private async void PopOut()
    {
        _ = await Composer.SaveAsync();
        if (!Composer.IsOpen || Composer.IsBusy || _popOut is not null)
        {
            return;
        }

        OpenPopOut(Composer.Export());
        Composer.Close();
    }

    // The draft in its own window, with the state of a pane.
    private ComposeWindow OpenPopOut(ComposeState state, bool undone = false)
    {
        var window = new ComposeWindow(state, RootGrid, undone);
        _popOut    = window;
        window.Closed                     += () => _popOut = _popOut == window ? null : _popOut;
        window.Pane.SignInAgainRequested  += SignInAgain;
        window.Pane.Sent                  += ShowSendToast;
        return window;
    }

    /// <summary>
    /// Saves the open drafts at once, for the end of the Windows session. All saves together wait at most
    /// DraftSaveBound.
    /// </summary>
    internal void SaveDraftsNow()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (ComposePane draft in Drafts())
        {
            TimeSpan left = DraftSaveBound - clock.Elapsed;
            if (left > TimeSpan.Zero)
            {
                draft.SaveNow(left);
            }
        }
    }

    // The pane of the dock and the pane of the pop-out window.
    private ComposePane[] Drafts() => _popOut is { } window ? [Composer, window.Pane] : [Composer];

    // A view that the user picks is a new page. A page of the history selects its item itself.
    private void OnNavSelectionChanged(Muxc.NavigationView sender, Muxc.NavigationViewSelectionChangedEventArgs args)
    {
        if (!_restoring && args.SelectedItemContainer?.Tag is string view && !NavItems.IsAccount(view, out _))
        {
            _ = GoAsync(ViewEntry(view, _scope));
        }
    }

    // =========================================================================
    // PAGE HISTORY
    // =========================================================================

    // A thread page shows: a thread, or the error of a thread that is gone.
    private bool OnPage => _pageRow is not null || _pageGone;

    private static NavEntry SmartEntry() => ViewEntry(NavItems.Smart, null);

    private static NavEntry ViewEntry(string view, uint? scope) => new(NavKind.View, view, scope, null, null, null, null);

    // A thread from the list keeps the view, the search and the bundle that it came from.
    private NavEntry ThreadEntry(SummaryItem row) =>
        new(NavKind.Thread, _nav.Current.View, _scope, _nav.Current.Query, _nav.Current.Section, row.Summary.Account, row.ThreadId) { FromList = true, Preview = row.IsNewSender };

    private string LastMailView() => _lastView is Muxc.NavigationViewItem { Tag: string tag } && NavEntries().Contains(_lastView) ? tag : NavItems.Smart;

    // The items of the pane, with the label items that the closed pane leaves out.
    private IEnumerable<object> NavEntries() =>
        Nav.MenuItems.Concat(Nav.FooterMenuItems).Concat(_labelItems.Where(item => !Nav.MenuItems.Contains(item)));

    // Makes a page current: a new page (move 0, entry), Back (-1) or Forward (1). The dock keeps its draft. The list
    // keeps its place in the page that it leaves, and Back and Forward show that place
    // again. Back skips a thread page whose thread left its list. The row is the row of a thread page, when the list
    // has it. Returns false when nothing changed.
    private async Task<bool> GoAsync(NavEntry? entry, int move = 0, SummaryItem? row = null)
    {
        if (move == 0 && (entry is null || entry.Equals(_nav.Current)))
        {
            return entry is not null;
        }

        if ((move < 0 && !_nav.CanGoBack) || (move > 0 && !_nav.CanGoForward))
        {
            return false;
        }

        NavEntry left = _nav.Current;
        if (left.Kind != NavKind.Thread && MailArea.Visibility == Visibility.Visible)
        {
            (left.Offset, left.Row, left.Bundle) = MailList.Place;
        }

        NavEntry? next = move switch
        {
            0 => _nav.Push(entry!) ? entry : null,
            < 0 => _nav.Back(),
            _ => _nav.Forward(),
        };
        if (next is null)
        {
            return false;
        }

        // A thread that left its list, such as after Done from a notification, is gone from the history.
        while (move < 0 && next is { Kind: NavKind.Thread, Listed: true } && _nav.CanGoBack && !await IsInListAsync(next))
        {
            NavEntry gone = next;
            next          = _nav.Back()!;
            _nav.Forget(other => other.Equals(gone));
        }

        // Back from a thread page puts the focus on the row of its thread, also after J and K moved the page. Back
        // from a bundle page puts it on the bundle row.
        if (move < 0 && next.Kind != NavKind.Thread && left is { Kind: NavKind.Thread, Account: uint account, ThreadId: long thread })
        {
            (next.Row, next.Bundle) = ((account, thread), null);
        }
        else if (move < 0 && next.Kind != NavKind.Thread && left is { Kind: NavKind.Bundle, Section: string section })
        {
            (next.Row, next.Bundle) = (null, section);
        }

        Show(next, restore: move != 0, row);
        return true;
    }

    // True when the list of a thread page still has its thread. A failed call counts as true, so the page stays.
    private static async Task<bool> IsInListAsync(NavEntry entry)
    {
        try
        {
            ListReply? reply = await MailListView.FetchAsync(entry.View, entry.Query ?? "", entry.Scope);
            return reply?.Items.Any(summary => summary.Account == entry.Account && summary.ThreadId == entry.ThreadId) == true;
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
            return true;
        }
    }

    // Shows a page: its account scope, its sidebar item, Settings or its list and query, and the thread of a thread
    // page. A list page that comes back from the history shows its old place.
    private void Show(NavEntry entry, bool restore, SummaryItem? row)
    {
        _restoring = true;
        try
        {
            if (entry.Scope != _scope)
            {
                _scope = entry.Scope;
                MarkScope();
                MailList.ShowScope(_scope);
                RequestLabels();
            }

            // New Senders has no item: it belongs to the Smart Inbox.
            string item = entry.View == NavItems.NewSenders ? NavItems.Smart : entry.View;
            _paneKeep   = item;
            ShowPaneSections();
            if (NavEntries().FirstOrDefault(candidate => candidate is Muxc.NavigationViewItem { Tag: string tag } && tag == item) is { } selected)
            {
                Nav.SelectedItem = selected;
            }

            // Settings can change what the list shows, such as the Gatekeeper, so the list loads again after it.
            bool fromSettings       = _settingsShown;
            bool settings           = entry.View == "settings";
            _settingsShown          = settings;
            SettingsArea.Visibility = Shown(settings);
            MailArea.Visibility     = Shown(!settings && _viewModeKnown);
            ShowTitle();
            string query            = entry.Query ?? "";
            _searchTimer.Stop();
            if (SearchBox.Text != query)
            {
                SearchBox.Text = query;
            }

            if (settings)
            {
                ShowThreadPage(null, null);
                SettingsArea.Load();
                return;
            }

            _lastView = Nav.SelectedItem;
            if (MailList.View != entry.View || fromSettings)
            {
                MailList.ShowView(entry.View);
            }

            MailList.Search(query);
            MailList.ShowSection(entry.Section);
            ShowThreadPage(entry.Kind == NavKind.Thread ? entry : null, row);
            if (restore && entry.Kind != NavKind.Thread && entry.Offset is double offset)
            {
                MailList.RestorePlace(offset, entry.Row, entry.Bundle);
            }
        }
        finally
        {
            _restoring = false;
        }
    }

    // Shows the thread of a page, or leaves the thread page for null. A thread that the list does not have, such as
    // one of a notification, comes from the core by its ID. A thread that is gone goes back a page.
    // A UI entry point is async void. See LoadSettings.
    private async void ShowThreadPage(NavEntry? entry, SummaryItem? row)
    {
        int call = ++_pageCall;
        if (entry is not { Account: uint account, ThreadId: long thread })
        {
            LeaveThreadPage();
            return;
        }

        // The page of this thread shows already.
        if (_pageRow?.ThreadKey == (account, thread))
        {
            return;
        }

        // A preview and the normal view of the same thread are different rows: after Accept the page does not follow
        // the row of New Senders.
        entry.Listed |= MailList.IsCurrent && MailList.FindRow((account, thread)) is { } listed && (row is null || listed.IsNewSender == row.IsNewSender);
        row ??= MailList.FindRow((account, thread)) ?? await FindThreadAsync(account, thread, entry.Preview);
        if (call != _pageCall || !entry.Equals(_nav.Current))
        {
            AppLog.Note($"ShowThreadPage account {account} thread {thread} dropped: call {call} of {_pageCall}, current {entry.Equals(_nav.Current)}");
            return;
        }

        // A thread that is gone keeps its page, with the error in the reader. Back leaves it.
        if (row is null)
        {
            _pageRow  = null;
            _pageGone = true;
            AutomationProperties.SetAutomationId(ReaderArea, "Page.Thread");
            ReaderEmpty.Visibility = Visibility.Collapsed;
            ShowLayout();
            Reader.ShowMissing("This conversation is gone.");
            ShowThreadActions(null);
            return;
        }

        _pageRow  = row;
        _pageGone = false;
        AutomationProperties.SetAutomationId(ReaderArea, "Page.Thread");
        ReaderEmpty.Visibility = Visibility.Collapsed;
        ShowLayout();
        if (_openRow?.ThreadKey != row.ThreadKey)
        {
            Reader.Show(row);
        }

        // The focus goes into the page, so it is not left on a hidden row or on the title bar.
        if (!HasFocusIn(ReaderArea))
        {
            Reader.FocusConversation();
        }

        ShowThreadActions(row);
    }

    // The list, its title and its scope show again. The split view shows its open thread in the reader again.
    private void LeaveThreadPage()
    {
        if (!OnPage)
        {
            return;
        }

        _pageRow  = null;
        _pageGone = false;
        AutomationProperties.SetAutomationId(ReaderArea, "");
        ShowLayout();
        SummaryItem? open      = ViewMode == MailViewMode.Split ? MailList.OpenThreadRow : null;
        ReaderEmpty.Visibility = Shown(open is null);
        if (open is null || open.ThreadKey != _openRow?.ThreadKey)
        {
            Reader.Show(open);
        }

        ShowThreadActions(open);
    }

    // The row of a thread by its ID: from the Smart Inbox of its account, else from the newest message of the thread.
    // A preview looks in New Senders first, so it stays a preview and nothing is marked read. Null when the thread is
    // gone.
    private static async Task<SummaryItem?> FindThreadAsync(uint account, long thread, bool preview = false)
    {
        try
        {
            if (preview && (await CoreClient.CallAsync<ListReply>(new ListRequest(NavItems.NewSenders, account)))?.Items.FirstOrDefault(summary => summary.ThreadId == thread) is { } sender)
            {
                return new SummaryItem(sender, NavItems.NewSenders);
            }

            ListReply? list = await CoreClient.CallAsync<ListReply>(new ListRequest(NavItems.Smart, account));
            if (list?.Items.FirstOrDefault(summary => summary.ThreadId == thread) is { } found)
            {
                return new SummaryItem(found, NavItems.Smart);
            }

            ThreadReply? reply = await CoreClient.CallAsync<ThreadReply>(new ThreadRequest(account, thread, null));
            if (reply is not { Messages.Count: > 0 })
            {
                return null;
            }

            ThreadMessage last = reply.Messages[^1];
            return new SummaryItem(new Summary(last.Id, thread, last.FromName, last.FromAddress, last.Subject, last.Snippet, last.Date, false, false, false, "",
                null, null, last.Attachments.Count > 0, (uint)reply.Messages.Count, true, account), NavItems.Smart);
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
            return null;
        }
    }

    // A load of the list makes new rows. A thread page takes the new row of its thread, so its actions show the new
    // state, such as Pinned. When an action takes the thread out of the list of the page, such as Done, Delete or
    // Snooze, the next thread opens in the place of the page (see KeepPageNext), else the page goes back.
    private void ShowRowsOfPage()
    {
        if (_pageRow is { } page && _nav.Current is { Kind: NavKind.Thread } current && MailList.IsCurrent)
        {
            if (MailList.FindRow(page.ThreadKey) is { } fresh && fresh.IsNewSender == page.IsNewSender)
            {
                _pageRow       = fresh;
                current.Listed = true;
            }
            else if (current.Listed)
            {
                // Once only: Keep writing in the dialog keeps the page.
                current.Listed = false;
                if (_pageNext is { } next && next.Page == page.ThreadKey && MailList.FindRow(next.Next.ThreadKey) is { } nextRow)
                {
                    _pageNext      = null;
                    NavEntry entry = ThreadEntry(nextRow);
                    _nav.Replace(entry);
                    ShowThreadPage(entry, nextRow);
                }
                else
                {
                    _ = GoAsync(null, move: -1);
                }

                return;
            }
        }

        // The load after the action did not take the thread away, such as after Pin, a failed action or a page that
        // the user left. A later sync never opens the kept row.
        if (_pageNext is { After: int after } && MailList.ShownLoad > after)
        {
            _pageNext = null;
        }

        ShowThreadActions(_pageRow ?? _openRow);
    }

    // An action on the thread of a page from a list keeps the row under it (else above it), found before the list
    // loads again. When the action takes the thread out of the list, that row opens in the place of the page, as in
    // Spark. A page from a notification goes back.
    private void KeepPageNext(IReadOnlyList<SummaryItem> rows) =>
        _pageNext = _pageRow is { } page && _nav.Current is { Kind: NavKind.Thread, FromList: true } && rows.Any(row => row.ThreadKey == page.ThreadKey)
            && MailList.NextRowAfter(page, rows) is { } next ? (page.ThreadKey, next, null) : null;

    // J and K on a thread page open the next and the previous thread in the place of the page.
    private void StepPage(int step)
    {
        SummaryItem? page = _pageRow;
        MailList.Step(step);
        if (MailList.SelectedRow is not { } row || row.ThreadKey == page?.ThreadKey)
        {
            return;
        }

        NavEntry entry = ThreadEntry(row);
        _nav.Replace(entry);
        ShowThreadPage(entry, row);
    }

    // The back and forward buttons of the mouse, also over a text field.
    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        PointerPointProperties point = e.GetCurrentPoint(RootGrid).Properties;
        string? command = point.IsXButton1Pressed ? "back" : point.IsXButton2Pressed ? "forward" : null;
        if (command is null)
        {
            return;
        }

        e.Handled       = true;
        _xButtonHandled = true;
        RunAppCommand(command);
    }

    private void RunAppCommand(string command)
    {
        if (!_mailShown || Body.Content is not null || HasOpenDialog())
        {
            return;
        }

        switch (command)
        {
            case "back":
                _ = GoAsync(null, move: -1);
                break;
            case "forward":
                _ = GoAsync(null, move: 1);
                break;
            case "refresh":
                SyncNow();
                break;
        }
    }

    // F5, Ctrl+R and the refresh key. A failed call shows in the error line of the list. Test runs record each call
    // in sync-now.txt.
    // A UI entry point is async void. See LoadSettings.
    private static async void SyncNow()
    {
        TestHooks.Record("sync-now.txt", "sync_now", append: true);
        try
        {
            await CoreClient.CallAsync(new SyncNowRequest());
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
        }
    }

    // New Senders shows only while the Gatekeeper is on, and the view mode is the one of the last session. A failed
    // read keeps New Senders hidden and the split view.
    // A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    private async void LoadSettings()
    {
        try
        {
            Settings? settings = await CoreClient.CallAsync<Settings>(new SettingsRequest());
            _commandUse        = settings?.CommandUse is { } uses ? new(uses) : [];
            ReactionPicker.Load(settings?.ReactionCounts);
            CacheFrom(settings);
            _gatekeeper        = settings?.Gatekeeper == true;
            _listWidth         = Math.Clamp(settings?.ListWidth ?? MinListWidth, MinListWidth, MaxListWidth);
            ShowViewMode(settings?.ViewMode == "list" ? MailViewMode.List : MailViewMode.Split);
            ShowListWidth();
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
        }
        finally
        {
            _viewModeKnown      = true;
            MailArea.Visibility = Shown(!_settingsShown);
        }
    }

    /// <summary>
    /// Adds demo mail through the core, as a sync does. Only test runs call it, through the test command
    /// <c>--new-mail</c>.
    /// </summary>
    /// <param name="count">The number of new messages.</param>
    /// <param name="code">True for one new message with a one-time code in place of the others.</param>
    /// <param name="age">How long ago the new mail was sent.</param>
    /// <param name="newSenders">True to leave the senders of new threads new, for the Gatekeeper strip.</param>
    /// <param name="kind">One new message of this shape in place of the others, such as <c>preheader</c>, or null.</param>
#if EnableTestHooks
    /// <summary>
    /// Test hook: adds an element whose every layout changes its own width, so XAML raises a layout cycle.
    /// </summary>
    internal void BreakLayout()
    {
        var loop = new Border { Width = 10, Height = 10, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        loop.LayoutUpdated += (_, _) => loop.Width = loop.Width == 10 ? 20 : 10;
        Grid.SetRowSpan(loop, 2);
        RootGrid.Children.Add(loop);
    }
#endif

    // A UI entry point is async void. See LoadSettings.
    internal static async void AddDemoMail(uint count = 1, bool code = false, TimeSpan age = default, bool newSenders = false, string? kind = null, bool launch = false)
    {
        try
        {
            await CoreClient.CallAsync(new DebugNewMailRequest((TestHooks.Clock - age)?.ToUnixTimeSeconds(), count, code, newSenders, kind, launch));
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
        }
    }

#if EnableTestHooks
    /// <summary>
    /// Marks a thread read through the core, as a sync does after the user read it in another client. Only test runs
    /// call it, through the test command <c>--read-elsewhere</c>.
    /// </summary>
    /// <param name="account">The account number.</param>
    /// <param name="thread">The Gmail thread ID.</param>
    // A UI entry point is async void. See LoadSettings.
    internal static async void ReadElsewhere(uint account, long thread)
    {
        try
        {
            await CoreClient.CallAsync(new DebugReadElsewhereRequest(account, thread));
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
        }
    }
#endif

    // Asks for one load of the labels at low priority, so a burst of changed events causes one load.
    private void RequestLabels()
    {
        if (_labelsQueued)
        {
            return;
        }

        _labelsQueued = true;
        _ = XamlHost.Dispatcher.TryEnqueue(DispatcherQueuePriority.Low, LoadLabels);
    }

    // A UI entry point is async void. See LoadSettings. Only the newest call shows its labels.
    private async void LoadLabels()
    {
        _labelsQueued = false;
        int call      = ++_labelsCall;
        LabelsReply? reply;
        try
        {
            reply = await CoreClient.CallAsync<LabelsReply>(new LabelsRequest(_scope));
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
            return;
        }

        if (call == _labelsCall)
        {
            ShowLabels([.. (reply?.Labels ?? []).Select(label => label.Name)]);
        }
    }

    // Changes the label items in place, so the selected label stays selected. The core sorts the names, so the kept
    // items are already in order. When the selected label goes, the Smart Inbox shows. No labels hide the header.
    private void ShowLabels(List<string> names)
    {
        foreach (Muxc.NavigationViewItem gone in _labelItems.Where(item => !names.Contains(LabelName(item))).ToList())
        {
            if (ReferenceEquals(Nav.SelectedItem, gone))
            {
                Nav.SelectedItem = Nav.MenuItems[0];
            }

            _ = Nav.MenuItems.Remove(gone);
            _ = _labelItems.Remove(gone);
        }

        for (int i = 0; i < names.Count; i++)
        {
            if (i < _labelItems.Count && LabelName(_labelItems[i]) == names[i])
            {
                continue;
            }

            _labelItems.Insert(i, NewNavItem(NavItems.For(NavItems.LabelPrefix + names[i])));
        }

        ShowPaneSections();
    }

    // The rail shows only the views, as Spark does. The Accounts and Labels sections show while the pane is open, and
    // the account button of the rail shows while it is closed. Accounts show with more than one account.
    private void ShowPaneSections()
    {
        bool open                  = Nav.IsPaneOpen;
        bool accounts              = _accountItems.Count > 0;
        _labelsHeader.Visibility   = Shown(open && _labelItems.Count > 0);
        _accountsHeader.Visibility = Shown(open && accounts);
        AccountMenuItem.Visibility = Shown(!open && accounts);
        ShowSection(_accountsHeader, _accountItems, open);
        ShowSection(_labelsHeader, _labelItems, open);
    }

    // The items of a section are in the menu, in order after their header, while the pane is open. A closed pane has
    // none of them, not even collapsed ones (many zero-size items in the rail are the suspect of a layout freeze),
    // except the label item of the view that shows, collapsed, so it stays selected.
    private void ShowSection(object header, List<Muxc.NavigationViewItem> items, bool open)
    {
        int at = Nav.MenuItems.IndexOf(header) + 1;
        foreach (Muxc.NavigationViewItem item in items)
        {
            bool keep       = open || (item.Tag is string tag && tag == _paneKeep);
            int index       = Nav.MenuItems.IndexOf(item);
            item.Visibility = Shown(open);
            if (!keep)
            {
                if (index >= 0)
                {
                    Nav.MenuItems.RemoveAt(index);
                }

                continue;
            }

            if (index < 0)
            {
                Nav.MenuItems.Insert(at, item);
                index = at;
            }

            at = index + 1;
        }
    }



    // The Accounts section shows with more than one account: All accounts, then one item per account with its avatar.
    // The items do not take the selection, so the view stays selected. The filter shows in semibold. An item without
    // an icon shows its content from the left edge, so the avatar also shows in the compact pane.
    private void ShowAccountItems(List<Account> accounts)
    {
        foreach (Muxc.NavigationViewItem item in _accountItems)
        {
            _ = Nav.MenuItems.Remove(item);
        }

        _accountItems.Clear();
        AccountMenu.Items.Clear();
        if (accounts.Count < 2)
        {
            ShowPaneSections();
            return;
        }

        _accountItems.Add(NewAccountItem("NavAccountAll", "All accounts", NavItems.AccountPrefix + "all", new FontIcon { Glyph = "\uE716" }));
        AccountMenu.Items.Add(NewAccountMenuItem("AccountMenu_All", "All accounts", null, new FontIcon { Glyph = "\uE716" }));
        foreach (Account account in accounts)
        {
            Muxc.NavigationViewItem item = NewAccountItem("NavAccount_" + account.Number, account.Email, NavItems.AccountPrefix + account.Number, null);
            item.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing     = 12,
                Margin      = new Thickness(-4, 0, 0, 0),
                Children    =
                {
                    AccountColors.Avatar(AccountColors.BrushFor(account.Number), account.Email, 28, account.Photo, reconnect: account.NeedsReconnect),
                    new TextBlock { Text = account.Email, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                },
            };
            _accountItems.Add(item);
            ToggleMenuFlyoutItem menuItem = NewAccountMenuItem("AccountMenu_" + account.Number, account.Email, account.Number, null);
            AccountColors.SetMenuIcon(menuItem, account);
            AccountMenu.Items.Add(menuItem);
        }

        ShowPaneSections();
        MarkScope();
    }

    // An item of the account menu. The check marks the filter. A menu item takes only an icon, so the avatar of an
    // account is a ring of its color.
    private ToggleMenuFlyoutItem NewAccountMenuItem(string automationId, string text, uint? account, IconElement? icon)
    {
        var item = new ToggleMenuFlyoutItem { Text = text, Tag = account, Icon = icon };
        AutomationProperties.SetAutomationId(item, automationId);
        item.Click += (_, _) => ShowScope(account);
        return item;
    }

    private static Muxc.NavigationViewItem NewAccountItem(string automationId, string text, string tag, IconElement? icon)
    {
        var item = new Muxc.NavigationViewItem { Content = text, Tag = tag, Icon = icon, SelectsOnInvoked = false };
        AutomationProperties.SetAutomationId(item, automationId);
        AutomationProperties.SetName(item, text);
        ToolTipService.SetToolTip(item, text);
        return item;
    }

    // Marks the account filter in the pane, and names it under the page title over the list.
    private void MarkScope()
    {
        foreach (Muxc.NavigationViewItem item in _accountItems)
        {
            bool active     = NavItems.IsAccount((string)item.Tag, out uint? account) && account == _scope;
            item.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            AutomationProperties.SetItemStatus(item, active ? "Selected filter" : "");
        }

        foreach (ToggleMenuFlyoutItem item in AccountMenu.Items.OfType<ToggleMenuFlyoutItem>())
        {
            item.IsChecked = (uint?)item.Tag == _scope;
        }

        // The account button of the rail shows the avatar of the filter account, as Spark does, else the accounts icon.
        if (AccountColors.Accounts.FirstOrDefault(account => account.Number == _scope) is { } shown)
        {
            AccountMenuItem.Icon    = null;
            AccountMenuItem.Content = new Border
            {
                Margin = new Thickness(-4, 0, 0, 0),
                Child  = AccountColors.Avatar(AccountColors.BrushFor(shown.Number), shown.Email, 28, shown.Photo, reconnect: shown.NeedsReconnect),
            };
        }
        else
        {
            AccountMenuItem.Icon    = new FontIcon { Glyph = "\uE77B" };
            AccountMenuItem.Content = "Accounts";
        }

        _scopeText = _scope is uint scope ? AccountColors.EmailOf(scope)
            : AccountColors.Accounts.Count == 1 ? AccountColors.Accounts[0].Email
            : "All accounts";
        ShowTitle();
    }

    // The top of the list names the page: the list title and the scope under it. A group page (a bundle or New
    // Senders) shows Back left of the title. Settings has its own heading, and a thread page shows its subject.
    private void ShowTitle()
    {
        bool group = _nav.CanGoBack && (_nav.Current.Kind == NavKind.Bundle || _nav.Current.View == NavItems.NewSenders);
        string view = _nav.Current.View;
        AppLog.Page = $"{_nav.Current.Kind}:{(view.StartsWith(NavItems.LabelPrefix, StringComparison.Ordinal) ? "label" : view.StartsWith(NavItems.AccountPrefix, StringComparison.Ordinal) ? "account" : view)}";
        MailList.SetTitle(_listTitle, _listGlyph, _scopeText, group);
    }

    // An account item filters the mail and the labels. From Settings, the last mail view shows again.
    private void OnNavItemInvoked(Muxc.NavigationView sender, Muxc.NavigationViewItemInvokedEventArgs args)
    {
        // The account button opens a menu: All accounts, then each account.
        if (args.InvokedItemContainer == AccountMenuItem)
        {
            FlyoutBase.ShowAttachedFlyout(AccountMenuItem);
            return;
        }

        if (args.InvokedItemContainer?.Tag is not string tag)
        {
            return;
        }

        // A click on the item of the current view, such as from its thread page, shows the list of the view.
        if (!NavItems.IsAccount(tag, out uint? account))
        {
            _ = GoAsync(ViewEntry(tag, _scope));
            return;
        }

        ShowScope(account);
    }

    // Filters the mail and the labels to one account, or shows all accounts for null, as a new page. A search and a
    // bundle page stay. From Settings or a thread page, the view of the list shows again.
    private void ShowScope(uint? account)
    {
        NavEntry current = _nav.Current;
        string view      = current.View == "settings" ? LastMailView() : current.View;
        _ = GoAsync(current.Kind is NavKind.Search or NavKind.Bundle
            ? new NavEntry(current.Kind, view, account, current.Query, current.Section, null, null)
            : ViewEntry(view, account));
    }

    private static uint FirstAccount() => AccountColors.Accounts.Count > 0 ? AccountColors.Accounts[0].Number : 0;

    // R18: a new message comes from the account of "Send emails by default from". "Last used", or an account that is
    // gone, takes the account of the last send, else the account of the filter, else the first account.
    private uint NewMailAccount() => AccountOf(_defaultFrom) ?? AccountOf(_lastFrom) ?? _scope ?? FirstAccount();

    // A broken account sends nothing, as Settings does not offer it in "Send emails by default from".
    private static uint? AccountOf(string email) =>
        AccountColors.Accounts.FirstOrDefault(account => !account.Broken && string.Equals(account.Email, email, StringComparison.OrdinalIgnoreCase))?.Number;

    private void CacheFrom(Settings? settings)
    {
        _defaultFrom = settings?.DefaultFrom ?? "last_used";
        _lastFrom    = settings?.LastFrom ?? "";
    }

    private static string LabelName(Muxc.NavigationViewItem item) => NavItems.LabelOf((string)item.Tag) ?? "";

    // An auth error needs a new app password. Sign-in shows with the address of the account and takes no other
    // address. A new sign-in of the same account replaces the password and keeps the mail. Cancel shows the stored
    // mail again. The sync of the account stays stopped, so the status keeps the error. A Google account signs in
    // with Google again.
    private void SignInAgain(uint number)
    {
        if (AccountColors.Accounts.FirstOrDefault(account => account.Number == number) is not { } account)
        {
            return;
        }

        if (account.IsGoogle)
        {
            Reconnect(number);
            return;
        }

        ShowBody(new SignInPage(_ =>
        {
            ShowBody(null);
            ReloadAccounts();
        }, account, () => ShowBody(null), ShowGoogleSettings));
    }

    // The drafts are saved before the window closes, for at most DraftSaveBound. When a save fails or takes longer,
    // a dialog asks first, as the text would be lost. While another dialog shows, the window stays open. Close does
    // not raise Closing again.
    // A UI entry point is async void. See LoadSettings.
    private async void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // A hidden window keeps its drafts open, and saves them.
        if (RunInBackground && !_quitting)
        {
            e.Cancel = true;
            _window.Hide();
            foreach (ComposePane draft in Drafts())
            {
                _ = draft.SaveAsync();
            }

            return;
        }

        // The pop-out window closes with the main window, after the same save.
        ComposePane[] drafts = Drafts();
        if (!drafts.Any(draft => draft.NeedsSave || draft.IsBusy))
        {
            _popOut?.Pane.Close();
            return;
        }

        e.Cancel = true;
        if (_closeSaving)
        {
            return;
        }

        _closeSaving       = true;
        // A send that runs ends first, in the same bound. A failed send leaves its text, which the save then keeps.
        Task<bool[]> saves = Task.WhenAll(drafts.Select(async draft =>
        {
            await draft.Sending;
            return await draft.SaveAsync();
        }));
        bool saved         = await Task.WhenAny(saves, Task.Delay(DraftSaveBound)) == saves && (await saves).All(ok => ok);
        _closeSaving       = false;
        if (saved)
        {
            Composer.Close();
            _popOut?.Pane.Close();
            _window.Close();
            return;
        }

        if (RootGrid.XamlRoot is null || HasOpenDialog())
        {
            // Another dialog is open, so the quit stops here. A later close hides the window again.
            _quitting = false;
            return;
        }

        ContentDialog dialog = Dialogs.Confirm(RootGrid, "CloseDraftDialog", "Discard this draft?", "The text you wrote will be lost.", "Discard", "Cancel");
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            Composer.Close();
            _popOut?.Pane.Close();
            _window.Close();
        }
        else
        {
            _quitting = false;
        }
    }

    // =========================================================================
    // COMMANDS
    // =========================================================================

    // Runs a command of the shortcuts or of the command bar. Thread commands act on the selected row, or on the rows
    // that X selected. They do nothing without a row, or where the top bar hides the action.
    // Returns true when the command ran, so the key does not go on to the island.
    private bool RunCommand(string command)
    {
        switch (command)
        {
            case "CommandBar":
                ShowCommandBar();
                return true;
            case "Help":
                ShowHelp();
                return true;
            case "Compose":
                OpenCompose("new", null, NewMailAccount());
                return true;
            case "Search":
                return InputMode.Focus(SearchBox);
            case "Undo":
                if (LastUndo() is not null)
                {
                    OnUndoClick(UndoButton, new RoutedEventArgs());
                }

                return true;
            case "ToggleView":
                ToggleViewMode();
                return true;
            case "Next" or "Previous" when _pageRow is not null:
                StepPage(command == "Next" ? 1 : -1);
                return true;
            case "Next" or "Previous":
                MailList.Step(command == "Next" ? 1 : -1);
                return true;
            case "NextMessage" or "PreviousMessage":
                Reader.StepMessage(command == "NextMessage" ? 1 : -1);
                return true;
            case "Print" when Reader.MessageCount > 0:
                Reader.Print();
                return true;
            case "ExpandAll":
                Reader.ExpandAll();
                return true;
            case "CollapseAll":
                Reader.CollapseAll();
                return true;
            case "Open":
                MailList.OpenSelected();
                return true;
            case "Back" when OnPage:
                _ = GoAsync(null, move: -1);
                return true;
            case "Back" when MailList.Back():
                return true;
            case "Back" when _nav.Current.Kind == NavKind.Bundle:
                _ = GoAsync(null, move: -1);
                return true;
            case "Back":
                return false;
            case "NavBack":
                if (!_nav.CanGoBack)
                {
                    return false;
                }

                _ = GoAsync(null, move: -1);
                return true;
            case "Refresh":
                SyncNow();
                return true;
            case "SweepCard":
                MailList.SweepSelectedCard();
                return true;
        }

        if (command.StartsWith("GoTo_", StringComparison.Ordinal))
        {
            GoTo(command["GoTo_".Length..]);
            return true;
        }

        if (command.StartsWith("Account_", StringComparison.Ordinal))
        {
            ShowScope(uint.TryParse(command.AsSpan("Account_".Length), out uint number) ? number : null);
            return true;
        }

        if (command.StartsWith("Sweep_", StringComparison.Ordinal))
        {
            MailList.Sweep(command["Sweep_".Length..]);
            return true;
        }

        if (ThreadRow() is not { } row)
        {
            return false;
        }

        bool reply = row.View != NavItems.Trash && !row.IsSpam && !row.IsDraft && !row.IsNewSender;
        switch (command)
        {
            case "Done" or "Pin" or "Trash" when row.CanTriage:
                MailList.RunRowAction(command == "Done" ? "archive" : command.ToLowerInvariant(), row, command == "Trash" ? TrashButton : DoneButton);
                return true;
            case "Spam" when row.CanReportSpam || row.IsSpam:
                MailList.RunRowAction(row.IsSpam ? "not_spam" : "report_spam", row, SpamButton);
                return true;
            case "Snooze" when row.CanTriage:
                ShowSnoozePicker(row);
                return true;
            case "MoveTo" when row.CanTriage:
                ShowLabelPicker(row);
                return true;
            case "MarkRead" or "MarkUnread" when row.CanTriage:
                MailList.RunOnSelection(command == "MarkRead" ? "mark_read" : "mark_unread", row);
                return true;
            case "Select":
                MailList.ToggleChecked();
                return true;
            case "Reply" or "ReplyAll" or "Forward" when reply:
                RequestReply(command switch { "Reply" => "reply", "ReplyAll" => "reply_all", _ => "forward" });
                return true;
            case "Vip" when row.CanTriage:
                MailList.RunSender("set_vip", row);
                return true;
            case "Block" or "Accept" when IsPreview(row):
                RunPreviewAction(command == "Accept" ? "accept" : "block");
                return true;
            case "Block" or "Accept" when row.IsNewSender || row.CanTriage:
                MailList.RunSender(command.ToLowerInvariant(), row);
                return true;
            case "AcceptOpen" when row.IsNewSender:
                AcceptOpen(row);
                return true;
        }

        return false;
    }

    // The row that the thread commands act on: the thread of a page, else the selected row, else the preview that a
    // card of the Gatekeeper strip opened in the split view.
    private SummaryItem? ThreadRow() => _pageRow ?? MailList.SelectedRow ?? (_openRow is { IsNewSender: true } open ? open : null);

    // Shows a view, a label or Settings as a new page. New Senders has no item, and shows while the Gatekeeper is on.
    private void GoTo(string view)
    {
        if ((view == NavItems.NewSenders && _gatekeeper) || NavEntries().Any(candidate => candidate is Muxc.NavigationViewItem { Tag: string tag } && tag == view))
        {
            _ = GoAsync(ViewEntry(view, _scope));
        }
    }

    // The commands that apply now, in their sections: the thread commands only with a selected row, and only where the
    // top bar shows the action. The order is the order for commands that score and ran equally often.
    private List<CommandItem> CommandList()
    {
        var items = new List<CommandItem>();
        // Expand all emails and Collapse all emails come after Open conversation and Back to the list, which also match
        // "expand" and "collapse".
        void Add(string section, string id, string title, string glyph, params string[] aliases) =>
            items.Add(new CommandItem(id, title, aliases, () => RunCounted(id))
            {
                RanksLast   = id is "ExpandAll" or "CollapseAll",
                Keys        = Shortcuts.KeysOf(id),
                Glyph       = glyph,
                Section     = section,
                Kind        = section == CommandSections.GoTo ? "Go to" : "Action",
                Verb        = section == CommandSections.GoTo ? "Go" : "Run",
                OpensPicker = id is "Snooze" or "MoveTo",
            });
        void Thread(string id, string title, string glyph, params string[] aliases) => Add(CommandSections.Conversation, id, title, glyph, aliases);
        void General(string id, string title, string glyph, params string[] aliases) => Add(CommandSections.General, id, title, glyph, aliases);

        if (ThreadRow() is { } row)
        {
            if (row.CanTriage)
            {
                Thread("Done", row.ArchiveLabel, "\uE73E", "archive", "mark as done", "move to inbox");
                Thread("Pin", row.PinLabel, "\uE718", "star", "flag", "unpin", "important");
                Thread("Snooze", "Snooze\u2026", "\uE823", "remind", "later", "defer");
                Thread("MoveTo", "Move to\u2026", "\uE8DE", "label", "folder", "file");
                Thread("Trash", "Delete", "\uE74D", "trash", "remove", "bin");
            }

            if (row.CanReportSpam || row.IsSpam)
            {
                Thread("Spam", row.IsSpam ? "Not spam" : "Report spam", "\uE730", "spam", "junk");
            }

            if (row.View != NavItems.Trash && !row.IsSpam && !row.IsNewSender)
            {
                Thread("Reply", "Reply", "\uE97A", "respond", "answer");
                Thread("ReplyAll", "Reply all", "", "respond", "answer everyone");
                Thread("Forward", "Forward", "\uEE35", "fwd", "send on");
            }

            if (row.CanTriage)
            {
                Thread("MarkRead", "Mark as read", "\uE8C3", "seen");
                Thread("MarkUnread", "Mark as unread", "\uE715", "new", "unseen");
                Thread("Select", "Select", "\uE73A", "check", "multi-select");
                Thread("Vip", "Make sender VIP", "\uE734", "vip", "important sender");
                Thread("Block", "Block sender", "\uE8F8", "ban", "blocked");
            }

            if (row.IsNewSender)
            {
                Thread("Accept", "Accept sender", "\uE8FB", "allow", "approve");
                Thread("AcceptOpen", "Accept and open", "\uE8FB", "allow", "approve", "open");
                Thread("Block", "Block sender", "\uE8F8", "ban", "blocked");
            }

            Thread("Next", "Next conversation", "\uE74B", "down", "j");
            Thread("Previous", "Previous conversation", "\uE74A", "up", "k");
            Thread("NextMessage", "Next message", "\uE70D", "down");
            Thread("PreviousMessage", "Previous message", "\uE70E", "up");
            if (Reader.MessageCount > 0)
            {
                Thread("Print", "Print\u2026", "\uE749", "printer", "paper");
            }

            if (Reader.MessageCount > 1)
            {
                Thread("ExpandAll", "Expand all emails", "\uE8A9", "expand", "open all");
                Thread("CollapseAll", "Collapse all emails", "\uE7B3", "collapse", "minimize");
            }

            Thread("Open", "Open conversation", "\uE8A7", "expand", "show");
            Thread("Back", "Back to the list", "\uE72B", "collapse", "close");
        }

        foreach (Muxc.NavigationViewItem item in NavEntries().OfType<Muxc.NavigationViewItem>())
        {
            // The label items leave the closed pane, and stay places to go.
            if (item.Tag is string tag && item != AccountMenuItem && !NavItems.IsAccount(tag, out _) && (item.Visibility == Visibility.Visible || _labelItems.Contains(item)))
            {
                Add(CommandSections.GoTo, "GoTo_" + tag, "Go to " + item.Content, item.Icon is FontIcon icon ? icon.Glyph : "\uE8EC", "view", "open", "show");
            }

            if (item.Tag is NavItems.Smart && _gatekeeper)
            {
                Add(CommandSections.GoTo, "GoTo_" + NavItems.NewSenders, "Go to New Senders", NavItems.For(NavItems.NewSenders).Glyph, "view", "open", "show");
            }
        }

        if (AccountColors.Accounts.Count > 1)
        {
            Add(CommandSections.GoTo, "Account_all", "Switch to all accounts", "\uE77B", "account", "filter");
            foreach (Account account in AccountColors.Accounts)
            {
                Add(CommandSections.GoTo, "Account_" + account.Number, "Switch to " + account.Email, "\uE77B", "account", "filter");
            }
        }

        General("Compose", "Compose", "\uE70F", "new mail", "write", "email");
        General("Search", "Search", "\uE721", "find", "look for");
        if (LastUndo() is not null)
        {
            General("Undo", "Undo", "\uE7A7", "revert", "take back");
        }

        General("ToggleView", "Toggle view", "\uE8A9", "list view", "split view", "layout");
        foreach (string section in MailList.SweepSections)
        {
            General("Sweep_" + section, "Sweep " + ListGroup.LabelFor(section), "\uE930", "clear", "mark all done");
        }

        General("Help", "Keyboard shortcuts", "\uE765", "help", "keys", "hotkeys");
        return items;
    }

    // Ctrl+K: the commands in sections, most used first. Not over Settings, and not while a dialog shows.
    private void ShowCommandBar()
    {
        if (MailArea.Visibility != Visibility.Visible || HasOpenDialog())
        {
            return;
        }

        SearchBox.IsSuggestionListOpen = false;

        PlaceCommandAnchor();
        _commands.Show(CommandAnchor);
    }

    // The top of the bar is where a full bar (search row, the results at their tallest, footer) is centered in the
    // window, so it does not jump as the results grow and shrink. A short window clamps it and shortens the results.
    private void PlaceCommandAnchor()
    {
        double height          = RootGrid.ActualHeight;
        double top             = Math.Max(8, (height - CommandBar.FullHeight) / 2);
        CommandAnchor.Margin   = new Thickness(0, top, 0, 0);
        _commands.LimitResultsHeight(Math.Max(96, height - top - 8 - 96));
    }

    // Counts the command, saves the counts and runs it. A failed save keeps the counts for this session only.
    // A UI entry point is async void. See LoadSettings.
    private async void RunCounted(string command)
    {
        _commandUse[command] = _commandUse.GetValueOrDefault(command) + 1;
        _                    = RunCommand(command);
        try
        {
            _ = await CoreClient.CallAsync<Settings>(new SettingsRequest(CommandUse: new Dictionary<string, uint>(_commandUse)));
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
        }
    }

    // B and Snooze: the presets, and a time that the user types, such as "fri 9am".
    private void ShowSnoozePicker(SummaryItem row)
    {
        List<CommandItem> presets = [.. SnoozeParser.Presets(DateTime.Now)
            .Select(preset => new CommandItem(preset.Id, preset.Text, [], () => MailList.Snooze(row, preset.At)) { Detail = MailListView.SnoozeTime(preset.At), Glyph = "\uE823", Section = CommandSections.Picker })];
        _commands.ShowPicker(CommandAnchor, new CommandPicker("\uE823", "Snooze", "Snooze", "Snooze", presets, "Snooze until\u2026 such as \u201Cfri 9am\u201D",
            "Can't read that date. Try \u201Ctomorrow 9am\u201D or \u201Cin 2 hours\u201D.",
            text => SnoozeParser.Parse(text, DateTime.Now, out bool past) is { } at
                ? (new CommandItem("SnoozeAt", $"Snooze until {at.ToString("ddd MMM d", CultureInfo.CurrentCulture)}, {at.ToString("t", CultureInfo.CurrentCulture)}", [], () => MailList.Snooze(row, at)) { Glyph = "\uE823", Section = CommandSections.Picker }, null)
                : (null, past ? "That time has passed." : null)));
    }

    // Move to: the labels that every account of the target rows has, so the move works for each row.
    // A UI entry point is async void. See LoadSettings.
    private async void ShowLabelPicker(SummaryItem row)
    {
        IEnumerable<string>? common = null;
        try
        {
            foreach (uint account in MailList.Targets(row).Select(target => target.Summary.Account).Distinct())
            {
                LabelsReply? reply = await CoreClient.CallAsync<LabelsReply>(new LabelsRequest(account));
                List<string> names = [.. (reply?.Labels ?? []).Select(label => label.Name)];
                common             = common is null ? names : [.. common.Intersect(names)];
            }
        }
        catch (CoreException ex)
        {
            ShowToast(ex.Message);
            return;
        }

        List<CommandItem> labels = [.. (common ?? []).Select(name =>
            new CommandItem("Label_" + name, name, [], () => MailList.MoveTo(row, name)) { Glyph = "\uE8EC", Section = CommandSections.Picker })];
        _commands.ShowPicker(CommandAnchor, new CommandPicker("\uE8DE", "Move to", "Label", "Move", labels, "Move to label",
            labels.Count > 0 ? "No labels match." : "These accounts have no labels in common."));
    }

    // ?: the list of the shortcuts.
    // A UI entry point is async void. See LoadSettings.
    private async void ShowHelp()
    {
        if (HasOpenDialog())
        {
            return;
        }

        ContentDialog dialog = Dialogs.Show(RootGrid, "ShortcutHelp", "Keyboard shortcuts", new ShortcutHelp());
        _ = await dialog.ShowAsync();
    }

    // =========================================================================
    // KEYS
    // =========================================================================

    // Runs a shortcut. In the dock, Esc closes the draft and Ctrl+Enter sends, also from a text box, while the focus
    // is in the draft. Ctrl+K opens the command bar from anywhere, also from a text box. Ctrl+C and Ctrl+A go to the
    // reader when a message has the focus or a selection. The other
    // shortcuts wait while the focus is in a text field or the command bar. An open menu or dialog keeps its own keys.
    private void OnKeyPressed(object? sender, KeyPressedEventArgs e)
    {
        // Test hook: Ctrl+Shift+F11 turns "Dark mode for emails" off or on for this run only
        if (TestHooks.DataDir is not null && e.Key == VirtualKey.F11 && IsDown(VkControl) && IsDown(VkShift))
        {
            e.Handled           = true;
            MailCanvas.DarkMail = !MailCanvas.DarkMail;
            return;
        }

        if (Nav.Visibility != Visibility.Visible || e.IsOwnedWindow || HasOpenPopup())
        {
            return;
        }

        // Alt+Left and Alt+Right go back and forward, also from Settings. In a text field they stay with the field.
        if (IsDown(VkMenu))
        {
            if (e.Key is VirtualKey.Left or VirtualKey.Right && !IsTyping(out _))
            {
                e.Handled = true;
                _         = GoAsync(null, move: e.Key == VirtualKey.Left ? -1 : 1);
            }

            return;
        }

        bool control = IsDown(VkControl);
        bool shift   = IsDown(VkShift);
        if (FocusedDraft() is { IsOpen: true } draft)
        {
            if (e.Key == VirtualKey.Escape && !control && !shift)
            {
                _ = draft.CloseAsync();
                e.Handled = true;
                return;
            }

            if (e.Key == VirtualKey.Enter && control)
            {
                draft.Send();
                e.Handled = true;
                return;
            }
        }

        if (e.Key == VirtualKey.K && control && !shift)
        {
            ShowCommandBar();
            e.Handled = true;
            return;
        }

        if (MailArea.Visibility != Visibility.Visible || _commands.IsOpen || IsTyping(out bool listHasFocus))
        {
            return;
        }

        // Ctrl+C (or Ctrl+Insert) and Ctrl+A go to the message that has the focus or a selection, so every copy of
        // the reader goes through TextMenu.Copy. Else they stay with the focus.
        if (control && !shift && e.Key is (VirtualKey.C or VirtualKey.Insert or VirtualKey.A) && Reader.RunTextKey(copy: e.Key != VirtualKey.A))
        {
            e.Handled = true;
            return;
        }

        // Left and Right on a thread page open the previous and the next email of its list, as K and J do. In the
        // nav pane they stay with the pane.
        if (OnPage && !control && !shift && e.Key is VirtualKey.Left or VirtualKey.Right && !FocusInNavPane())
        {
            e.Handled = true;
            StepPage(e.Key == VirtualKey.Right ? 1 : -1);
            return;
        }

        string? command = _shortcuts.Map((int)e.Key, e.Typed, shift, control, DateTime.UtcNow);
        switch (command)
        {
            case null:
                break;
            case "":
                e.Handled = true;
                break;
            case "OpenRow":
                e.Handled = listHasFocus && RunCommand("Open");
                break;
            case "ArrowNext" or "ArrowPrevious":
                e.Handled = RunArrow(command == "ArrowNext" ? 1 : -1);
                break;
            case { } other:
                e.Handled = RunCommand(other);
                break;
        }
    }

    // Up and Down move the list selection as J and K do, also while the reader or nothing has the focus. The new row
    // gets the keyboard focus. A focused list row or sidebar item keeps its own arrow keys, so one key moves one row,
    // also on a thread page. Else on a thread page the arrows scroll the email.
    private bool RunArrow(int step)
    {
        if (RootGrid.XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is SelectorItem or Muxc.NavigationViewItemBase)
        {
            return false;
        }

        if (OnPage)
        {
            Reader.ScrollLine(step);
        }
        else
        {
            MailList.Step(step);
        }

        return true;
    }

    // True while a text box or any part of the dock has the focus, or a menu or flyout is open. A tooltip does not
    // count. The pop-out window has its own keys, so the shortcuts of this window never see its keys.
    private bool IsTyping(out bool listHasFocus)
    {
        listHasFocus = false;
        if (RootGrid.XamlRoot is not { } root)
        {
            return true;
        }

        object? focused = FocusManager.GetFocusedElement(root);
        listHasFocus    = focused is ListViewItem;
        return focused is TextBox or PasswordBox or RichEditBox or AutoSuggestBox || FocusedDraft() is not null || HasOpenPopup();
    }

    // True when the focus is on an item of the nav pane. The NavigationView also holds the mail area as its content, so
    // a focus inside Nav is not enough.
    private bool FocusInNavPane()
    {
        for (var element = RootGrid.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is Muxc.NavigationViewItemBase)
            {
                return true;
            }
        }

        return false;
    }

    // True when the element with the focus is the container or inside it.
    private bool HasFocusIn(DependencyObject container)
    {
        for (var element = RootGrid.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (ReferenceEquals(element, container))
            {
                return true;
            }
        }

        return false;
    }

    // The draft that has the focus, or null. Then Esc in the search box still clears the search.
    private ComposePane? FocusedDraft()
    {
        for (var element = RootGrid.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is ComposePane draft)
            {
                return draft;
            }
        }

        return null;
    }

    // True while a menu, a flyout or a dialog is open. A tooltip does not count. Native AOT can give the tooltip that
    // XAML makes as its base class, so "is ToolTip" can fail. The check uses the runtime class name of the object.
    // The suggestions of the search box do not count: the window keys, such as Ctrl+K, still work while they show.
    private bool HasOpenPopup() =>
        RootGrid.XamlRoot is { } root && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => !IsToolTip(popup.Child) && !ReferenceEquals(popup.Child, _suggestionList));

    /// <summary>
    /// Tells whether a menu, a flyout, a list or a dialog is open in a window. A tooltip does not count.
    /// </summary>
    /// <param name="root">The XAML root of the window.</param>
    /// <returns>True while such a popup is open.</returns>
    internal static bool HasOpenPopup(XamlRoot root) => VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => !IsToolTip(popup.Child));

    private static bool IsToolTip(UIElement? element) =>
        element is ToolTip || element is WinRT.IWinRTObject native
            && new WinRT.IInspectable(native.NativeObject).GetRuntimeClassName(noThrow: true) == "Windows.UI.Xaml.Controls.ToolTip";

    private bool HasOpenDialog() =>
        RootGrid.XamlRoot is { } root && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.Child is ContentDialog);

    private static bool IsDown(int virtualKey) => NativeMethods.GetKeyState(virtualKey) < 0;

    // The border and the Mica of the window take the dark tint when the page is dark. DWM cannot tell by itself.
    private void ApplyFrameTheme() => _window.SetDarkFrame(RootGrid.ActualTheme == ElementTheme.Dark);

    // The window takes physical pixels of the whole window. Thus the method scales the minimum by the display scale,
    // again on each change, and adds the frame.
    private void ApplyMinimumSize()
    {
        // While minimized or maximized, the rect of the window is not that of the restored frame. The restore calls
        // this method again.
        if (RootGrid.XamlRoot is not { } root || _window.IsMinimized || _window.IsMaximized)
        {
            return;
        }

        double scale              = root.RasterizationScale;
        WindowInterop.RECT outer  = _window.Bounds;
        (int width, int height)   = _window.ClientSize;
        int frameWidth            = Math.Max(0, outer.Right - outer.Left - width);
        int frameHeight           = Math.Max(0, outer.Bottom - outer.Top - height);
        double minWidth           = TestHooks.MinWidth > 0 ? TestHooks.MinWidth : MinWindowWidth;
        _window.SetMinimumSize((int)Math.Ceiling(minWidth * scale) + frameWidth, (int)Math.Ceiling(MinWindowHeight * scale) + frameHeight);
    }
}

/// <summary>
/// Names the layouts of the island.
/// </summary>
internal enum MailViewMode
{
    /// <summary>The list with the reader beside it.</summary>
    Split,

    /// <summary>The list alone. A thread opens as its own page.</summary>
    List,
}

/// <summary>
/// A Grid with a UI Automation element, which a plain Grid does not have. The window uses it for its root
/// (<c>Main.Root</c>), for the island, the raised
/// surface that holds the mail and Settings (<c>Main.Island</c>), for the reader column with its divider
/// (<c>Main.ReaderColumn</c>) and for the undo toast. The list uses it for card headers, the Gatekeeper strip and the
/// account ring of a row. Compose uses it for the box of the signature below the body.
/// </summary>
public sealed partial class Island : Grid
{
    /// <summary>
    /// Gives the grid a UI Automation element.
    /// </summary>
    /// <returns>The automation peer of the grid.</returns>
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}

/// <summary>
/// The handle between the list and the reader. UI Automation reads and sets the width of the list through the
/// RangeValue pattern, as on a slider.
/// </summary>
public sealed partial class ListSplitter : ContentControl
{
    /// <summary>Gets the width of the list in DIPs.</summary>
    internal double Value { get; private set; }

    /// <summary>Gets the smallest width.</summary>
    internal double Minimum { get; private set; }

    /// <summary>Gets the largest width that the window gives now.</summary>
    internal double Maximum { get; private set; }

    /// <summary>
    /// Occurs when UI Automation sets a width, with the width.
    /// </summary>
    internal event Action<double>? ValueRequested;

    /// <summary>
    /// Shows a new width and range, and tells UI Automation when the width changed.
    /// </summary>
    /// <param name="value">The width.</param>
    /// <param name="minimum">The smallest width.</param>
    /// <param name="maximum">The largest width.</param>
    internal void Show(double value, double minimum, double maximum)
    {
        double old = Value;
        Value      = value;
        Minimum    = minimum;
        Maximum    = maximum;
        if (old != value && FrameworkElementAutomationPeer.FromElement(this) is { } peer)
        {
            peer.RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, old, value);
        }
    }

    /// <summary>
    /// Asks the owner for a width.
    /// </summary>
    /// <param name="value">The width.</param>
    internal void Request(double value) => ValueRequested?.Invoke(value);

    /// <inheritdoc/>
    protected override AutomationPeer OnCreateAutomationPeer() => new ListSplitterPeer(this);
}

/// <summary>
/// The UI Automation element of <see cref="ListSplitter"/>: a slider with the width of the list in DIPs. A step is
/// 8 DIPs, as the arrow keys move it.
/// </summary>
/// <param name="owner">The splitter.</param>
internal sealed partial class ListSplitterPeer(ListSplitter owner) : FrameworkElementAutomationPeer(owner), Windows.UI.Xaml.Automation.Provider.IRangeValueProvider
{
    /// <inheritdoc/>
    public bool IsReadOnly => false;

    /// <inheritdoc/>
    public double LargeChange => 8;

    /// <inheritdoc/>
    public double SmallChange => 8;

    /// <inheritdoc/>
    public double Maximum => owner.Maximum;

    /// <inheritdoc/>
    public double Minimum => owner.Minimum;

    /// <inheritdoc/>
    public double Value => owner.Value;

    /// <inheritdoc/>
    public void SetValue(double value)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, owner.Minimum);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, owner.Maximum);
        owner.Request(value);
    }

    /// <inheritdoc/>
    protected override object GetPatternCore(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.RangeValue ? this : base.GetPatternCore(patternInterface);

    /// <inheritdoc/>
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
}
