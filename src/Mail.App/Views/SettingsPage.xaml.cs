using System.ComponentModel;
using System.Reflection;
using Mail.App.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using ProgressRing = Microsoft.UI.Xaml.Controls.ProgressRing;

namespace Mail.App.Views;

/// <summary>
/// Shows the settings in Leaf Calendar's layout: one expander for each account with its color, its sign-in and Sign
/// out, Add account, the Google sign-in client in an expander, the mail view, the Gatekeeper switch, the Notifications
/// and background switches and the app version.
/// </summary>
/// <remarks>
/// <para>
/// The page has no window code of its own. A Gatekeeper change goes to the window through
/// <see cref="GatekeeperChanged"/>, so it can show or hide New Senders. A sign-out goes through
/// <see cref="SignedOut"/>, so it can read the accounts again. Add account goes through
/// <see cref="AddAccountRequested"/>, so it can show sign-in. A change of a Background switch goes through
/// <see cref="SwitchesChanged"/>, so the app can show the tray icon, write the Run key or stop the notifications. A
/// change of the mail view goes through <see cref="ViewModeChanged"/>.
/// </para>
/// <para>
/// An account whose store did not open shows its error and Remove. Remove signs out of it, which deletes its folder.
/// The Gatekeeper is one setting for all accounts.
/// </para>
/// <para>
/// Each card says how the account signs in. An app-password account offers Sign in with Google, which switches it to
/// Google sign-in and deletes its app password. A Google account whose sign-in stopped working shows Reconnect. While
/// the browser shows the Google page, a notice with Cancel shows at the top. The window reads the accounts again after
/// the sign-in, which calls <see cref="Load"/>.
/// </para>
/// </remarks>
public sealed partial class SettingsPage : UserControl
{
    // The header parts of the setting expanders that got the hover fills (see OnSettingExpanderLoaded).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, object?> Hooked = [];
    private bool _loading;
    private int _googleCall;

