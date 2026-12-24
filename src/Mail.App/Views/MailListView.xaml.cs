using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using Mail.App.Core;
using Mail.App.Windowing;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Mail.App.Views;

/// <summary>
/// Shows the list column: the page title with its scope (and Back on a group page), the sync errors (only while there is
/// one) and the threads of one view or of a search. The title bar holds the search box.
/// </summary>
/// <remarks>
/// <para>
/// The Smart Inbox shows Pinned and Priority as tinted blocks, then the People rows by date. Notifications and
/// Newsletters are bundles: one row each, at the date of its newest mail. A click on a bundle row raises
/// <see cref="BundleRequested"/>, and the window shows the bundle as its own page (see <see cref="ShowSection"/>). Each section
/// except Pinned has Sweep. Other views and search group their rows by date. While the Gatekeeper holds mail back, a
/// row of new-sender cards shows above the Smart Inbox.
/// </para>
/// <para>
/// Each <c>changed</c> event and each action asks for a reload. The requests wait on the dispatcher at low priority,
/// so a burst of events causes one load. A load that the list asks for during a load runs once after it. A load
/// changes the rows in place: a row that did not change keeps its object and its container, so a click during a load
/// is not lost. After an action removes the selected row, the row in its place becomes selected, as in Spark.
/// </para>
/// <para>
/// Each action that the core can undo raises <see cref="UndoOffered"/>, so the window shows the undo toast.
/// </para>
/// <para>
/// In list mode (see <see cref="ShowListMode"/>) the list fills the island. A selection does not open a row there: a
/// click, Enter or O raises <see cref="ThreadPageRequested"/>, and the window shows the conversation as its own page.
/// </para>
/// </remarks>
public sealed partial class MailListView : UserControl
{
    private static readonly string[] SectionOrder = ["pinned", "priority", "people", "notifications", "newsletters"];

    private const int VkShift = 0x10;

    private readonly ObservableCollection<ListGroup> _groups = [];
    private readonly Dictionary<object, string> _chrome = [];
    private readonly HashSet<(uint Account, long ThreadId)> _checked = [];
    private readonly DispatcherTimer _errorTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _dayTimer   = new();

    private readonly SortedDictionary<uint, CoreError> _syncErrors = [];

    private string _view  = NavItems.Smart;
    private string _query = "";
    private uint? _scope;
    private string? _section;
    private (uint Account, long ThreadId)? _selectedThread;
    private (uint Account, long ThreadId)? _openThread;

    private (double Offset, (uint Account, long ThreadId)? Row, string? Bundle)? _pendingPlace;

    // The thread that an undo brought back, and the last load that started before it. See ShowAgain.
    private ((uint Account, long ThreadId) Thread, int After)? _broughtBack;

    // True when the list had the focus as a bundle page opened, so the load of the page gives it back.
    private bool _focusOnLoad;
    private List<SummaryItem> _rows = [];

    // The rows of the whole view, also those that a bundle page does not show. _rows holds the same objects.
    private List<SummaryItem> _viewRows = [];

    // In the split view a bundle page keeps the open thread in the reader, also when the page does not list it.
    private bool _keepOpenThread;
    private readonly ObservableCollection<NewSenderItem> _newSenders = [];
    private (string View, string Query, uint? Account, string? Section)? _shownList;
    private int? _fallbackIndex;
    private bool _fallbackOpens;
    private ListViewItem? _focusedRow;

    // The row under the pointer, the only row that shows its quick actions.
    private Grid? _hoverRow;

    // The header under the pointer, the only header that shows "Mark all as done" for the pointer.
    private FrameworkElement? _hoverHeader;
    private (uint Account, long ThreadId)? _currentThread;
    private string? _actionError;
    private bool _rebuilding;
    private bool _loading;
    private bool _loadAgain;
    private bool _reloadQueued;
    private bool _listMode;

    /// <summary>
    /// Creates the list. It follows the core events for the life of the app.
    /// </summary>
    public MailListView()
    {
        InitializeComponent();
        // A wheel over the title or the header scrolls the list. Wheels over the list never bubble here.
        ListRoot.PointerWheelChanged += (_, e) => HorizontalScroll.ForwardWheel(FindScroller(List), e);
        List.ItemsSource = new CollectionViewSource { IsSourceGrouped = true, Source = _groups }.View;
        GatekeeperSenders.ItemsSource = _newSenders;

        _errorTimer.Tick += (_, _) =>
        {
            _errorTimer.Stop();
            _actionError = null;
            ShowSyncErrors();
        };

        // The row dates are relative to today, so the list loads again after midnight.
        _dayTimer.Tick += (_, _) =>
        {
            StartDayTimer();
            RequestReload();
        };
        StartDayTimer();

        List.ContainerContentChanging += OnContainerContentChanging;
        List.PreviewKeyDown           += OnListPreviewKeyDown;
        List.GotFocus                 += (_, _) => FollowFocus();
        List.LostFocus                += (_, _) => FollowFocus();
        List.Loaded                   += (_, _) => FollowScroll();
        CoreClient.EventRaised += OnCoreEvent;

        // The quick actions of the hovered row take the colors of the new theme.
        ActualThemeChanged += (_, _) =>
        {
            if (_hoverRow is { } row)
            {
                ShowRowActions(row, show: true);
            }
        };
    }

    /// <summary>
    /// Occurs when a thread opens, with its row, or with null when no thread is selected.
    /// </summary>
    internal event Action<SummaryItem?>? ThreadOpened;

    /// <summary>
    /// Occurs in list mode when the user opens a row: a click, Enter or O. The window shows the thread as its own page.
    /// </summary>
    internal event Action<SummaryItem>? ThreadPageRequested;

    /// <summary>
    /// Occurs when the user opens a row of the Drafts view: a click, Enter or O. The window opens the draft in the
    /// compose pane.
    /// </summary>
    internal event Action<SummaryItem>? DraftRequested;

    /// <summary>
    /// Gets the view that the list shows, such as <c>smart</c>.
    /// </summary>
    internal string View => _view;

    /// <summary>
    /// Gets the row of the thread that the split view has open, or null.
    /// </summary>
    internal SummaryItem? OpenThreadRow => _viewRows.FirstOrDefault(row => row.ThreadKey == _openThread);

    /// <summary>
    /// Occurs when the user opens a bundle row, with its section, such as <c>notifications</c>. The window shows the
    /// bundle as its own page.
    /// </summary>
    internal event Action<string>? BundleRequested;

    /// <summary>
    /// Gets the place of the list: the scroll offset, and the row or the bundle row with the focus or the selection.
    /// </summary>
    internal (double Offset, (uint Account, long ThreadId)? Row, string? Bundle) Place =>
        (FindScroller(List)?.VerticalOffset ?? 0,
         FocusedRow()?.Content is SummaryItem focused ? focused.ThreadKey : SelectedRow?.ThreadKey,
         ((FocusedRow()?.Content ?? List.SelectedItem) as BundleItem)?.Section);

    /// <summary>
    /// Gets whether the rows on screen come from a load of the view, the search, the account and the bundle that the
    /// list shows now. Between a change and its load the rows are those of the list before.
    /// </summary>
    internal bool IsCurrent => _shownList == (_view, _query, _scope, _section);

    /// <summary>
    /// Occurs after a load that keeps the open thread, with its new row. The marks of the row, such as Pinned, can
    /// change.
    /// </summary>
    internal event Action<SummaryItem>? OpenRowRefreshed;

    /// <summary>
    /// Occurs when the user asks to sign in again after a sync failed with an <c>auth</c> error, with the account.
    /// </summary>
    internal event Action<uint>? SignInAgainRequested;

    /// <summary>
    /// Occurs when the user clicks Change label in the hover strip of a row, with the row. The window shows the label
    /// picker of the command bar.
    /// </summary>
    internal event Action<SummaryItem>? LabelPickerRequested;

    /// <summary>
    /// Occurs when the user clicks "New senders" above the Smart Inbox.
    /// </summary>
    internal event Action? NewSendersRequested;

    /// <summary>
    /// Occurs after each load with the title of the view, or <c>Search</c> during a search, and its glyph.
    /// </summary>
    internal event Action<string, string>? TitleChanged;

    /// <summary>
    /// Occurs when the user presses Back left of the title of a group page.
    /// </summary>
    internal event Action? BackRequested;

    /// <summary>
    /// Occurs after an action of the list or the top bar ran, also after a failed one. A label can lose its last thread.
    /// </summary>
    internal event Action? ActionCompleted;

    /// <summary>
    /// Gets the count of the loads that started.
    /// </summary>
    internal int LoadStarts { get; private set; }

    /// <summary>
    /// Gets the number (see <see cref="LoadStarts"/>) of the load whose rows show now.
    /// </summary>
    internal int ShownLoad { get; private set; }

    /// <summary>
    /// Occurs when an action on rows starts, before the list loads again, with the rows of the action.
    /// </summary>
    internal event Action<IReadOnlyList<SummaryItem>>? ActionStarted;

    /// <summary>
    /// Occurs after each load, when the rows show. A row that a kept draft belongs to can be gone.
    /// </summary>
    internal event Action? RowsShown;

    /// <summary>
    /// Occurs after an action that the core can undo, with the text of the toast and the undo tokens. Accept all
    /// and Block all of two accounts give one token for each account. The thread is the one that left the list, which
    /// the undo shows again, or null.
    /// </summary>
    internal event Action<string, IReadOnlyList<ulong>, long, (uint Account, long ThreadId)?>? UndoOffered;

    /// <summary>
    /// Shows a view and clears the search.
    /// </summary>
    /// <param name="view">The view name of the core, such as <c>smart</c>, or a label view.</param>
    internal void ShowView(string view)
    {
        _view  = view;
        _query = "";
#if EnableTestHooks
        _switchClock.Restart();
#endif
        CloseThread();
        RequestReload();
    }

    /// <summary>
    /// Shows the mail of one account in every view, or of all accounts merged. The view and the search stay.
    /// </summary>
    /// <param name="account">The account, or null for all accounts.</param>
    internal void ShowScope(uint? account)
    {
        if (account == _scope)
        {
            return;
        }

        _scope = account;
        CloseThread();
        RequestReload();
    }

    /// <summary>
    /// Follows a change of the accounts: drops the sync state of accounts that are gone, and loads the rows again, so
    /// the account rings show, hide or take a new color. See <see cref="AccountColors"/>.
    /// </summary>
    internal void AccountsChanged()
    {
        foreach (uint gone in _syncErrors.Keys.Where(account => !AccountColors.Accounts.Any(a => a.Number == account)).ToList())
        {
            _ = _syncErrors.Remove(gone);
        }

        ShowSyncErrors();

        RequestReload();
    }

    /// <summary>
    /// Gets the selected row, or null. The shortcuts and the command bar act on it.
    /// </summary>
    /// <remarks>While X selects rows, it is the row with the focus, or the row that had it last.</remarks>
    internal SummaryItem? SelectedRow => Selecting
        ? FocusedRow()?.Content as SummaryItem ?? _rows.FirstOrDefault(row => row.ThreadKey == _currentThread) ?? List.SelectedItem as SummaryItem
        : List.SelectedItem as SummaryItem;

    // X switches the list to the native multiple selection, with its check boxes.
    private bool Selecting => List.SelectionMode == ListViewSelectionMode.Multiple;