    /// <summary>
    /// Creates the page. <see cref="Load"/> fills it.
    /// </summary>
    public SettingsPage()
    {
        InitializeComponent();

        // The side room of the list: the cards start on the edge of the list boxes, with the same room on the right,
        // and the title and the group headers on the edge of the list title, 20 further in.
        Column.Padding         = new Thickness(PageEdge.Box, 24, PageEdge.Box, 24);
        PageTitle.Margin       = new Thickness(PageEdge.Avatar - PageEdge.Box, 0, 0, 16);
        GoogleForm.Saved       += configured =>
        {
            Load();
            GoogleClientChanged?.Invoke(configured);
        };
        GoogleSignIn.Unclaimed += OnUnclaimedSignIn;
        string version       = typeof(SettingsPage).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        AboutRow.Description = "Version " + version.Split('+')[0];

        PageScroll.ViewChanged += (_, _) => ScrollEdge.Visibility = PageScroll.VerticalOffset > 0.5 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Gives the whole header row of a setting expander a hover and a pressed fill, as the cards of Windows 11 Settings
    // do. The WinUI 2.8 header has only a fill on its chevron, which App.xaml takes away. The header part is found by
    // its name, and its fill is set through the property, so the code needs no type test of a template part.
    private void OnSettingExpanderLoaded(object sender, RoutedEventArgs e)
    {
        if (FindNamed((DependencyObject)sender, "ExpanderHeader") is not { } header)
        {
            return;
        }

        // A header that loads again keeps its handlers.
        if (!Hooked.TryAdd(header, null))
        {
            return;
        }

        bool over    = false;
        bool pressed = false;
        void Show(bool isOver, bool isPressed)
        {
            (over, pressed) = (isOver, isPressed);
            // At rest the header goes back to its template fill, which follows the theme.
            if (!pressed && !over)
            {
                header.ClearValue(Control.BackgroundProperty);
                return;
            }

            header.SetValue(Control.BackgroundProperty, (pressed ? HeaderPressedFill : HeaderHoverFill).Background);
        }

        header.PointerEntered     += (_, _) => Show(true, false);
        header.PointerExited      += (_, _) => Show(false, false);
        header.PointerCanceled    += (_, _) => Show(false, false);
        header.PointerCaptureLost += (_, _) => Show(over, false);
        header.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => Show(over, true)), handledEventsToo: true);
        header.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => Show(over, false)), handledEventsToo: true);
    }

    // The first element under the root with the name, or null.
    private static FrameworkElement? FindNamed(DependencyObject root, string name)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child.GetValue(FrameworkElement.NameProperty) as string == name)
            {
                return (FrameworkElement)child;
            }

            if (FindNamed(child, name) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Occurs after the Gatekeeper changed, with its new state.
    /// </summary>
    internal event Action<bool>? GatekeeperChanged;

    /// <summary>
    /// Occurs after the core signed out of an account and deleted its mail, with the account.
    /// </summary>
    internal event Action<uint>? SignedOut;

    /// <summary>
    /// Occurs after Save or Clear changed the Google client, with true when a client is saved now.
    /// </summary>
    internal event Action<bool>? GoogleClientChanged;

    /// <summary>
    /// Occurs when the user asks to add an account.
    /// </summary>
    internal event Action? AddAccountRequested;

    /// <summary>
    /// Occurs after the core took a new color for an account and the card shows it, so the window can paint the
    /// rings of the sidebar and the list.
    /// </summary>
    internal event Action? AccountColorChanged;

    /// <summary>
    /// Occurs after a switch of the Background section or "Dark mode for emails" changed, with the settings that the
    /// core stored.
    /// </summary>
    internal event Action<Settings>? SwitchesChanged;

    /// <summary>
    /// Occurs after the core stored a new "Send emails by default from", with the settings that the core stored.
    /// </summary>
    internal event Action<Settings>? DefaultFromChanged;

    /// <summary>
    /// Occurs when the user picks a mail view, with true for list mode. The window shows it and stores it.
    /// </summary>
    internal event Action<bool>? ViewModeChanged;

    /// <summary>
    /// Occurs after <see cref="Load"/> showed the stored settings. The window then shows its live mail view in the box.
    /// </summary>
    internal event Action? SettingsLoaded;

    /// <summary>
    /// Gets or sets the check for an unsent, changed draft of an account. The sign-out dialog then says that the draft
    /// goes.
    /// </summary>
    internal Func<uint, bool> HasDraftFrom { get; set; } = _ => false;

    /// <summary>
    /// Gets or sets the save of the open drafts of an account to Gmail, before its sign-out. It gives true when they
    /// are saved or need no save.
    /// </summary>
    internal Func<uint, Task<bool>> SaveDraftsFrom { get; set; } = _ => Task.FromResult(true);

    /// <summary>
    /// Reads the accounts and the settings again.
    /// </summary>
    /// <remarks>
    /// A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    /// </remarks>
    internal async void Load()
    {
        // The switches wait for the stored values, so a toggle during the load is not lost.
        ToggleSwitch[] switches = [RunInBackground, StartWithWindows, ShowTrayIcon, NotificationsEnabled, DarkMail, MinimizeOldEmails, CopyCodes];
        foreach (ToggleSwitch toggle in switches)
        {
            toggle.IsEnabled = false;
        }

        ViewModeBox.IsEnabled   = false;
        UndoSendTimer.IsEnabled = false;
        DefaultFrom.IsEnabled   = false;

        try
        {
            AccountsReply? accounts  = await CoreClient.CallAsync<AccountsReply>(new AccountsRequest());
            Settings? settings       = await CoreClient.CallAsync<Settings>(new SettingsRequest());
            bool configured          = await GoogleForm.LoadAsync();
            Dictionary<uint, SignaturesReply?> signatures = [];
            foreach (Account account in (accounts?.Accounts ?? []).Where(account => !account.Broken))
            {
                signatures[account.Number] = await SignaturesAsync(account.Number);
            }

            // An open account stays open after the reload, such as after a color change. An account with a problem
            // opens, so its error and its fix show.
            HashSet<uint> open       = AccountCards.ItemsSource is IEnumerable<AccountCard> old ? [.. old.Where(card => card.IsExpanded).Select(card => card.Number)] : [];
            AccountCards.ItemsSource = (accounts?.Accounts ?? []).Select(account => new AccountCard(account, configured, signatures.GetValueOrDefault(account.Number))).Select(card =>
            {
                card.IsExpanded = open.Contains(card.Number) || card.NeedsReconnect || card.IsBroken || card.NeedsSignatureScope;
                return card;
            }).ToList();

            // Toggled also fires for a change from code. The flag stops the handler for this change.
            _loading                    = true;
            GatekeeperToggle.IsOn       = settings?.Gatekeeper == true;
            RunInBackground.IsOn        = settings?.RunInBackground ?? true;
            StartWithWindows.IsOn       = settings?.StartWithWindows ?? false;
            ShowTrayIcon.IsOn           = settings?.ShowTrayIcon ?? true;
            NotificationsEnabled.IsOn   = settings?.Notifications ?? true;
            DarkMail.IsOn               = settings?.DarkMail ?? true;
            MinimizeOldEmails.IsOn      = settings?.MinimizeOldEmails ?? true;
            CopyCodes.IsOn              = settings?.CopyCodes ?? true;
            ViewModeBox.SelectedIndex   = settings?.ViewMode == "list" ? 1 : 0;
            UndoSendTimer.SelectedIndex = Math.Max(0, Array.IndexOf(UndoSendSeconds, settings?.UndoSendSecs ?? 5));
            ShowDefaultFrom(accounts?.Accounts ?? [], signatures, settings?.DefaultFrom ?? LastUsed);
            await ShowBlockedAsync(accounts?.Accounts ?? []);
            _loading                    = false;
            HideError();
            foreach (ToggleSwitch toggle in switches)
            {
                toggle.IsEnabled = true;
            }

            ViewModeBox.IsEnabled   = true;
            UndoSendTimer.IsEnabled = true;
            DefaultFrom.IsEnabled   = true;
            SettingsLoaded?.Invoke();
        }
        catch (CoreException ex)
        {
            ShowError(ex.Message);
        }
    }

    // Lists the blocked senders of each account under the Gatekeeper. The section hides while no
    // account has one, and the account names show only when more than one account has some.
    private async Task ShowBlockedAsync(IReadOnlyList<Account> accounts)
    {
        List<BlockedGroup> groups = [];
        foreach (Account account in accounts.Where(account => !account.Broken))
        {
            // One account that fails leaves out only its own list, so the rest of Settings still loads.
            List<BlockedSenderItem> items;
            try
            {
                items = await CoreClient.CallAsync<List<BlockedSenderItem>>(new BlockedSendersRequest(account.Number)) ?? [];
            }
            catch (CoreException ex)
            {
                AppLog.Error(ex, handled: true);
                continue;
            }

            if (items.Count > 0)
            {
                groups.Add(new BlockedGroup(account.Number, account.Email, (BlockedSender[])[.. items.Select(item => new BlockedSender(account.Number, item))]));
            }
        }

        foreach (BlockedGroup group in groups)
        {
            group.HeaderVisibility = groups.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }

        BlockedGroups.ItemsSource  = groups;
        BlockedExpander.Visibility = groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Unblock: the sender's mail comes back, and the row goes. A UI entry point is async void. See Load.
    private async void OnUnblockClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BlockedSender blocked } button)
        {
            return;
        }

        button.IsEnabled = false;
        try
        {
            await CoreClient.CallAsync<UndoReply>(new SenderRequest(blocked.Account, "unblock", (string[])[blocked.Address]));
            List<BlockedGroup> groups = [.. ((IEnumerable<BlockedGroup>?)BlockedGroups.ItemsSource ?? [])
                .Select(group => group with { Senders = (BlockedSender[])[.. group.Senders.Where(other => other != blocked)] })
                .Where(group => group.Senders.Count > 0)];
            foreach (BlockedGroup group in groups)
            {
                group.HeaderVisibility = groups.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            }

            BlockedGroups.ItemsSource  = groups;
            BlockedExpander.Visibility = groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (CoreException ex)
        {
            button.IsEnabled = true;
            ShowError(ex.Message);
        }
    }

    // A UI entry point is async void. See Load.
    private async void OnGatekeeperToggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        try
        {
            Settings? settings = await CoreClient.CallAsync<Settings>(new SettingsRequest(GatekeeperToggle.IsOn));
            GatekeeperChanged?.Invoke(settings?.Gatekeeper == true);
        }
        catch (CoreException ex)
        {
            // The setting did not change, so the switch goes back.
            _loading              = true;
            GatekeeperToggle.IsOn = !GatekeeperToggle.IsOn;
            _loading              = false;
            ShowError(ex.Message);
        }
    }

    /// <summary>
    /// Shows the mail view that the window uses now, such as after Toggle view of the command bar.
    /// </summary>
    /// <param name="list">True for list mode.</param>
    internal void ShowViewMode(bool list)
    {
        _loading                  = true;
        ViewModeBox.SelectedIndex = list ? 1 : 0;
        _loading                  = false;
    }

    // The window shows the mail view at once and stores it.
    private void OnViewModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && ViewModeBox.SelectedIndex >= 0)
        {
            ViewModeChanged?.Invoke(ViewModeBox.SelectedIndex == 1);
        }
    }

    // The items of "Undo Send Timer", in seconds.
    private static readonly uint[] UndoSendSeconds = [5, 10, 15, 30, 60];

    // Stores the Undo Send Timer. It applies to the next send.
    // A UI entry point is async void. See Load.
    private async void OnUndoSendTimerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || UndoSendTimer.SelectedIndex < 0)
        {
            return;
        }

        try
        {
            _ = await CoreClient.CallAsync<Settings>(new SettingsRequest(UndoSendSecs: UndoSendSeconds[UndoSendTimer.SelectedIndex]));
        }
        catch (CoreException ex)
        {
            ShowError(ex.Message);
        }
    }

    // The value of "Last used" in the core.
    private const string LastUsed = "last_used";

    // The core values of the items of "Send emails by default from", in order.
    private List<string> _defaultFromValues = [];

    // Fills "Send emails by default from": "Last used", then each account as "address (name)", or the address when the
    // account has no name. The name is the one of its own Gmail sendAs entry. A stored address of an account that is
    // gone shows "Last used", as the window then uses it.
    private void ShowDefaultFrom(IReadOnlyList<Account> accounts, Dictionary<uint, SignaturesReply?> signatures, string stored)
    {
        DefaultFrom.Items.Clear();
        _defaultFromValues = [LastUsed];
        DefaultFrom.Items.Add(FromItem("Last used"));
        foreach (Account account in accounts.Where(account => !account.Broken))
        {
            string name = signatures.GetValueOrDefault(account.Number)?.Items
                .FirstOrDefault(item => string.Equals(item.SendAs, account.Email, StringComparison.OrdinalIgnoreCase))?.Name ?? "";
            _defaultFromValues.Add(account.Email);
            DefaultFrom.Items.Add(FromItem(name.Length > 0 ? $"{account.Email} ({name})" : account.Email));
        }

        int index                 = _defaultFromValues.FindIndex(value => string.Equals(value, stored, StringComparison.OrdinalIgnoreCase));
        DefaultFrom.SelectedIndex = Math.Max(0, index);

        static ComboBoxItem FromItem(string text)
        {
            var item = new ComboBoxItem { Content = text };
            AutomationProperties.SetName(item, text);
            return item;
        }
    }

    // Stores "Send emails by default from". The next new message uses it.
    // A UI entry point is async void. See Load.
    private async void OnDefaultFromChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || DefaultFrom.SelectedIndex < 0 || DefaultFrom.SelectedIndex >= _defaultFromValues.Count)
        {
            return;
        }

        try
        {
            if (await CoreClient.CallAsync<Settings>(new SettingsRequest(DefaultFrom: _defaultFromValues[DefaultFrom.SelectedIndex])) is { } settings)
            {
                DefaultFromChanged?.Invoke(settings);
            }
        }
        catch (CoreException ex)
        {
            // The box shows the stored value again.
            if (e.RemovedItems.FirstOrDefault() is { } old)
            {
                _loading                = true;
                DefaultFrom.SelectedItem = old;
                _loading                = false;
            }

            ShowError(ex.Message);
        }
    }

    // Each switch of the Notifications and background section, "Dark mode for emails", "Minimize old emails in thread
    // view" and "Copy codes automatically"
    // stores only its own value.
    // A UI entry point is async void. See Load.
    private async void OnSwitchToggled(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not ToggleSwitch toggle)
        {
            return;
        }

        bool on = toggle.IsOn;
        SettingsRequest request = toggle.Name switch
        {
            nameof(RunInBackground)   => new SettingsRequest(RunInBackground: on),
            nameof(StartWithWindows)  => new SettingsRequest(StartWithWindows: on),
            nameof(ShowTrayIcon)      => new SettingsRequest(ShowTrayIcon: on),
            nameof(DarkMail)          => new SettingsRequest(DarkMail: on),
            nameof(MinimizeOldEmails) => new SettingsRequest(MinimizeOldEmails: on),
            nameof(CopyCodes)         => new SettingsRequest(CopyCodes: on),
            _                         => new SettingsRequest(Notifications: on),
        };
        try
        {
            if (await CoreClient.CallAsync<Settings>(request) is { } settings)
            {
                SwitchesChanged?.Invoke(settings);
            }
        }
        catch (CoreException ex)
        {
            // The setting did not change, so the switch goes back.
            _loading    = true;
            toggle.IsOn = !on;
            _loading    = false;
            ShowError(ex.Message);
        }
    }

    // Asks first, because the sign-out deletes the mail of the account on this PC. The button stays off and the ring
    // turns until the core returns, so a second click cannot start a second sign-out.
    // A UI entry point is async void. See Load.
    private async void OnSignOutClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AccountCard card, Parent: Panel panel } button)
        {
            return;
        }

        // A draft that is saved stays in Gmail, so only a draft that could not be saved is lost.
        ProgressRing ring = panel.Children.OfType<ProgressRing>().First();
        button.IsEnabled  = false;
        bool lost            = HasDraftFrom(card.Number) && !await SaveDraftsFrom(card.Number);
        string draft         = lost ? $" Your unsent draft from {card.Email} will be discarded." : "";
        ContentDialog dialog = card.IsBroken
            ? Dialogs.Confirm(this, "SignOutDialog", "Remove this account?",
                "Leaf Mail can't open the data of this account. Remove deletes it from this PC. Your mail stays in Gmail." + draft, "Remove", "Cancel")
            : Dialogs.Confirm(this, "SignOutDialog", $"Sign out of {card.Email}?",
                "Your mail stays in Gmail. Snoozes, VIPs, blocked senders and other choices you made in Leaf Mail are removed from this PC." + draft, "Sign out", "Cancel");

        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            ring.IsActive   = true;
            ring.Visibility = Visibility.Visible;
            await CoreClient.CallAsync(new SignOutRequest(card.Number));
        }
        catch (CoreException ex)
        {
            ShowError(ex.Message);
            return;
        }
        finally
        {
            ring.IsActive    = false;
            ring.Visibility  = Visibility.Collapsed;
            button.IsEnabled = true;
        }

        SignedOut?.Invoke(card.Number);
    }

    private void OnAddAccountClick(object sender, RoutedEventArgs e) => AddAccountRequested?.Invoke();

    /// <summary>
    /// Opens the Google sign-in expander and puts the focus on the client ID.
    /// </summary>
    internal void ShowGoogleSection()
    {
        GoogleExpander.IsExpanded = true;
        _ = Windowing.XamlHost.Dispatcher.TryEnqueue(Windows.System.DispatcherQueuePriority.Low, () =>
        {
            // The page and the expander content show only now, so it waits for their layout.
            GoogleHeader.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0 });
            FocusClientId(tries: 20);
        });
    }

    // The expander content can show some layout passes after the expander opens. Until then the client ID box cannot
    // take the focus, so a failed try tries again after the next layout.
    private void FocusClientId(int tries)
    {
        if (GoogleForm.FocusClientId() || tries == 0)
        {
            return;
        }

        void Retry(object? sender, object e)
        {
            GoogleForm.LayoutUpdated -= Retry;
            FocusClientId(tries - 1);
        }

        GoogleForm.LayoutUpdated += Retry;
    }

    // Sign in with Google switches an app-password account, and Reconnect signs in a Google account again. Only a
    // switch shows the notice that the app password is gone.
    // A UI entry point is async void. See Load.
    private async void OnGoogleSignInClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not AccountCard card)
        {
            return;
        }

        int call                     = ++_googleCall;
        bool upgrade                 = !card.IsGoogle;
        HideError();
        GoogleUpgradedBar.Visibility = Visibility.Collapsed;
        GoogleWaitBar.Visibility     = Visibility.Visible;
        try
        {
            CoreEvent? result = await GoogleSignIn.RunAsync(card.Number);
            if (result?.State == "connected" && upgrade)
            {
                GoogleUpgradedBar.IsOpen     = true;
                GoogleUpgradedBar.Visibility = Visibility.Visible;
            }
            else if (result?.State == "error")
            {
                ShowError(result.Error?.Message ?? "Google sign-in didn't finish.");
            }
        }
        catch (CoreException ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            // A newer sign-in that canceled this one still waits.
            if (call == _googleCall)
            {
                GoogleWaitBar.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnGoogleCancelClick(object sender, RoutedEventArgs e) => GoogleSignIn.Cancel();

    // The signatures of an account, or null when the core cannot read them. Mail works without them.
    private static async Task<SignaturesReply?> SignaturesAsync(uint account)
    {
        try
        {
            return await CoreClient.CallAsync<SignaturesReply>(new SignaturesRequest(account));
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
            return null;
        }
    }

    // Gets the Gmail signatures again. The page shows the result.
    // A UI entry point is async void. See Load.
    private async void OnSignatureRefreshClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not AccountCard card)
        {
            return;
        }

        try
        {
            await CoreClient.CallAsync(new SignaturesRefreshRequest(card.Number));
        }
        catch (CoreException ex)
        {
            ShowError(ex.Message);
        }

        Load();
    }

    // The plain-text signature of an app-password account is saved when its box loses the focus.
    // A UI entry point is async void. See Load.
    private async void OnSignatureBoxLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox { Tag: AccountCard card } box || box.Text == card.SignatureText)
        {
            return;
        }

        try
        {
            await CoreClient.CallAsync(new SetSignatureTextRequest(card.Number, box.Text));
            card.SignatureText = box.Text;
        }
        catch (CoreException ex)
        {
            ShowError(ex.Message);
        }
    }

    // A switch that the user canceled and then finished in the browser still shows the notice. The cards are still
    // the ones from before the switch: the window reads the accounts again after this event.
    private void OnUnclaimedSignIn(CoreEvent result)
    {
        if (result.State == "connected" && AccountCards.ItemsSource is IEnumerable<AccountCard> cards
            && cards.Any(card => card.Number == result.Account && card.CanUpgrade))
        {
            GoogleUpgradedBar.IsOpen     = true;
            GoogleUpgradedBar.Visibility = Visibility.Visible;
        }
    }

    private void OnUpgradedClose(Microsoft.UI.Xaml.Controls.InfoBar sender, object args) => GoogleUpgradedBar.Visibility = Visibility.Collapsed;

    // A UI entry point is async void. See Load.
    private async void OnColorClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ColorSwatch swatch)
        {
            return;
        }

        try
        {
            await CoreClient.CallAsync(new SetAccountColorRequest(swatch.Account, swatch.Color));
        }
        catch (CoreException ex)
        {
            ShowError(ex.Message);
            return;
        }

        // Update the card in place, not with Load: a new card list makes new expanders, and the open one plays its
        // expand animation again.
        if (AccountCards.ItemsSource is IEnumerable<AccountCard> cards && cards.FirstOrDefault(card => card.Number == swatch.Account) is { } shown)
        {
            shown.SelectColor(swatch.Color);
        }

        AccountColorChanged?.Invoke();
    }

    // A closed bar still takes its margin and the column spacing, so it is collapsed while closed.
    private void ShowError(string message)
    {
        ErrorBar.Message    = message;
        ErrorBar.IsOpen     = true;
        ErrorBar.Visibility = Visibility.Visible;
    }

    private void HideError()
    {
        ErrorBar.IsOpen     = false;
        ErrorBar.Visibility = Visibility.Collapsed;
    }

    private void OnErrorClosed(Microsoft.UI.Xaml.Controls.InfoBar sender, Microsoft.UI.Xaml.Controls.InfoBarClosedEventArgs args) => HideError();
}

/// <summary>
/// The blocked senders of one account in Settings, under the name of the account.
/// </summary>
/// <param name="Account">The account.</param>
/// <param name="Email">The address of the account.</param>
/// <param name="Senders">The blocked senders, newest block first.</param>
public sealed partial record BlockedGroup(uint Account, string Email, IReadOnlyList<BlockedSender> Senders)
{
    /// <summary>Gets the AutomationId of the account name, such as <c>BlockedAccount_1</c>.</summary>
    public string HeaderId => $"BlockedAccount_{Account}";

    /// <summary>Gets or sets whether the account name shows: only when more than one account has blocked senders.</summary>
    public Visibility HeaderVisibility { get; set; } = Visibility.Collapsed;
}

/// <summary>
/// One blocked sender in Settings: the avatar, the name, the address and Unblock.
/// </summary>
public sealed partial class BlockedSender
{
    /// <summary>
    /// Makes the row of a sender.
    /// </summary>
    /// <param name="account">The account that blocked the sender.</param>
    /// <param name="item">The sender, as the core lists it.</param>
    internal BlockedSender(uint account, BlockedSenderItem item)
    {
        Account = account;
        Address = item.Address;
        Name    = item.Name.Length > 0 ? item.Name : item.Address;
    }

    /// <summary>Gets the account.</summary>
    public uint Account { get; }