    /// <summary>
    /// Gets the sections on screen that have Sweep, such as <c>people</c>. Only the Smart Inbox has sections.
    /// </summary>
    internal IEnumerable<string> SweepSections =>
        SectionOrder.Where(section => section != "pinned" && _rows.Any(row => row.InCard && row.Summary.Section == section));

    /// <summary>
    /// Tells whether the row of a thread is in the list on screen. A kept draft can outlive its row.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <returns>True when the list shows the row.</returns>
    internal bool Contains(SummaryItem row) => FindRow(row.ThreadKey) is not null;

    /// <summary>
    /// Finds the row of a thread in the last load of the view, also a row that a bundle row holds or that a bundle page
    /// does not show.
    /// </summary>
    /// <param name="key">The account and the Gmail thread ID.</param>
    /// <returns>The row, or null.</returns>
    internal SummaryItem? FindRow((uint Account, long ThreadId) key) => _viewRows.FirstOrDefault(row => row.ThreadKey == key);

    /// <summary>
    /// Shows only the rows of one bundle of the Smart Inbox, by date, as the page of the bundle does. Null shows the
    /// whole view again. The list then has the AutomationId <c>Page.Bundle_&lt;section&gt;</c>.
    /// </summary>
    /// <param name="section">The section, such as <c>notifications</c>, or null.</param>
    internal void ShowSection(string? section)
    {
        if (section == _section)
        {
            return;
        }

        _section = section;
        // Enter on a bundle row opens its page: the focus goes on in the new list, not to the next control.
        _focusOnLoad = FocusedRow() is not null;
        AutomationProperties.SetAutomationId(ListRoot, section is null ? "" : "Page.Bundle_" + section);
        if (_listMode)
        {
            CloseThread();
        }
        else
        {
            // The split view keeps its reader, as the spec says for bundle pages.
            _fallbackIndex  = null;
            _keepOpenThread = _openThread is not null;
        }

        RequestReload();
    }

    /// <summary>
    /// Shows a place of the list again, as Back does: the scroll offset, and the row or the bundle row selected and
    /// focused. A list that still loads shows the place after the load.
    /// </summary>
    /// <param name="offset">The scroll offset.</param>
    /// <param name="row">The row, or null.</param>
    /// <param name="bundle">The section of the bundle row, or null. It goes before the row.</param>
    internal void RestorePlace(double offset, (uint Account, long ThreadId)? row, string? bundle)
    {
        _pendingPlace = (offset, row, bundle);
        if (IsCurrent)
        {
            _ = XamlHost.Dispatcher.TryEnqueue(DispatcherQueuePriority.Low, ApplyPlace);
        }
    }

    /// <summary>
    /// Shows a thread that an undo brought back: the next load selects its row, and the split view opens it.
    /// </summary>
    /// <param name="thread">The account and the Gmail thread ID.</param>
    internal void ShowAgain((uint Account, long ThreadId) thread)
    {
        _broughtBack = (thread, LoadStarts);
        RequestReload();
    }

    // Selects and focuses the row of the place, and scrolls to its offset. In list mode the selection opens nothing.
    private void ApplyPlace()
    {
        if (_pendingPlace is not { } place)
        {
            return;
        }

        _pendingPlace = null;
        int index     = place.Bundle is { } bundle ? IndexOfBundle(bundle) : IndexOfThread(place.Row);
        if (index >= 0)
        {
            _rebuilding = _listMode;
            try
            {
                List.SelectedIndex = index;
            }
            finally
            {
                _rebuilding = false;
            }

            _selectedThread = place.Row;
        }

        List.UpdateLayout();
        _ = FindScroller(List)?.ChangeView(null, place.Offset, null, disableAnimation: true);
        List.UpdateLayout();
        if (index >= 0)
        {
            RestoreFocus();
        }
        else
        {
            // The row is gone, such as after Trash on its page. The focus stays in the list, not in the search box.
            _ = InputMode.Focus(List);
        }
    }

    /// <summary>
    /// Gives the thread row under a row of the list, else the row above it. Bundle rows and the rows of the action do
    /// not count.
    /// </summary>
    /// <param name="row">The row, such as the thread of a page.</param>
    /// <param name="leaving">The rows that the action takes out of the list.</param>
    /// <returns>The row, or null when the list has no other thread row or does not have the row.</returns>
    internal SummaryItem? NextRowAfter(SummaryItem row, IReadOnlyList<SummaryItem> leaving)
    {
        List<SummaryItem> items = [.. List.Items.OfType<SummaryItem>().Where(item => item.ThreadKey == row.ThreadKey || leaving.All(gone => gone.ThreadKey != item.ThreadKey))];
        int at                  = items.FindIndex(item => item.ThreadKey == row.ThreadKey);
        return at < 0 ? null : items.ElementAtOrDefault(at + 1) ?? items.ElementAtOrDefault(at - 1);
    }

    /// <summary>
    /// Selects the next (1) or the previous (-1) row.
    /// </summary>
    /// <param name="step">1 or -1.</param>
    internal void Step(int step) => MoveSelection(step);

    /// <summary>
    /// Opens the focused or selected row, or the page of the focused or selected bundle row, as Enter and O do.
    /// </summary>
    internal void OpenSelected()
    {
        switch (Selecting ? SelectedRow : FocusedRow()?.Content ?? List.SelectedItem)
        {
            case SummaryItem row:
                OpenRow(row);
                break;
            case BundleItem bundle:
                OpenBundle(bundle);
                break;
        }
    }

    /// <summary>
    /// Goes back to the list: it clears the rows that X selected, or puts the focus on the selected row.
    /// </summary>
    /// <returns>True when there was something to go back from.</returns>
    internal bool Back()
    {
        if (Selecting)
        {
            _checked.Clear();
            ShowChecks();
            return true;
        }

        if (List.SelectedIndex < 0 || FocusedRow() is not null)
        {
            return false;
        }

        RestoreFocus();
        return true;
    }

    /// <summary>
    /// Selects or clears the current row for the next action, as X does. The list then shows its native check boxes,
    /// and the actions of the list apply to every selected row. The last cleared row ends the multiple selection.
    /// </summary>
    internal void ToggleChecked()
    {
        if (SelectedRow is not { } row)
        {
            return;
        }

        if (!_checked.Remove(row.ThreadKey))
        {
            _ = _checked.Add(row.ThreadKey);
        }

        ShowChecks();
    }

    // Shows the rows that X selected as the selection of the list. No rows give the single selection back, on the row
    // of the reader.
    private void ShowChecks()
    {
        _rebuilding = true;
        try
        {
            if (_checked.Count == 0)
            {
                if (Selecting)
                {
                    List.SelectionMode = ListViewSelectionMode.Single;
                    List.SelectedIndex = IndexOfThread(_selectedThread);
                }

                return;
            }

            List.SelectionMode = ListViewSelectionMode.Multiple;
            List.SelectedItems.Clear();
            foreach (SummaryItem row in List.Items.OfType<SummaryItem>().Where(row => _checked.Contains(row.ThreadKey)))
            {
                List.SelectedItems.Add(row);
            }
        }
        finally
        {
            _rebuilding = false;
        }
    }

    /// <summary>
    /// Runs an action of the core on the selected rows, or on a row when none is selected with X.
    /// </summary>
    /// <param name="action">The action of the core, such as <c>mark_read</c>.</param>
    /// <param name="row">The row.</param>
    internal void RunOnSelection(string action, SummaryItem row) => Run(action, Targets(row));

    /// <summary>
    /// Runs an action of the core on one message that need not show in the list, such as Done from a notification.
    /// It gives the same undo toast as the list.
    /// </summary>
    /// <param name="action">The action of the core, such as <c>archive</c>.</param>
    /// <param name="account">The account of the message.</param>
    /// <param name="id">The message ID.</param>
    /// <returns>The call of the core. It throws a <see cref="CoreException"/> when the core refused the action.</returns>
    internal Task RunOnMessage(string action, uint account, long id)
    {
        Task<UndoReply?> call = CoreClient.CallAsync<UndoReply>(new ActionRequest(account, action, (long[])[id]));
        Offer(ActionText(action), null, call);
        return call;
    }

    /// <summary>
    /// Snoozes the selected rows, or a row when none is selected with X.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="at">The local end of the snooze.</param>
    internal void Snooze(SummaryItem row, DateTime at) => Run("snooze", Targets(row), new DateTimeOffset(at).ToUnixTimeSeconds());

    /// <summary>
    /// Moves the selected rows, or a row when none is selected with X, to a label, as the Move of Gmail.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="label">The user label.</param>
    internal void MoveTo(SummaryItem row, string label)
    {
        List<SummaryItem> rows = Targets(row);
        KeepPlace(rows);
        Offer($"Moved to {label}", ThreadOf(rows), [.. rows.GroupBy(item => item.Summary.Account).Select(account =>
            CoreClient.CallAsync<UndoReply>(new MoveRequest(account.Key, account.Select(item => item.Id).ToArray(), label)))]);
    }

    /// <summary>
    /// Sweeps what the selected row belongs to, as Ctrl+Shift+E does: the section of a bundle row or of a Priority row,
    /// or the date group of a row of the timeline. Pinned has no sweep.
    /// </summary>
    internal void SweepSelectedCard()
    {
        if (List.SelectedItem is BundleItem bundle)
        {
            Sweep(bundle.Section);
        }
        else if (SelectedRow is { } row && _groups.FirstOrDefault(group => group.IsDate && group.Contains(row)) is { CanSweep: true } day)
        {
            SweepGroup(day);
        }
        else if (SelectedRow is { InCard: true, Summary.Section: { } section } && section != "pinned")
        {
            Sweep(section);
        }
    }

    /// <summary>
    /// Runs a quick action on a row: <c>archive</c> (or move to inbox in Done), <c>priority</c> (or remove priority),
    /// <c>read</c> (mark read or unread), <c>pin</c> (or unpin), <c>label</c> (raises <see cref="LabelPickerRequested"/>),
    /// <c>snooze</c> (shows the snooze menu) or <c>trash</c>. The reader uses it too, so the list keeps its selected and
    /// open thread.
    /// </summary>
    /// <param name="action">The quick action.</param>
    /// <param name="row">The row.</param>
    /// <param name="target">The element under which the snooze menu shows.</param>
    internal void RunRowAction(string action, SummaryItem row, FrameworkElement target)
    {
        List<SummaryItem> rows = Targets(row);
        switch (action)
        {
            case "archive":
                Run(row.MovesToInbox ? "move_to_inbox" : "archive", rows);
                break;
            case "priority":
                Run(rows.Any(item => !item.Summary.Priority) ? "priority" : "unpriority", rows);
                break;
            case "read":
                Run(rows.Any(item => item.Unread) ? "mark_read" : "mark_unread", rows);
                break;
            case "pin":
                Run(rows.Any(item => !item.Pinned) ? "pin" : "unpin", rows);
                break;
            case "label":
                LabelPickerRequested?.Invoke(row);
                break;
            case "snooze":
                ShowSnoozeMenu(rows, target);
                break;
            default:
                Run(action, rows);
                break;
        }
    }

    // =========================================================================
    // LOADING
    // =========================================================================

    /// <summary>
    /// Asks for one load at low priority, so the events that are already in the queue join this request. The window
    /// asks after a change of a setting that changes the list, such as the Gatekeeper.
    /// </summary>
    internal void RequestReload()
    {
        if (_reloadQueued)
        {
            return;
        }

        _reloadQueued = true;
        _ = XamlHost.Dispatcher.TryEnqueue(DispatcherQueuePriority.Low, Reload);
    }

    // A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    // App.OnEscapedException then logs it.
    private async void Reload()
    {
        _reloadQueued = false;
        if (_loading)
        {
            _loadAgain = true;
            return;
        }

        _loading = true;
        try
        {
            do
            {
                _loadAgain = false;
                await LoadAsync();
            }
            while (_loadAgain);
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task LoadAsync()
    {
        int load = ++LoadStarts;
        string view   = _view;
        string query  = _query;
        uint? account   = _scope;
        string? section = _section;
        bool smart      = view == NavItems.Smart && query.Length == 0 && section is null;
        ListReply? reply;
        ListReply? newSenders = null;
        try
        {
#if EnableTestHooks
            if (section is not null && TestHooks.FailBundleLoad && !_bundleLoadFailed)
            {
                _bundleLoadFailed = true;
                throw new CoreException("storage", "Test: the bundle page did not load.");
            }
#endif
            reply = await FetchAsync(view, query, account);
            if (smart && reply?.NewSenders > 0)
            {
                newSenders = await CoreClient.CallAsync<ListReply>(new ListRequest(NavItems.NewSenders, account));
            }
        }
        catch (CoreException ex)
        {
            // The focus of an opened bundle page goes back only with its own load. A later reload must not take the
            // focus, such as from Compose.
            _focusOnLoad = false;
            ShowActionError(ex.Message);
            return;
        }

        // A newer view or search started during the call. Its load follows.
        if (reply is null || view != _view || query != _query || account != _scope || section != _section)
        {
            _loadAgain = true;
            return;
        }

        _viewRows    = [.. reply.Items.Select(summary => new SummaryItem(summary, query.Length > 0 ? "search" : view))];
        _rows        = [.. _viewRows.Where(row => section is null || row.Summary.Section == section)];
        _checked.IntersectWith(_rows.Select(row => row.ThreadKey));

        bool newList = _shownList != (view, query, account, section);
        _shownList   = (view, query, account, section);
        SetHoverHeader(null);
        ShownLoad = load;
        ShowRows(smart ? Cards(_rows) : DateGroups(_rows, sweep: section is not null), newList);
        ShowNewSenders(newSenders?.Items ?? []);
        ShowHeader(view, query, section, _rows.Count == 0);
#if EnableTestHooks
        ShowSettled();
#endif
    }

    /// <summary>
    /// Asks the core for the rows of a view or of a search, as the list loads them.
    /// </summary>
    /// <param name="view">The view, such as <c>smart</c>, or a label view.</param>
    /// <param name="query">The search text, or an empty string.</param>
    /// <param name="account">The account, or null for all accounts.</param>
    /// <returns>The rows. It throws a <see cref="CoreException"/> when the call failed.</returns>
    internal static async Task<ListReply?> FetchAsync(string view, string query, uint? account) =>
        query.Length > 0 ? await CoreClient.CallAsync<ListReply>(new SearchRequest(new SearchView(query), account))
        : NavItems.LabelOf(view) is { } label ? await CoreClient.CallAsync<ListReply>(new LabelListRequest(new LabelView(label), account))
        : await CoreClient.CallAsync<ListReply>(new ListRequest(view, account));

#if EnableTestHooks
    private bool _bundleLoadFailed;
    private readonly Stopwatch _switchClock = new();
    private int _loads;

    // Test hook: the item status of the list counts the loads that the list showed, so a UI test can wait for the
    // load after a change instead of a fixed time. loads.txt has the same count for a list that a thread page hides. After a view switch the log gets the time from the switch to the
    // first layout of the new rows.
    private void ShowSettled()
    {
        AutomationProperties.SetItemStatus(List, $"Loads {++_loads}");
        TestHooks.Record("loads.txt", _loads.ToString(CultureInfo.InvariantCulture), append: false);
        if (!_switchClock.IsRunning)
        {
            return;
        }

        void OnLayout(object? sender, object e)
        {
            List.LayoutUpdated -= OnLayout;
            AppLog.Note($"View switch: {_switchClock.ElapsedMilliseconds} ms from the switch to the first layout of the rows.");
            _switchClock.Reset();
        }

        List.LayoutUpdated += OnLayout;
    }
#endif

    // Puts Pinned and Priority in their blocks, then one timeline of date groups, as Spark does. A bundle row shows once,
    // in the date group of its newest row, after the People rows of that group. Each date group has Mark all as done
    // for its own rows.
    private static List<ListGroup> Cards(List<SummaryItem> rows)
    {
        var groups = new List<ListGroup>();
        foreach (string section in (string[])["pinned", "priority"])
        {
            ListGroup group = ListGroup.Card(section);
            foreach (SummaryItem row in rows.Where(row => row.Summary.Section == section))
            {
                group.Add(row);
            }

            if (group.Count > 0)
            {
                groups.Add(group);
            }
        }

        DateTime today = TestHooks.Today;
        string Day(long date) => ListGroup.DateLabel(DateTimeOffset.FromUnixTimeSeconds(date).LocalDateTime, today);

        var entries = new List<(string Day, long Date, int Order, List<object> Items)>();
        entries.AddRange(rows.Where(row => row.Summary.Section == "people").Select(row => (Day(row.Summary.Date), row.Summary.Date, 0, new List<object> { row })));
        foreach (string section in (string[])["notifications", "newsletters"])
        {
            List<SummaryItem> members = [.. rows.Where(row => row.Summary.Section == section)];
            if (members.Count > 0)
            {
                var bundle = new BundleItem(section, members);
                entries.Add((Day(bundle.Date), bundle.Date, section == "notifications" ? 1 : 2, [bundle]));
            }
        }

        // As in Spark (Spark order 2): in its date group a bundle comes after the threads, Notifications before
        // Newsletters, whatever the time of its newest member.
        foreach (IGrouping<string, (string Day, long Date, int Order, List<object> Items)> day in entries.GroupBy(entry => entry.Day).OrderByDescending(day => day.Max(entry => entry.Date)))
        {
            ListGroup group = ListGroup.Date(day.Key, sweep: true);
            foreach (object item in day.OrderBy(entry => entry.Order).ThenByDescending(entry => entry.Date).SelectMany(entry => entry.Items))
            {
                group.Add(item);
            }

            groups.Add(group);
        }

        return groups;
    }

    // Groups the rows by date, in the order of the rows.
    // A bundle page has Mark all as done on each date group, as the date groups of the Smart Inbox do.
    private static List<ListGroup> DateGroups(List<SummaryItem> rows, bool sweep = false)
    {
        DateTime today = TestHooks.Today;
        var groups     = new List<ListGroup>();
        foreach (IGrouping<string, SummaryItem> rowsOfDay in rows.GroupBy(row => ListGroup.DateLabel(DateTimeOffset.FromUnixTimeSeconds(row.Summary.Date).LocalDateTime, today)))
        {
            ListGroup group = ListGroup.Date(rowsOfDay.Key, sweep);
            foreach (SummaryItem row in rowsOfDay)
            {
                group.Add(row);
            }

            groups.Add(group);
        }

        return groups;
    }

    // Changes a list in place to match a newer list. An item whose key stays keeps its object while it did not change,
    // so the list keeps its container. Items that go are removed first, so the search for a kept item usually finds it
    // at its place.
    // ponytail: O(n²) when many rows change their order at once; a key-to-index map if lists get that large.
    private static void Merge<T>(ObservableCollection<T> target, List<T> source, Func<T, object> key, Func<T, T, bool> keep)
    {
        HashSet<object> keys = [.. source.Select(key)];
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!keys.Contains(key(target[i])))
            {
                target.RemoveAt(i);
            }
        }

        for (int i = 0; i < source.Count; i++)
        {
            object wanted = key(source[i]);
            int found     = -1;
            for (int j = i; j < target.Count && found < 0; j++)
            {
                found = key(target[j]).Equals(wanted) ? j : -1;
            }

            if (found < 0)
            {
                target.Insert(i, source[i]);
                continue;
            }

            if (found != i)
            {
                target.Move(found, i);
            }

            if (!keep(target[i], source[i]))
            {
                target[i] = source[i];
            }
        }
    }

    private static object ItemKey(object item) => item switch
    {
        SummaryItem row  => row.ThreadKey,
        BundleItem bundle => "bundle:" + bundle.Section,
        _                => item,
    };

    // A kept row takes the values of the newer load in place, so it keeps its container, its selection and its
    // focus. The container names come from the item, so they change with it.
    private bool KeepItem(object old, object other)
    {
        switch (old, other)
        {
            case (SummaryItem a, SummaryItem b):
                if (!a.SameAs(b))
                {
                    a.Update(b);
                    if (List.ContainerFromItem(a) is DependencyObject container)
                    {
                        NameContainer(container, a);
                    }
                }

                return true;
            case (BundleItem a, BundleItem b):
                return a.SameAs(b);
            default:
                return false;
        }
    }

    // Changes the rows in place and keeps the selected thread and the keyboard focus. When an action removed the
    // selected row, the row in its place becomes selected. It opens only after an action.
    // Accept and open opens the row of the sender when it comes.
    private void ShowRows(List<ListGroup> groups, bool newList)
    {
        // Read the live focus. _focusedRow follows LostFocus, which comes later, so a reload that ends just after
        // compose took the focus would put the focus back on the row.
        bool hadFocus = FocusedRow() is not null || _focusOnLoad;
        _focusOnLoad  = false;
        _rebuilding   = true;
        bool again    = false;
        try
        {
            // A merge at the top shows new rows at the top, and the list stays at the top. Scrolled down, the rows on
            // screen stay where they are. A new list keeps the default.
            bool merge = !(newList || _groups.Count == 0 || groups.Count == 0);
            // As<T> asks the COM object for the type, as the XAML compiler does, so a root that CsWinRT gives as its
            // base type (AOT) still works. A type test with "is" could fail there without an error.
            if (List.ItemsPanelRoot is { } root)
            {
                WinRT.CastExtensions.As<ItemsStackPanel>(root).ItemsUpdatingScrollMode = merge && FindScroller(List)?.VerticalOffset < 1 ? ItemsUpdatingScrollMode.KeepScrollOffset : ItemsUpdatingScrollMode.KeepItemsInView;
            }

            // Another view, search or account shares few rows with the list on screen. A merge of 1,000 rows would be
            // slow, so the list takes the new groups at once. An empty list also takes or gives its groups at once:
            // the grouped ListView crashes (access violation) when a merge removes the last group and a later merge
            // inserts a group, such as Undo after Mark all as done on a bundle page.
            if (!merge)
            {
                _groups.Clear();
                foreach (ListGroup group in groups)
                {
                    _groups.Add(group);
                }
            }
            else
            {
                Merge(_groups, groups, group => group.Key, (old, other) =>
                {
                    Merge(old, [.. other], ItemKey, KeepItem);
                    return true;
                });
            }

            ShowCardChrome();

            // A place that waits for this load stays, also when the selection closes the thread.
            var place = _pendingPlace;
            again     = SelectBroughtBack();
            if (!again)
            {
                SelectAfterLoad();
            }

            _pendingPlace = place;
        }
        finally
        {
            _rebuilding = false;
        }

        // A kept row keeps its focus. A removed or changed row loses it, so the selected row gets it. The layout
        // makes the container of a changed row at once, so a key press that comes next finds the focus on it.
        if (hadFocus && (again || FocusedRow() is null))
        {
            List.UpdateLayout();
            RestoreFocus();
        }

        if (Selecting)
        {
            ShowChecks();
        }

        RowsShown?.Invoke();
        if (_pendingPlace is not null)
        {
            ApplyPlace();
        }
    }