    /// <summary>Gets the address.</summary>
    public string Address { get; }

    /// <summary>Gets the name, or the address when the sender has none.</summary>
    public string Name { get; }

    /// <summary>Gets the AutomationId of the name of the row, such as <c>BlockedSender_1_bob@example.com</c>.</summary>
    public string RowId => $"BlockedSender_{Account}_{Address}";

    /// <summary>Gets the AutomationId of Unblock, such as <c>Unblock_1_bob@example.com</c>.</summary>
    public string UnblockId => $"Unblock_{Account}_{Address}";

    /// <summary>Gets the avatar: the photo of the sender, or the initials.</summary>
    public UIElement Avatar => ContactCard.Avatar(Account, Name, Address, 32);
}

/// <summary>
/// Shows one account in Settings, as an expander: its avatar, its address and how it signs in in the header, and its
/// color palette, its Google sign-in and Sign out inside. An account whose store did not open shows its error and
/// Remove.
/// </summary>
public sealed partial class AccountCard : INotifyPropertyChanged
{
    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Moves the check mark to a color and paints the avatar ring with it, without a new card.
    /// </summary>
    /// <param name="color">The palette index.</param>
    internal void SelectColor(uint color)
    {
        foreach (ColorSwatch swatch in Swatches)
        {
            swatch.Selected = swatch.Color == color;
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Avatar)));
    }

    /// <summary>
    /// Creates the card of an account.
    /// </summary>
    /// <param name="account">The account of the core.</param>
    /// <param name="configured">True when the Google client is saved, so Sign in with Google works.</param>
    /// <param name="signatures">The signatures of the account, or null when they cannot be read.</param>
    internal AccountCard(Account account, bool configured, SignaturesReply? signatures)
    {
        NeedsSignatureScope = !account.Broken && account.IsGoogle && !account.NeedsReconnect && signatures?.State == "needs_scope";
        SignatureText       = signatures is { Source: "local", Items.Count: > 0 } ? signatures.Items[0].Text : "";
        SignaturePreview    = signatures switch
        {
            { Source: "gmail", State: "error", Error: { } error } => error,
            { Source: "gmail", Items.Count: > 0 } => (signatures.Items.FirstOrDefault(item => item.Default) ?? signatures.Items[0]).Text,
            _ => "",
        };
        Number         = account.Number;
        Configured     = configured;
        IsGoogle       = account.IsGoogle;
        NeedsReconnect = !account.Broken && account.NeedsReconnect;
        Status         = (account.IsGoogle ? "Google" : "App password")
            + (NeedsReconnect ? " · Needs sign-in" : account.Contacts == "connected" ? " · Contacts connected" : "");
        IsBroken     = account.Broken;
        Email        = account.Email.Length > 0 ? account.Email : $"Account {account.Number}";
        Error        = account.Error?.Message ?? "";
        ExpanderName = account.Email.Length == 0 && Error.Length > 0 ? Error : Email;
        Photo        = account.Photo;
        Swatches     = (ColorSwatch[])[.. Enumerable.Range(0, SummaryItem.ColorNames.Length).Select(color => new ColorSwatch(Number, (uint)color, (uint)color == account.Color))];
    }

    /// <summary>Gets the account number.</summary>
    internal uint Number { get; }

    /// <summary>Gets whether the store of the account did not open.</summary>
    public bool IsBroken { get; }

    /// <summary>Gets whether the account works.</summary>
    public bool IsHealthy => !IsBroken;

    /// <summary>Gets the address. A store that cannot be read has no address.</summary>
    public string Email { get; }

    /// <summary>Gets the error of a broken account.</summary>
    public string Error { get; }

    /// <summary>Gets the name of the expander for UI Automation: the address, or the error when there is no address.</summary>
    public string ExpanderName { get; }

    /// <summary>Gets the 24 px avatar of the account: its profile photo or its initials, in the ring of its color.</summary>
    public UIElement Avatar => AccountColors.Avatar(SummaryItem.PaletteBrush(Swatches.FirstOrDefault(swatch => swatch.Selected)?.Color ?? 0), Email, 24, Photo, $"AccountAvatar_{Number}", NeedsReconnect);

    /// <summary>Gets or sets whether the expander of the account is open.</summary>
    public bool IsExpanded { get; set; }

    /// <summary>Gets the text under the address: how the account signs in, or the error of a broken account.</summary>
    public string Summary => IsBroken ? Error : Status;

    /// <summary>Gets the AutomationId of <see cref="Summary"/>: the error or the sign-in state.</summary>
    public string SummaryId => IsBroken ? ErrorId : StatusId;

    /// <summary>Gets whether the Google sign-in row shows: to switch to Google, or to reconnect.</summary>
    public bool ShowsGoogleRow => CanUpgrade || NeedsReconnect;

    /// <summary>Gets the text of the Google sign-in row.</summary>
    public string GoogleDescription => NeedsReconnect ? "Sign in with Google again to get the mail of this account." : "";

    /// <summary>Gets the top line of the Sign out row: none when it is the first row, for an account that did not open.</summary>
    public Thickness SignOutBorder => new(0, IsBroken ? 0 : 1, 0, 0);

    /// <summary>Gets the AutomationId of the expander, such as <c>AccountExpander_1</c>.</summary>
    public string ExpanderId => $"AccountExpander_{Number}";

    /// <summary>Gets the card itself, for the Tag of its buttons.</summary>
    public object Self => this;

    /// <summary>Gets whether the Google client is saved.</summary>
    public bool Configured { get; }

    /// <summary>Gets whether the account signs in with Google.</summary>
    internal bool IsGoogle { get; }

    /// <summary>Gets whether a working app-password account can switch to Google sign-in.</summary>
    public bool CanUpgrade => IsHealthy && !IsGoogle;

    /// <summary>Gets whether the Google sign-in of the account stopped working.</summary>
    public bool NeedsReconnect { get; }

    /// <summary>Gets how the account signs in and its state, such as <c>Google · Contacts connected</c>.</summary>
    public string Status { get; }

    /// <summary>Gets the cached Google profile photo of the account, or null.</summary>
    internal string? Photo { get; }

    /// <summary>Gets the colors of the palette, with the color of the account selected.</summary>
    public IReadOnlyList<ColorSwatch> Swatches { get; }

    /// <summary>Gets the text of the button: Sign out, or Remove for a broken account.</summary>
    public string ButtonText => IsBroken ? "Remove" : "Sign out";

    /// <summary>Gets the AutomationId of the address, such as <c>AccountEmail_1</c>.</summary>
    public string EmailId => $"AccountEmail_{Number}";

    /// <summary>Gets the AutomationId of the error, such as <c>AccountError_1</c>.</summary>
    public string ErrorId => $"AccountError_{Number}";

    /// <summary>Gets the AutomationId of the button, such as <c>SignOutButton_1</c>.</summary>
    public string ButtonId => $"SignOutButton_{Number}";

    /// <summary>Gets the AutomationId of the sign-in state, such as <c>AccountStatus_1</c>.</summary>
    public string StatusId => $"AccountStatus_{Number}";

    /// <summary>Gets the AutomationId of Sign in with Google, such as <c>GoogleSignIn_1</c>.</summary>
    public string GoogleId => $"GoogleSignIn_{Number}";

    /// <summary>Gets the AutomationId of Reconnect, such as <c>Reconnect_1</c>.</summary>
    public string ReconnectId => $"Reconnect_{Number}";

    /// <summary>Gets the name of Sign in with Google for UI Automation, with the address.</summary>
    public string GoogleName => $"Sign in with Google, {Email}";

    /// <summary>Gets whether the Gmail signature row shows: a working Google account.</summary>
    public bool ShowsGmailSignature => IsHealthy && IsGoogle;

    /// <summary>Gets whether the signature box shows: a working app-password account.</summary>
    public bool ShowsLocalSignature => IsHealthy && !IsGoogle;

    /// <summary>Gets whether Google must grant one more permission before the Gmail signatures come.</summary>
    public bool NeedsSignatureScope { get; }

    /// <summary>Gets the text of the default Gmail signature, or the error text of the last failed fetch.</summary>
    public string SignaturePreview { get; }

    /// <summary>Gets or sets the saved plain-text signature of an app-password account.</summary>
    public string SignatureText { get; set; }

    /// <summary>Gets the AutomationId of the signature preview, such as <c>Signature_1</c>.</summary>
    public string SignatureId => $"Signature_{Number}";

    /// <summary>Gets the AutomationId of Refresh, such as <c>SignatureRefresh_1</c>.</summary>
    public string SignatureRefreshId => $"SignatureRefresh_{Number}";

    /// <summary>Gets the AutomationId of the signature box, such as <c>SignatureBox_1</c>.</summary>
    public string SignatureBoxId => $"SignatureBox_{Number}";

    /// <summary>Gets the AutomationId of the permission bar, such as <c>SignatureScopeBar_1</c>.</summary>
    public string SignatureScopeBarId => $"SignatureScopeBar_{Number}";

    /// <summary>Gets the AutomationId of Reconnect in the permission bar, such as <c>SignatureReconnect_1</c>.</summary>
    public string SignatureReconnectId => $"SignatureReconnect_{Number}";

    /// <summary>Gets the name of Reconnect for UI Automation, with the address.</summary>
    public string ReconnectName => $"Reconnect, {Email}";
}