    // Selects the thread that an undo brought back, and opens it in the split view. A view without its row, or a multiple
    // selection, stays as it is.
    private bool SelectBroughtBack()
    {
        if (_broughtBack is not { } back || ShownLoad <= back.After)
        {
            return false;
        }

        _broughtBack = null;
        int index    = IndexOfThread(back.Thread);
        if (index < 0 || Selecting)
        {
            return false;
        }

        _fallbackIndex     = null;
        _selectedThread    = back.Thread;
        List.SelectedIndex = index;
        List.ScrollIntoView(List.SelectedItem);
        if (!_listMode)
        {
            Open((SummaryItem)List.Items[index]);
        }

        return true;
    }

    // Selects the row of the selected thread again, or the row in the place of a removed one. An arrow key or Back
    // can rest on a bundle row: it stays selected while the open thread is in the list, or while no thread is open.
    private void SelectAfterLoad()
    {
        if (_fallbackIndex is null && List.SelectedItem is BundleItem)
        {
            int openIndex = IndexOfThread(_openThread);
            if (openIndex >= 0)
            {
                OpenRowRefreshed?.Invoke((SummaryItem)List.Items[openIndex]);
                return;
            }

            if (_openThread is null)
            {
                return;
            }
        }

        int index = IndexOfThread(_selectedThread);
        if (index < 0 && _fallbackIndex is int fallback)
        {
            index          = NearestRow(fallback);
            _fallbackIndex = null;
        }

        if (index < 0)
        {
            List.SelectedIndex = -1;
            if (!_keepOpenThread)
            {
                CloseThread();
            }

            return;
        }

        List.SelectedIndex = index;
        var row            = (SummaryItem)List.Items[index];
        // A draft opens in compose only when the user asks.
        if (!row.IsDraft && row.ThreadKey != _selectedThread && _fallbackOpens)
        {
            OpenRow(row);
        }
        else if (row.ThreadKey != _selectedThread)
        {
            _selectedThread = row.ThreadKey;
        }
        else if (row.ThreadKey == _openThread)
        {
            OpenRowRefreshed?.Invoke(row);
        }
    }

    // The rows of a block take its tint, and its last row closes it. The containers on screen take the new look at
    // once, and the others when they show. See ApplyChrome.
    private void ShowCardChrome()
    {
        _chrome.Clear();
        foreach (ListGroup group in _groups.Where(group => group.IsCard))
        {
            string block = group.IsPinned ? "Pinned" : "Priority";
            for (int i = 0; i < group.Count; i++)
            {
                _chrome[group[i]] = block + (i == group.Count - 1 ? "EndItemStyle" : "ItemStyle");
            }
        }

        foreach (ListViewItem container in List.ItemsPanelRoot?.Children.OfType<ListViewItem>() ?? [])
        {
            ApplyChrome(container, List.ItemFromContainer(container));
        }
    }

    // The ListViewItemPresenter at the root of the template of a plain row (a block row has a Grid there, see
    // BlockItemTemplate). Native AOT can give it as a base class, as low as DependencyObject, so a type test fails.
    // Use its properties through BindingOperations and GetValue.
    private static DependencyObject? PresenterOf(ListViewItem container) =>
        VisualTreeHelper.GetChildrenCount(container) > 0 ? VisualTreeHelper.GetChild(container, 0) : null;

    // The presenter of the WinUI item template draws its reveal background, the theme corner radius and the theme
    // hover fill, not the Background, the CornerRadius and the BorderBrush of the item. Bindings give it those of the
    // style, so a block row keeps its tint and takes a darker tint on hover.
    private void ApplyChrome(ListViewItem container, object? item)
    {
        // A container that waits for recycling has no item.
        if (item is null)
        {
            return;
        }

        string key = _chrome.GetValueOrDefault(item, "PlainItemStyle");
        var style  = (Style)Resources[key];
        if (container.Style != style)
        {
            container.Style = style;
            _ = container.ApplyTemplate();
        }

        // A binding is set once for each presenter. ReadLocalValue gives the binding expression of a bound property. A
        // block row has its own template (BlockItemTemplate, no presenter), which draws these itself.
        if (key == "PlainItemStyle" && PresenterOf(container) is { } presenter && presenter.ReadLocalValue(ListViewItemPresenter.RevealBackgroundProperty) is not BindingExpressionBase)
        {
            BindingOperations.SetBinding(presenter, ListViewItemPresenter.RevealBackgroundProperty, new Binding { Source = container, Path = new PropertyPath("Background") });
            BindingOperations.SetBinding(presenter, ListViewItemPresenter.CornerRadiusProperty, new Binding { Source = container, Path = new PropertyPath("CornerRadius") });
            BindingOperations.SetBinding(presenter, ListViewItemPresenter.PointerOverBackgroundProperty, new Binding { Source = container, Path = new PropertyPath("BorderBrush") });
        }
    }

    // Puts the focus on the selected row, or on the list when nothing is selected. A row that is not realized yet gets
    // the focus after the next layout.
    private void RestoreFocus()
    {
        if (List.SelectedIndex < 0)
        {
            // The focus goes to the first row. That must not select and open the row. A new list, such as a bundle
            // page, does not give the focus to a row by itself, so the row container takes it.
            List.SingleSelectionFollowsFocus = false;
            _ = List.ContainerFromIndex(0) is ListViewItem first ? InputMode.Focus(first) : InputMode.Focus(List);
            List.SingleSelectionFollowsFocus = true;
        }
        else if (List.ContainerFromIndex(List.SelectedIndex) is ListViewItem container)
        {
            _ = InputMode.Focus(container);
        }
        else
        {
            _ = XamlHost.Dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (List.ContainerFromIndex(List.SelectedIndex) is ListViewItem late)
                {
                    _ = InputMode.Focus(late);
                }
            });
        }
    }

    // A bundle page has the title of its bundle and the empty state of the Smart Inbox.
    private void ShowHeader(string view, string query, string? section, bool empty)
    {
        NavItem item = NavItems.For(view);
        string glyph = query.Length > 0 ? "\uE721" : item.Glyph;
        TitleChanged?.Invoke(query.Length > 0 ? "Search" : section is not null ? ListGroup.LabelFor(section) : item.Title,
            query.Length == 0 && section is not null ? BundleItem.GlyphFor(section) : glyph);

        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        EmptyGlyph.Glyph      = glyph;
        EmptyTitle.Text       = query.Length > 0 ? "No results" : item.EmptyTitle;
        EmptyText.Text        = query.Length > 0 ? $"Nothing matches \u201C{query}\u201D." : item.EmptyText;
    }

    private int IndexOfThread((uint Account, long ThreadId)? key)
    {
        for (int i = 0; key is not null && i < List.Items.Count; i++)
        {
            if (List.Items[i] is SummaryItem row && row.ThreadKey == key)
            {
                return i;
            }
        }

        return -1;
    }

    private int IndexOfBundle(string section)
    {
        for (int i = 0; i < List.Items.Count; i++)
        {
            if (List.Items[i] is BundleItem bundle && bundle.Section == section)
            {
                return i;
            }
        }

        return -1;
    }

    // The first row at or after the index, else the last row before it. A bundle row is skipped, so an action never
    // opens a bundle by itself.
    private int NearestRow(int index)
    {
        index = Math.Max(index, 0);
        for (int i = index; i < List.Items.Count; i++)
        {
            if (List.Items[i] is SummaryItem)
            {
                return i;
            }
        }

        for (int i = Math.Min(index, List.Items.Count) - 1; i >= 0; i--)
        {
            if (List.Items[i] is SummaryItem)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Clears the selected and the open thread, and the place that an action kept, so a later load does not open a row
    /// by itself. The reader then closes.
    /// </summary>
    internal void CloseThread()
    {
        _selectedThread = null;
        _fallbackIndex  = null;
        _pendingPlace   = null;
        _keepOpenThread = false;
        Open(null);
    }

    /// <summary>
    /// Makes a row the open thread again without an open, such as after the user kept the draft of its thread. A row
    /// that is gone from the list stays unselected.
    /// </summary>
    /// <param name="row">The row that the reader shows.</param>
    internal void KeepThread(SummaryItem row)
    {
        _selectedThread = row.ThreadKey;
        _openThread     = row.ThreadKey;
        _rebuilding     = true;
        try
        {
            List.SelectedIndex = IndexOfThread(row.ThreadKey);
        }
        finally
        {
            _rebuilding = false;
        }
    }

    // Opens a row: in list mode as a page of the window, in the split view in the reader. A draft opens in compose.
    // A bundle row with one thread opens that thread, as a row does; with more it asks for the page of the bundle
    //.
    private void OpenBundle(BundleItem bundle)
    {
        if (bundle.Rows is [SummaryItem only])
        {
            OpenRow(only);

            // The thread is inside the card, not a row of the list, so a load finds no row for it. The split view
            // keeps it open anyway, as a preview from the Gatekeeper strip does.
            _keepOpenThread |= !_listMode && !only.IsDraft;
            return;
        }

        BundleRequested?.Invoke(bundle.Section);
    }

    private void OpenRow(SummaryItem row)
    {
        _selectedThread = row.ThreadKey;
        if (row.IsDraft)
        {
            DraftRequested?.Invoke(row);
        }
        else if (_listMode)
        {
            ThreadPageRequested?.Invoke(row);
        }
        else
        {
            Open(row);
        }
    }

    private void Open(SummaryItem? row)
    {
        if (row?.ThreadKey == _openThread)
        {
            return;
        }

        _openThread     = row?.ThreadKey;
        _keepOpenThread = false;
        ThreadOpened?.Invoke(row);
    }

    // A card of the Gatekeeper strip opens the preview of its thread, as a row of New Senders does. The Smart Inbox
    // has no row for the thread, so no row stays selected, and the split view keeps the thread open after a load.
    private void OpenPreview(SummaryItem row)
    {
        _rebuilding = true;
        try
        {
            List.SelectedIndex = -1;
        }
        finally
        {
            _rebuilding = false;
        }

        _selectedThread = row.ThreadKey;
        if (_listMode)
        {
            ThreadPageRequested?.Invoke(row);
            return;
        }

        Open(row);
        _keepOpenThread = true;
    }

    /// <summary>
    /// Keeps a thread open in the split view after the loads that do not list it, such as after Accept in a preview
    /// takes the thread out of New Senders. The window shows the thread in the reader.
    /// </summary>
    /// <param name="row">The thread that the reader shows.</param>
    internal void HoldThread(SummaryItem row)
    {
        KeepThread(row);
        _keepOpenThread = true;
    }

    /// <summary>
    /// Accepts the sender of a Gatekeeper preview, with the undo toast "Sender accepted".
    /// </summary>
    /// <param name="row">The row of the preview.</param>
    internal void AcceptSender(SummaryItem row)
    {
        uint account = row.Summary.Account;
        Offer(SenderText("accept", null), null, [CoreClient.CallAsync<UndoReply>(new SenderRequest(account, "accept", (string[])[row.Summary.FromAddress]))]);
    }


    // =========================================================================
    // SELECTION AND ROWS
    // =========================================================================

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rebuilding)
        {
            return;
        }

        // While X selects rows, a click checks or clears a row. The open conversation is no row.
        if (Selecting)
        {
            foreach (SummaryItem added in e.AddedItems.OfType<SummaryItem>())
            {
                _ = _checked.Add(added.ThreadKey);
            }

            foreach (SummaryItem removed in e.RemovedItems.OfType<SummaryItem>())
            {
                _ = _checked.Remove(removed.ThreadKey);
            }

            ShowChecks();
            return;
        }

        // A bundle row opens its page only on a click or Enter. An arrow key that selects it keeps the reader. In list
        // mode a selection does not open the row.
        if (List.SelectedItem is SummaryItem row)
        {
            _selectedThread = row.ThreadKey;
            if (!_listMode && !row.IsDraft)
            {
                Open(row);
            }
        }
    }

    // A click opens its row also when the row is already selected.
    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        switch (e.ClickedItem)
        {
            case SummaryItem when Selecting:
                break;
            case BundleItem bundle:
                OpenBundle(bundle);
                break;
            case SummaryItem row:
                OpenRow(row);
                break;
        }
    }

    // Up and Down move from row to row. The list would move the focus into a block header, onto its Sweep.
    private void OnListPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Up or VirtualKey.Down && e.OriginalSource is ListViewItem)
        {
            MoveSelection(e.Key == VirtualKey.Down ? 1 : -1, skipBundles: false);
            e.Handled = true;
        }
    }

    private void MoveSelection(int step, bool skipBundles = true)
    {
        int count = List.Items.Count;
        if (count == 0)
        {
            return;
        }

        // While X selects rows, J and K move the focus only.
        if (Selecting)
        {
            int at   = FocusedRow() is { } focused ? List.IndexFromContainer(focused) : List.SelectedIndex;
            int next = Math.Clamp(at + step, 0, count - 1);
            if (List.Items[next] is not SummaryItem && next + step >= 0 && next + step < count)
            {
                next += step;
            }

            List.ScrollIntoView(List.Items[next]);
            List.UpdateLayout();
            if (List.ContainerFromIndex(next) is ListViewItem target)
            {
                _ = InputMode.Focus(target);
            }

            return;
        }

        // J, K, Left and Right never stop on a bundle row; Up and Down do, as the list keeps its arrows. At the
        // ends nothing moves.
        int index = (List.SelectedIndex < 0 ? (step > 0 ? -1 : count) : List.SelectedIndex) + step;
        while (skipBundles && index >= 0 && index < count && List.Items[index] is not SummaryItem)
        {
            index += step;
        }

        if (index < 0 || index >= count)
        {
            return;
        }

        List.SelectedIndex = index;
        List.ScrollIntoView(List.SelectedItem);
        if (List.ContainerFromIndex(index) is ListViewItem container)
        {
            _ = InputMode.Focus(container);
        }
    }

    // Names each container for UI Automation, gives it the look of its place, and hides the quick actions that a
    // reused container can still show.
    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue)
        {
            (args.Item as SummaryItem)?.ReleasePhoto();
            (args.Item as BundleItem)?.ReleasePhotos();
            return;
        }

        NameContainer(args.ItemContainer, args.Item);
        ApplyChrome((ListViewItem)args.ItemContainer, args.Item);
        if (args.ItemContainer.ContentTemplateRoot is Grid root)
        {
            ShowRowActions(root, show: false);
        }

        // The photo waits for the next phase, so the first frame of a fast scroll shows the text first.
        if (args.Item is SummaryItem or BundleItem)
        {
            args.RegisterUpdateCallback(static (_, later) =>
            {
                (later.Item as SummaryItem)?.RequestPhoto();
                (later.Item as BundleItem)?.RequestPhotos();
            });
        }
    }

    private static void NameContainer(DependencyObject container, object item)
    {
        (string id, string name) = item switch
        {
            SummaryItem row  => (row.AutomationId, row.AutomationName),
            BundleItem bundle => (bundle.AutomationId, bundle.Text),
            _                => ("", ""),
        };
        AutomationProperties.SetAutomationId(container, id);
        AutomationProperties.SetName(container, name);
    }

    private void OnRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _hoverRow = (Grid)sender;
        ShowRowActions(_hoverRow, show: true);
    }

    // A reload can put a new row under a still pointer without PointerEntered. The next move shows its strip.
    private void OnRowPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var row     = (Grid)sender;
        Point point = e.GetCurrentPoint(row).Position;
        if (_hoverRow == row || e.Pointer.IsInContact || point.X < 0 || point.Y < 0 || point.X > row.ActualWidth || point.Y > row.ActualHeight)
        {
            return;
        }

        OnRowPointerEntered(sender, e);
    }

    private void OnRowPointerExited(object sender, PointerRoutedEventArgs e)
    {
        var row   = (Grid)sender;
        _hoverRow = _hoverRow == row ? null : _hoverRow;
        ShowRowActions(row, show: false);
    }

    // The quick actions take the place of the time. On a thread row they lie over the right end of the text on a
    // fade, so the text does not move. Hidden actions take neither the pointer nor Tab. Only the pointer shows them,
    // as in Spark. The keyboard runs the same actions with the shortcuts.
    private void ShowRowActions(Grid row, bool show)
    {
        if (row.FindName("RowActions") is not Panel { Visibility: Visibility.Visible } actions || row.FindName("RowMeta") is not UIElement meta)
        {
            return;
        }

        actions.Opacity          = show ? 1 : 0;
        actions.IsHitTestVisible = show;
        meta.Opacity             = show ? 0 : 1;
        Panel buttons            = row.FindName("RowActionsBack") as Panel ?? actions;
        if (show && row.FindName("RowFade") is Windows.UI.Xaml.Shapes.Rectangle fade && buttons != actions)
        {
            // The strip and the fade take the color of the row as it shows now: the list, the tint of a block, and
            // the hover or selection fill. So no other fill shows over the row. XAML has no alpha for a theme color,
            // so the fade is made in code.
            Windows.UI.Color back = RowColor(row);
            buttons.Background    = new SolidColorBrush(back);
            fade.Fill             = new LinearGradientBrush(
                [new GradientStop { Color = Windows.UI.Color.FromArgb(0, back.R, back.G, back.B), Offset = 0 }, new GradientStop { Color = back, Offset = 1 }],
                0);
        }

        foreach (Control button in buttons.Children.OfType<Control>())
        {
            button.IsTabStop = show;
        }
    }

    // Puts the fills of the row together, as they show: the solid page color, the backgrounds of the parents from the
    // outside in, the tint of the item, then the hover or selection fill of the item.
    private Windows.UI.Color RowColor(Grid row)
    {
        var layers = new List<Brush?>();
        ListViewItem? container = null;
        for (DependencyObject? parent = row; parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            container ??= parent as ListViewItem;
            layers.Add(parent switch
            {
                Panel panel     => panel.Background,
                Control control => control.Background,
                Border border   => border.Background,
                _               => null,
            });
        }

        // The hover or selection fill. A block row draws them in its own template (BlockItemTemplate), which has a Grid
        // in place of the presenter: a presenter property read on that Grid throws (0x8000FFFF).
        if (container is not null && PresenterOf(container) is { } presenter)
        {
            Brush? fill = container.BorderBrush;
            if (container.IsSelected)
            {
                fill = container.Style == (Style)Resources["PlainItemStyle"]
                    ? presenter.GetValue(ListViewItemPresenter.SelectedPointerOverBackgroundProperty) as Brush
                    : SelectedFillOf(presenter);
            }

            layers.Insert(0, fill);
        }

        Windows.UI.Color color = ((SolidColorBrush)PageColorProbe.Fill).Color;
        foreach (SolidColorBrush layer in Enumerable.Reverse(layers).OfType<SolidColorBrush>())
        {
            double alpha = layer.Color.A / 255.0 * layer.Opacity;
            color        = Windows.UI.Color.FromArgb(255, Mix(color.R, layer.Color.R, alpha), Mix(color.G, layer.Color.G, alpha), Mix(color.B, layer.Color.B, alpha));
        }

        return color;

        static byte Mix(byte under, byte over, double alpha) => (byte)Math.Round((under * (1 - alpha)) + (over * alpha));
    }

    // The selection fill of a block row as it shows now: the SelectedFill border of BlockItemTemplate, whose brush the
    // visual state sets.
    private static Brush? SelectedFillOf(DependencyObject templateRoot)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(templateRoot); index++)
        {
            if (VisualTreeHelper.GetChild(templateRoot, index) is Border { Name: "SelectedFill" } fill)
            {
                return fill.Background;
            }
        }

        return null;
    }

    // Keeps the thread of the focused row, so a reload can put the focus back on it.
    private void FollowFocus()
    {
        ListViewItem? row = FocusedRow();
        if (row == _focusedRow)
        {
            return;
        }

        _focusedRow = row;
        if (row?.Content is SummaryItem item)
        {
            _currentThread = item.ThreadKey;
        }
    }

    // The row that has the focus, or that holds the focused button. Null when the focus is outside the rows.
    private ListViewItem? FocusedRow()
    {
        // The first load can end before the list is in the window. Without a XamlRoot, GetFocusedElement throws.
        if (XamlRoot is null)
        {
            return null;
        }

        for (var element = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is ListViewItem row)
            {
                return row;
            }
        }

        return null;
    }

    private static SummaryItem? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as SummaryItem;

    private void OnPriorityClick(object sender, RoutedEventArgs e) => RunRowAction("priority", sender);

    private void OnReadClick(object sender, RoutedEventArgs e) => RunRowAction("read", sender);

    private void OnPinClick(object sender, RoutedEventArgs e) => RunRowAction("pin", sender);

    private void OnLabelClick(object sender, RoutedEventArgs e) => RunRowAction("label", sender);

    private void OnDeleteClick(object sender, RoutedEventArgs e) => RunRowAction("trash", sender);

    private void OnDoneClick(object sender, RoutedEventArgs e) => RunRowAction("archive", sender);

    private void OnSnoozeClick(object sender, RoutedEventArgs e) => RunRowAction("snooze", sender);

    private void RunRowAction(string action, object sender)
    {
        if (RowOf(sender) is { } row)
        {
            RunRowAction(action, row, (FrameworkElement)sender);
        }
    }

    private void OnAcceptClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            RunSender("accept", row);
        }
    }

    private void OnBlockClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            RunSender("block", row);
        }
    }

    // =========================================================================
    // ACTIONS
    // =========================================================================

    private void Run(string action, SummaryItem row, long? until = null) => Run(action, [row], until);

    // One call for each account, so one toast undoes all the rows.
    private void Run(string action, List<SummaryItem> rows, long? until = null)
    {
        KeepPlace(rows);
        string? text = ActionText(action);
        if (text is not null && rows.Count > 1)
        {
            text = $"{text} ({rows.Count} conversations)";
        }

        bool leaves = action is "archive" or "trash" or "snooze" or "unsnooze" or "report_spam" or "not_spam" or "move_to_inbox";
        Offer(text, leaves ? ThreadOf(rows) : null, [.. rows.GroupBy(row => row.Summary.Account).Select(account =>
            CoreClient.CallAsync<UndoReply>(new ActionRequest(account.Key, action, account.Select(row => row.Id).ToArray(), until)))]);
    }

    /// <summary>
    /// Gives the rows that an action on a row applies to: the rows that X selected when the row is one of them, else
    /// the row alone.
    /// </summary>
    /// <param name="row">The row of the action.</param>
    /// <returns>The rows.</returns>
    internal List<SummaryItem> Targets(SummaryItem row) =>
        _checked.Contains(row.ThreadKey) ? [.. _rows.Where(item => _checked.Contains(item.ThreadKey))] : [row];

    /// <summary>
    /// Runs a sender action of the core on the sender of a row: <c>accept</c>, <c>block</c>, <c>set_vip</c>,
    /// <c>clear_vip</c> or <c>set_category</c>.
    /// </summary>
    /// <param name="action">The sender action.</param>
    /// <param name="row">The row of the sender.</param>
    /// <param name="category">The category for <c>set_category</c>.</param>
    internal void RunSender(string action, SummaryItem row, string? category = null)
    {
        KeepPlace([row]);
        RunSender(action, row.Summary.Account, row.Summary.FromAddress, category);
    }

    /// <summary>
    /// Runs a sender action for an address, as the row menu does, with the same undo toast. The contact card uses it.
    /// </summary>
    /// <param name="action">The <c>sender</c> action.</param>
    /// <param name="account">The account.</param>
    /// <param name="address">The sender address.</param>
    /// <param name="category">The category for <c>set_category</c>.</param>
    internal void RunSender(string action, uint account, string address, string? category = null) =>
        Offer(SenderText(action, category), null, CoreClient.CallAsync<UndoReply>(new SenderRequest(account, action, (string[])[address], category)));

    // The thread that the undo of an action on one row shows again. Unread mail that is not open has none, because
    // opening it marks it read.
    private (uint Account, long ThreadId)? ThreadOf(List<SummaryItem> rows) =>
        rows is [{ IsDraft: false } row] && (!row.Summary.Unread || row.ThreadKey == _openThread) ? row.ThreadKey : null;

    // Waits for each call, then offers the undo of the tokens that came back, and shows the first error. Then the
    // list loads again. An action without text (read and unread) gets no toast. The time of the start goes with the
    // tokens, because the core sends the change to Gmail a fixed time after the call.
    // A UI entry point is async void. See Reload.
    private async void Offer(string? text, (uint Account, long ThreadId)? thread, params Task<UndoReply?>[] calls)
    {
        long started   = Stopwatch.GetTimestamp();
        var tokens     = new List<ulong>();
        string? error  = null;
        if (TestHooks.ActionDelay > 0)
        {
            await Task.Delay((int)TestHooks.ActionDelay);
        }

        foreach (Task<UndoReply?> call in calls)
        {
            try
            {
                if (await call is { } reply)
                {
                    tokens.Add(reply.Undo);
                }
            }
            catch (CoreException ex)
            {
                error ??= ex.Message;
            }
        }

        if (error is not null)
        {
            ShowActionError(error);
        }

        if (text is not null && tokens.Count > 0)
        {
            UndoOffered?.Invoke(text, tokens.ToArray(), started, thread);
        }

        RequestReload();
        ActionCompleted?.Invoke();
    }

    // The text of the undo toast for an action.
    private static string? ActionText(string action) => action switch
    {
        "archive"       => "Marked as done",
        "move_to_inbox" => "Moved to inbox",
        "trash"         => "Moved to trash",
        "pin"           => "Pinned",
        "unpin"         => "Unpinned",
        "snooze"        => "Snoozed",
        "unsnooze"      => "Unsnoozed",
        "mark_read"     => "Marked as read",
        "mark_unread"   => "Marked as unread",
        "priority"      => "Marked as priority",
        "unpriority"    => "Priority removed",
        "report_spam"   => "Reported as spam",
        "not_spam"      => "Moved out of spam",
        _               => "Changed",
    };

    private static string SenderText(string action, string? category) => action switch
    {
        "accept"       => "Sender accepted",
        "block"        => "Sender blocked",
        "set_vip"      => "Sender marked as VIP",
        "clear_vip"    => "VIP removed",
        "set_category" => $"Sender set to {category switch { "notification" => "Notification", "newsletter" => "Newsletter", _ => "Personal" }}",
        _              => "Changed",
    };

    // The Sweep of a block header and of a bundle row sweeps the section. Mark all as done of a date group marks only the
    // rows of that group as done, with the rows of its bundles.
    private void OnSweepClick(object sender, RoutedEventArgs e)
    {
        switch ((sender as FrameworkElement)?.Tag)
        {
            case ListGroup { IsCard: true } block:
                Sweep(block.Section);
                break;
            case ListGroup day:
                SweepGroup(day);
                break;
            case string section:
                Sweep(section);
                break;
        }
    }

    // One undoable action for the rows of a date group, as for rows that X selected.
    private void SweepGroup(ListGroup group)
    {
        List<SummaryItem> rows = [.. group.SelectMany(item => item switch
        {
            BundleItem bundle => bundle.Rows,
            SummaryItem row   => (List<SummaryItem>)[row],
            _                 => (List<SummaryItem>)[],
        }).DistinctBy(row => row.ThreadKey)];
        if (rows.Count > 0)
        {
            Run("archive", rows);
        }
    }

    // =========================================================================
    // HEADER SWEEP
    // =========================================================================

    // "Mark all as done" shows only on the header under the pointer, or while it has keyboard focus. One field holds
    // the hovered header. Exit, cancel, capture lost, a scroll, a reload and a recycled header clear it, so the
    // button never stays after the pointer left.
    private void OnHeaderPointerEntered(object sender, PointerRoutedEventArgs e) => SetHoverHeader((FrameworkElement)sender);

    // A scroll or a reload can put a header under a still pointer without PointerEntered. The next move shows it.
    private void OnHeaderPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var header  = (FrameworkElement)sender;
        Point point = e.GetCurrentPoint(header).Position;
        if (_hoverHeader != header && point.X >= 0 && point.Y >= 0 && point.X <= header.ActualWidth && point.Y <= header.ActualHeight)
        {
            SetHoverHeader(header);
        }
    }

    private void OnHeaderPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(_hoverHeader, sender))
        {
            SetHoverHeader(null);
        }
    }

    // A recycled header shows another group, so it starts hidden.
    private void OnHeaderDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (ReferenceEquals(_hoverHeader, sender))
        {
            _hoverHeader = null;
        }

        ShowHeaderSweep(sender, show: false);
    }

    private void OnHeaderSweepFocus(object sender, RoutedEventArgs e)
    {
        var sweep     = (Control)sender;
        sweep.Opacity = sweep.FocusState == FocusState.Keyboard || (_hoverHeader is { } header && InputMode.IsInside(sweep, header)) ? 1 : 0;
    }

    private void SetHoverHeader(FrameworkElement? header)
    {
        if (_hoverHeader == header)
        {
            return;
        }

        if (_hoverHeader is { } old)
        {
            ShowHeaderSweep(old, show: false);
        }

        _hoverHeader = header;
        if (header is not null)
        {
            ShowHeaderSweep(header, show: true);
        }
    }

    private static void ShowHeaderSweep(DependencyObject header, bool show)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(header); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(header, i);
            if (child is Button { Tag: ListGroup } sweep)
            {
                sweep.Opacity = show || sweep.FocusState == FocusState.Keyboard ? 1 : 0;
            }
            else
            {
                ShowHeaderSweep(child, show);
            }
        }
    }

    /// <summary>
    /// Marks every thread of a section as done, also the rows that a bundle row holds.
    /// </summary>
    /// <param name="section">The section, such as <c>people</c>.</param>
    internal void Sweep(string section)
    {
        int count = _rows.Count(row => row.Summary.Section == section);
        Offer($"Marked {count} conversation{(count == 1 ? "" : "s")} as done", null, CoreClient.CallAsync<UndoReply>(new SweepRequest(section, _scope)));
    }

    // When the action is on the selected row, the next load selects the row that takes its place. The rows that X
    // selected are cleared, so the next action applies to one row again.
    private void KeepPlace(List<SummaryItem> rows)
    {
        ActionStarted?.Invoke(rows);

        // An action on the kept thread can take it away, so its reader closes after the load. An action on another row
        // keeps it open.
        if (rows.Any(row => row.ThreadKey == _openThread))
        {
            _keepOpenThread = false;
        }
        // A thread kept open beside a bundle page has no row on the page, so it has no place to fall back to.
        if (List.SelectedIndex >= 0 && rows.Any(row => row.ThreadKey == _selectedThread))
        {
            _fallbackIndex = List.SelectedIndex;
            _fallbackOpens = !_listMode;
        }

        _checked.Clear();
        ShowChecks();
    }

    private void ShowSnoozeMenu(List<SummaryItem> rows, FrameworkElement target)
    {
        var menu = new MenuFlyout();
        AddSnoozeItems(menu.Items, rows, target);
        menu.ShowAt(target);
    }

    /// <summary>
    /// Gives the time of a snooze as a menu shows it: the time, with the day when it is after tomorrow.
    /// </summary>
    /// <param name="at">The local time.</param>
    /// <returns>The text, such as <c>Sat 8:00 AM</c>.</returns>
    internal static string SnoozeTime(DateTime at) =>
        (at.Date > DateTime.Today.AddDays(1) ? at.ToString("ddd ", CultureInfo.CurrentCulture) : "") + at.ToString("t", CultureInfo.CurrentCulture);

    private void AddSnoozeItems(IList<MenuFlyoutItemBase> items, List<SummaryItem> rows, FrameworkElement target)
    {
        foreach ((string id, string text, DateTime at) in SnoozeParser.Presets(DateTime.Now))
        {
            items.Add(MenuItem(id, text, "\uE823", () => Run("snooze", rows, new DateTimeOffset(at).ToUnixTimeSeconds()), SnoozeTime(at)));
        }

        items.Add(MenuItem("SnoozePickDate", "Pick date\u2026", "\uE787", () => ShowPickDate(rows, target)));
    }

    // A date and a time, with today as the first day. The core refuses a time that has passed.
    private void ShowPickDate(List<SummaryItem> rows, FrameworkElement target)
    {
        var date = new CalendarDatePicker
        {
            Header              = "Date",
            Date                = DateTime.Today.AddDays(1),
            MinDate             = DateTime.Today,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var time   = new TimePicker { Header = "Time", Time = TimeSpan.FromHours(8), MinuteIncrement = 5 };
        var button = new Button
        {
            Content             = "Snooze",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Style               = (Style)Application.Current.Resources["AccentButtonStyle"],
        };
        AutomationProperties.SetAutomationId(button, "SnoozePickDateButton");

        var flyout = new Flyout { Content = new StackPanel { Width = 260, Spacing = 12, Children = { date, time, button } } };
        button.Click += (_, _) =>
        {
            flyout.Hide();
            if (date.Date is { } day)
            {
                Run("snooze", rows, new DateTimeOffset(day.Date + time.Time).ToUnixTimeSeconds());
            }
        };
        flyout.ShowAt(target);
    }

    /// <summary>
    /// Shows the menu of a row under an element, such as More of the top bar. It is the menu of a right-click on the
    /// row.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="target">The element under which the menu shows.</param>
    /// <param name="more">Items for the end of the menu, after a separator, such as the items of the open
    /// conversation. A right-click on the row has none.</param>
    internal void ShowRowMenu(SummaryItem row, FrameworkElement target, IReadOnlyList<MenuFlyoutItemBase> more)
    {
        MenuFlyout? menu = RowMenu(row, target);
        if (more.Count > 0)
        {
            menu ??= new MenuFlyout();
            if (menu.Items.Count > 0)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
            }

            foreach (MenuFlyoutItemBase item in more)
            {
                menu.Items.Add(item);
            }
        }

        menu?.ShowAt(target);
    }

    // The menu of a row: the quick actions, the read and priority marks, the sender decisions, Report spam and Delete.
    // A Spam row only has Not spam. Trash and New Senders have no menu.
    private MenuFlyout? RowMenu(SummaryItem row, FrameworkElement target)
    {
        if (!(row.CanTriage || row.IsSpam))
        {
            return null;
        }

        var menu = new MenuFlyout();
        if (row.IsSpam)
        {
            menu.Items.Add(MenuItem("MenuNotSpam", "Not spam", "\uE7A7", () => Run("not_spam", row)));
        }
        else
        {
            AddTriageItems(menu, row, target);
        }

        return menu;
    }

    private void OnListContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (e.OriginalSource is not FrameworkElement { DataContext: SummaryItem row } target || RowMenu(row, target) is not { } menu)
        {
            return;
        }

        e.Handled = true;
        if (e.TryGetPosition(target, out Point point))
        {
            menu.ShowAt(target, point);
        }
        else
        {
            menu.ShowAt(target);
        }
    }

    private void AddTriageItems(MenuFlyout menu, SummaryItem row, FrameworkElement target)
    {
        menu.Items.Add(MenuItem("MenuArchive", row.ArchiveLabel, row.ArchiveGlyph, () => RunRowAction("archive", row, target), "E"));
        menu.Items.Add(MenuItem("MenuPin", row.PinLabel, row.PinGlyph, () => RunRowAction("pin", row, target), "S"));

        var snooze = new MenuFlyoutSubItem { Text = "Snooze", Icon = new FontIcon { Glyph = "\uE823" } };
        AddSnoozeItems(snooze.Items, Targets(row), target);
        menu.Items.Add(snooze);
        if (row.Summary.SnoozedUntil is not null)
        {
            menu.Items.Add(MenuItem("MenuUnsnooze", "Unsnooze", "\uE8BB", () => Run("unsnooze", row)));
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(row.Unread
            ? MenuItem("MenuMarkRead", "Mark as read", "\uE8C3", () => Run("mark_read", row))
            : MenuItem("MenuMarkUnread", "Mark as unread", "\uE715", () => Run("mark_unread", row)));
        menu.Items.Add(row.Summary.Priority
            ? MenuItem("MenuUnpriority", "Remove priority", "\uE945", () => Run("unpriority", row))
            : MenuItem("MenuPriority", "Mark as priority", "\uE945", () => Run("priority", row)));
        if (row.View is NavItems.Sent or "search" && !row.MovesToInbox)
        {
            menu.Items.Add(MenuItem("MenuMoveToInbox", "Move to inbox", "\uE7A7", () => Run("move_to_inbox", row)));
        }

        var category = new MenuFlyoutSubItem { Text = "Sender", Icon = new FontIcon { Glyph = "\uE77B" } };
        AutomationProperties.SetAutomationId(category, "MenuSender");
        category.Items.Add(MenuItem("MenuPersonal", "Set category: Personal", "\uE77B", () => RunSender("set_category", row, "personal")));
        category.Items.Add(MenuItem("MenuNotification", "Set category: Notification", "\uEA8F", () => RunSender("set_category", row, "notification")));
        category.Items.Add(MenuItem("MenuNewsletter", "Set category: Newsletter", "\uE8A1", () => RunSender("set_category", row, "newsletter")));
        category.Items.Add(new MenuFlyoutSeparator());
        category.Items.Add(MenuItem("MenuVip", "Make VIP", "\uE734", () => RunSender("set_vip", row)));
        category.Items.Add(MenuItem("MenuClearVip", "Remove VIP", "\uE8D9", () => RunSender("clear_vip", row)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(category);

        menu.Items.Add(new MenuFlyoutSeparator());
        if (row.CanReportSpam)
        {
            menu.Items.Add(MenuItem("MenuReportSpam", "Report spam", "\uE730", () => Run("report_spam", row)));
        }

        menu.Items.Add(MenuItem("MenuTrash", "Delete", "\uE74D", () => RunRowAction("trash", row, target), "Del"));
    }

    internal static MenuFlyoutItem MenuItem(string id, string text, string glyph, Action click, string? hint = null)
    {
        var item = new MenuFlyoutItem
        {
            Text                            = text,
            Icon                            = new FontIcon { Glyph = glyph },
            KeyboardAcceleratorTextOverride = hint ?? "",
        };
        AutomationProperties.SetAutomationId(item, id);
        item.Click += (_, _) => click();
        return item;
    }

    // =========================================================================
    // GATEKEEPER STRIP
    // =========================================================================

    // One card for each new sender of each account, with the newest thread of the sender.
    private void ShowNewSenders(IReadOnlyList<Summary> rows)
    {
        List<NewSenderItem> senders = [.. rows.GroupBy(row => (row.Account, row.FromAddress.ToLowerInvariant())).Select(sender => new NewSenderItem(sender.First()))];
        Merge(_newSenders, senders, sender => sender.Key, (old, other) => old.SameAs(other));
        NewSendersCount.Value      = _newSenders.Count;
        AutomationProperties.SetName(NewSendersButton, $"New senders, {_newSenders.Count}");
        GatekeeperStrip.Visibility = _newSenders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnNewSendersClick(object sender, RoutedEventArgs e) => NewSendersRequested?.Invoke();

    private void OnGkAcceptClick(object sender, RoutedEventArgs e) => RunGatekeeper(sender, "accept", "Sender accepted");

    // A Gatekeeper card asks for the photo of its sender when it shows, and drops the request when it goes.
    private void OnGkAvatarLoaded(object sender, RoutedEventArgs e) => ((sender as FrameworkElement)?.DataContext as NewSenderItem)?.RequestPhoto();

    private void OnGkAvatarUnloaded(object sender, RoutedEventArgs e) => ((sender as FrameworkElement)?.DataContext as NewSenderItem)?.ReleasePhoto();

    private void OnGkCardClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is NewSenderItem item)
        {
            OpenPreview(item.Row);
        }
    }

    private void OnGkBlockClick(object sender, RoutedEventArgs e) => RunGatekeeper(sender, "block", "Sender blocked");

    private void OnAcceptAllClick(object sender, RoutedEventArgs e) => RunGatekeeper("accept", [.. _newSenders], $"Accepted {Senders(_newSenders.Count)}");

    private void OnBlockAllClick(object sender, RoutedEventArgs e) => RunGatekeeper("block", [.. _newSenders], $"Blocked {Senders(_newSenders.Count)}");

    private static string Senders(int count) => $"{count} sender{(count == 1 ? "" : "s")}";

    private void RunGatekeeper(object button, string action, string text)
    {
        if ((button as FrameworkElement)?.DataContext is NewSenderItem item)
        {
            RunGatekeeper(action, [item], text);
        }
    }

    // One sender call for each account, with all its addresses, so one toast undoes all of them.
    private void RunGatekeeper(string action, NewSenderItem[] senders, string text)
    {
        if (senders.Length == 0)
        {
            return;
        }

        Offer(text, null, [.. senders.GroupBy(sender => sender.Account).Select(account =>
            CoreClient.CallAsync<UndoReply>(new SenderRequest(account.Key, action, (string[])[.. account.Select(sender => sender.Address)])))]);
    }

    // =========================================================================
    // LIST MODE
    // =========================================================================

    /// <summary>
    /// Shows list mode, or the split view again. In list mode a selection opens nothing, and an open raises
    /// <see cref="ThreadPageRequested"/>. The thread that the split view had open closes.
    /// </summary>
    /// <param name="list">True for list mode.</param>
    internal void ShowListMode(bool list)
    {
        _listMode = list;
        if (list)
        {
            Open(null);
        }
    }

    /// <summary>
    /// Shows the name of the page over the list: the icon, the title, the scope under it, and Back left of them on a
    /// group page (a bundle page or New Senders).
    /// </summary>
    /// <param name="title">The title, such as "Smart Inbox", "Notifications" or "Search".</param>
    /// <param name="glyph">The Segoe Fluent Icons glyph of the page.</param>
    /// <param name="scope">The scope, such as "All accounts" or an address.</param>
    /// <param name="showBack">True to show Back left of the icon.</param>
    internal void SetTitle(string title, string glyph, string scope, bool showBack)
    {
        TitleGlyph.Glyph          = glyph;
        TitleText.Text            = title;
        SubtitleText.Text         = scope;
        ListBackButton.Visibility = showBack ? Visibility.Visible : Visibility.Collapsed;
        ShowHeaderMargin();
    }

    // The icon starts on the avatar edge, or after Back on a group page. The first line of the title is centered on Back. Its
    // StackPanel adds 4 to the top.
    private void ShowHeaderMargin()
    {
        bool back         = ListBackButton.Visibility == Visibility.Visible;
        PageHeader.Margin = new Thickness(back ? PageEdge.AfterBack : PageEdge.Avatar, PageEdge.TitleTop - 4, PageEdge.Avatar, 12);
    }

    private void OnListBackClick(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    /// <summary>
    /// Sets the outer margin of the rows. The rows start on <see cref="PageEdge.Box"/> and the avatars and the page title
    /// on <see cref="PageEdge.Avatar"/>, with the same room on the right, in list mode and in the split view.
    /// The bottom leaves room for the undo toast and the compose strip.
    /// </summary>
    /// <param name="split">True in the split view, where a row has three lines, as in Spark. List mode rows have two.</param>
    internal void SetLayout(bool split)
    {
        List.Padding        = new Thickness(PageEdge.Box, 8, PageEdge.Box, 64);
        SyncErrorBar.Margin = new Thickness(PageEdge.Box, 0, PageEdge.Box, 8);
        ShowHeaderMargin();
        var selector        = (ListItemTemplateSelector)List.ItemTemplateSelector;
        if (selector.Split != split)
        {
            // A new selector value takes effect when the list templates its rows again.
            selector.Split            = split;
            List.ItemTemplateSelector = null;
            List.ItemTemplateSelector = selector;
        }
    }

    // The scroll edge line shows while the list is scrolled past its top. The scroller of the list exists only after
    // its template is applied, so the list calls this when it is loaded.
    private void FollowScroll()
    {
        if (FindScroller(List) is not { } scroller)
        {
            return;
        }

        scroller.ViewChanged -= OnListViewChanged;
        scroller.ViewChanged += OnListViewChanged;
        OnListViewChanged(scroller, null);
    }

    // A scroll moves the headers under a still pointer, so the hovered header is cleared.
    private void OnListViewChanged(object? sender, ScrollViewerViewChangedEventArgs? e)
    {
        ScrollEdge.Visibility = sender is ScrollViewer { VerticalOffset: > 0.5 } ? Visibility.Visible : Visibility.Collapsed;
        if (e is not null)
        {
            SetHoverHeader(null);
        }
    }

    private static ScrollViewer? FindScroller(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if ((child as ScrollViewer ?? FindScroller(child)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    // =========================================================================
    // SEARCH
    // =========================================================================

    /// <summary>
    /// Gives the keyboard focus to the list, such as after Esc in the search box.
    /// </summary>
    internal void FocusList() => _ = InputMode.Focus(List);

    /// <summary>
    /// Puts the focus on the selected row, else on the list, as Esc in an empty search box does.
    /// </summary>
    /// <returns>True when the row or the list took the focus.</returns>
    internal bool FocusSelectedOrList() =>
        List.SelectedIndex >= 0 && List.ContainerFromIndex(List.SelectedIndex) is ListViewItem row ? InputMode.Focus(row) : InputMode.Focus(List);

    /// <summary>
    /// Shows the threads that match a search, or the view again for an empty query. The view never changes during a
    /// search.
    /// </summary>
    /// <param name="query">The search text, already trimmed.</param>
    internal void Search(string query)
    {
        if (query == _query)
        {
            return;
        }

        _query = query;
        CloseThread();
        RequestReload();
    }

    // =========================================================================
    // SYNC ERRORS
    // =========================================================================

    // Keeps the sync error of each account. A new sync state of an account replaces its error. Other events, such as
    // photo, new_mail or contacts_status, do not touch it.
    private void OnCoreEvent(CoreEvent coreEvent)
    {
        if (coreEvent.Event == "changed")
        {
            RequestReload();
            return;
        }

        if (coreEvent.Event != "sync_status")
        {
            return;
        }

        uint account = coreEvent.Account ?? 0;
        if (coreEvent is { State: "error", Error: { } error })
        {
            _syncErrors[account] = error;
        }
        else
        {
            _ = _syncErrors.Remove(account);
        }

        ShowSyncErrors();
    }

    // The error bar shows only while there is a problem: one line for each account whose sync failed, then the error
    // of an action. The first line is the message of the bar, with Sign in again as its action button; the next lines
    // go under it, each with its own Sign in again. With more than one account, each line starts with the address of
    // its account. An auth error gets Sign in again. The auth error of a Google account in the reconnect state shows
    // in the Reconnect notice of the window instead. Another auth error of a Google account shows the message of the
    // core.
    private void ShowSyncErrors()
    {
        List<SyncErrorLine> lines = [.. _syncErrors.Where(pair => !(pair.Value.Kind == "auth" && AccountColors.Accounts.Any(account => account.Number == pair.Key && account.IsGoogle && account.NeedsReconnect))).Select(pair =>
        {
            bool google    = AccountColors.Accounts.Any(account => account.Number == pair.Key && account.IsGoogle);
            string message = pair.Value.Kind == "auth" && !google && !pair.Value.Message.StartsWith("[ALERT]", StringComparison.Ordinal)
                ? "That app password didn't work."
                : pair.Value.Message;
            string text = AccountColors.ShowRings ? $"{AccountColors.EmailOf(pair.Key)}: {message}" : message;
            return new SyncErrorLine(pair.Key, text, pair.Value.Kind == "auth");
        })];
        if (_actionError is not null)
        {
            lines.Add(new SyncErrorLine(0, _actionError, false));
        }

        SyncErrorLine? first       = lines.FirstOrDefault();
        SignInAgainLink.Tag        = first?.Account;
        SignInAgainLink.Visibility = first is { CanSignIn: true } ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetAutomationId(SignInAgainLink, first?.SignInId ?? "");
        SyncErrorBar.Message       = first?.Text ?? "";
        SyncErrors.ItemsSource     = lines.Skip(1).ToList();
        SyncErrors.Visibility      = lines.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(SyncErrorBar, string.Join("\n", lines.Select(line => line.Text)));
        SyncErrorBar.IsOpen        = lines.Count > 0;

        // A closed InfoBar still takes its margin, so it collapses too.
        SyncErrorBar.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // The error of an action shows in the error bar for 5 s.
    private void ShowActionError(string message)
    {
        _actionError = message;
        ShowSyncErrors();
        _errorTimer.Stop();
        _errorTimer.Start();
    }

    private void StartDayTimer()
    {
        _dayTimer.Stop();
        _dayTimer.Interval = DateTime.Today.AddDays(1).AddSeconds(1) - DateTime.Now;
        _dayTimer.Start();
    }

    // The action button of the bar has the account in its Tag. A line under the message has its line as DataContext.
    private void OnSignInAgainClick(object sender, RoutedEventArgs e)
    {
        object? source = ReferenceEquals(sender, SignInAgainLink) ? SignInAgainLink.Tag : ((sender as FrameworkElement)?.DataContext as SyncErrorLine)?.Account;
        if (source is uint account)
        {
            SignInAgainRequested?.Invoke(account);
        }
    }
}

/// <summary>
/// Shows the sync error of one account, or the error of an action, in the error bar at the top of the list.
/// </summary>
/// <param name="account">The account, or 0 for the error of an action.</param>
/// <param name="text">The error text, with the address when there is more than one account.</param>
/// <param name="canSignIn">True for an <c>auth</c> error, which shows Sign in again.</param>
public sealed partial class SyncErrorLine(uint account, string text, bool canSignIn)
{
    /// <summary>Gets the account.</summary>
    public uint Account { get; } = account;

    /// <summary>Gets the error text.</summary>
    public string Text { get; } = text;

    /// <summary>Gets whether the line shows Sign in again.</summary>
    public bool CanSignIn { get; } = canSignIn;

    /// <summary>Gets the AutomationId of the text, such as <c>SyncError_2</c>.</summary>
    public string TextId => $"SyncError_{Account}";

    /// <summary>Gets the AutomationId of Sign in again, such as <c>SignInAgainButton_2</c>.</summary>
    public string SignInId => $"SignInAgainButton_{Account}";
}

/// <summary>
/// Shows one new sender as a card in the Gatekeeper strip, with the newest thread of the sender.
/// </summary>
/// <remarks>
/// The values never change, but the photo comes later. A load keeps the item while <see cref="SameAs"/> is true, else
/// it puts the new item in. The card asks for its photo when it shows and drops the request when it goes.
/// </remarks>
public sealed partial class NewSenderItem : System.ComponentModel.INotifyPropertyChanged
{
    private readonly Summary _summary;
    private ImageBrush? _photo;

    /// <summary>
    /// Creates the line of a sender. The card asks for the photo when it shows (<see cref="RequestPhoto"/>).
    /// </summary>
    /// <param name="summary">The newest row of the sender in New Senders.</param>
    internal NewSenderItem(Summary summary) => _summary = summary;

    /// <summary>
    /// Asks for the photo of the sender, when the card shows. A photo that is known shows at once.
    /// </summary>
    internal void RequestPhoto() => ShowPhoto(Photos.Get(_summary.Account, _summary.FromAddress, ShowPhoto));

    /// <summary>
    /// Drops the photo request of the card, when the card goes.
    /// </summary>
    internal void ReleasePhoto() => Photos.Release(_summary.Account, _summary.FromAddress, ShowPhoto);

    /// <inheritdoc/>
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Gets the fill of the avatar: the photo, else the avatar color of the sender.</summary>
    public Brush AvatarFill => _photo is not null ? _photo : SummaryItem.AvatarBrushFor(_summary.FromAddress);

    /// <summary>Gets the initials over the avatar color, or an empty string over a photo.</summary>
    public string AvatarInitials => _photo is null ? Initials : "";

    /// <summary>Gets what the avatar shows for UI Automation: Photo or Initials.</summary>
    public string AvatarStatus => _photo is null ? "Initials" : "Photo";

    /// <summary>Gets the AutomationId of the avatar, such as <c>GkAvatar_1_11</c>.</summary>
    public string AvatarId => $"GkAvatar_{_summary.Account}_{_summary.Id}";

    // Shows the photo once it comes; the shared brush fills the circle and centers the photo.
    private void ShowPhoto(ImageSource? image)
    {
        if (image is null || _photo?.ImageSource == image)
        {
            return;
        }

        _photo = Photos.Brush(image);
        foreach (string name in (string[])[nameof(AvatarFill), nameof(AvatarInitials), nameof(AvatarStatus)])
        {
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
        }
    }

    /// <summary>Gets the account of the sender.</summary>
    internal uint Account => _summary.Account;

    /// <summary>Gets the key of the sender, which tells senders apart between loads.</summary>
    internal (uint Account, string Address) Key => (_summary.Account, _summary.FromAddress.ToLowerInvariant());

    /// <summary>Gets the text that a screen reader says for Accept, such as <c>Accept Sam New</c>.</summary>
    public string AcceptName => "Accept " + Name;

    /// <summary>Gets the text that a screen reader says for Block.</summary>
    public string BlockName => "Block " + Name;

    /// <summary>Gets the key of the newest thread of the sender.</summary>
    internal (uint Account, long ThreadId) ThreadKey => (_summary.Account, _summary.ThreadId);

    /// <summary>Gets the newest thread of the sender as a row of New Senders, which opens as a preview.</summary>
    internal SummaryItem Row => new(_summary, NavItems.NewSenders);

    /// <summary>Gets the sender address.</summary>
    public string Address => _summary.FromAddress;

    /// <summary>Gets the sender name, or the address when the name is empty.</summary>
    public string Name => _summary.FromName.Length > 0 ? _summary.FromName : _summary.FromAddress;

    /// <summary>Gets the subject of the newest thread.</summary>
    public string Subject => _summary.Subject.Length > 0 ? _summary.Subject : "(No subject)";

    /// <summary>Gets one or two letters of the sender for the avatar.</summary>
    public string Initials => SummaryItem.MakeInitials(Name);

    /// <summary>Gets the AutomationId of the card, such as <c>GkCard_1_11</c>. A click on the card opens the preview.</summary>
    public string CardId => $"GkCard_{_summary.Account}_{_summary.Id}";

    /// <summary>Gets the AutomationId of the name on the card.</summary>
    public string NameId => $"GkName_{_summary.Account}_{_summary.Id}";

    /// <summary>Gets the AutomationId of the address on the card.</summary>
    public string AddressId => $"GkAddress_{_summary.Account}_{_summary.Id}";

    /// <summary>Gets the AutomationId of Accept, such as <c>GkAccept_1_11</c>.</summary>
    public string AcceptId => $"GkAccept_{_summary.Account}_{_summary.Id}";

    /// <summary>Gets the AutomationId of the subject on the card.</summary>
    public string SubjectId => $"GkSubject_{_summary.Account}_{_summary.Id}";

    /// <summary>Gets the AutomationId of Block, such as <c>GkBlock_1_11</c>.</summary>
    public string BlockId => $"GkBlock_{_summary.Account}_{_summary.Id}";

    /// <summary>
    /// Tells whether another item shows the same sender in the same way.
    /// </summary>
    /// <param name="other">The item of a newer load.</param>
    /// <returns>True when nothing that the line shows changed.</returns>
    internal bool SameAs(NewSenderItem other) => SummaryItem.SameSummary(_summary, other._summary);
}