/// <summary>
/// Shows one color of the palette on an account card.
/// </summary>
/// <param name="account">The account.</param>
/// <param name="color">The palette index, 0 to 9.</param>
/// <param name="selected">True when the account has this color.</param>
public sealed partial class ColorSwatch(uint account, uint color, bool selected) : INotifyPropertyChanged
{
    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Gets the account.</summary>
    internal uint Account { get; } = account;

    /// <summary>Gets the palette index.</summary>
    internal uint Color { get; } = color;

    /// <summary>
    /// Gets or sets whether the account has this color. A change moves the check mark in place: the card is not
    /// made again, so its expander plays no animation.
    /// </summary>
    public bool Selected
    {
        get;
        set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
        }
    } = selected;

    /// <summary>Gets the brush of the color.</summary>
    public Brush Brush => SummaryItem.PaletteBrush(Color);

    /// <summary>Gets the name of the color, such as <c>Blue</c>.</summary>
    public string Name => SummaryItem.ColorNames[Color];

    /// <summary>Gets the state for UI Automation: <c>Selected</c> for the color of the account.</summary>
    public string Status => Selected ? "Selected" : "";

    /// <summary>Gets the AutomationId, such as <c>AccountColor_1_5</c>.</summary>
    public string Id => $"AccountColor_{Account}_{Color}";
}
