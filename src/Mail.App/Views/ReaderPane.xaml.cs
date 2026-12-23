using System.ComponentModel;
using Mail.App.Core;
using Mail.App.Windowing;
using Windows.Storage.Pickers;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Mail.App.Views;

/// <summary>
/// Shows the open conversation: the subject and every message, oldest first, each with Reply, Reply all and Forward.
/// </summary>
/// <remarks>
/// <para>
/// The focused message is the first unread one, or the newest when none is unread. With "Minimize old emails in thread
/// view" on (<see cref="Minimize"/>), it and every message after it are expanded and the older ones show as one line
/// each, as in Spark; off, every message is expanded. A click on a line expands it, and a click on the header of an
/// open message collapses it. The reader opens with the focused message 100 under its top edge, so the end of the
/// message before it shows, or at the top when the conversation fits or the focused message is the first. The
/// <c>thread</c> call marks the messages read, and the list then reloads from the <c>changed</c> event.
/// </para>
/// <para>
/// Reply, Reply all and Forward at the bottom of a message ask the window for an answer to that message,
/// <see cref="ReplyRequested"/>, which opens in the dock of the window. The top bar of the window has the actions of the
/// open thread, and its Reply answers the newest message, <see cref="ReplyId"/>, which is null in Trash and Spam.
/// </para>
/// <para>
/// A thread page of the window shows the reader over the full island.
/// </para>
/// <para>
/// A row of New Senders opens as a read-only Gatekeeper preview, as in Spark: the top of the reader names the sender,
/// a sender card has the Accept, Accept and open and Block buttons, and the subject, the messages and the attachments follow. The
/// <c>thread</c> call has <c>peek</c>, so nothing is marked read, and remote images stay off with no Show images bar.
/// The window runs the actions of the card, <see cref="PreviewActionRequested"/>.
/// </para>
/// </remarks>
public sealed partial class ReaderPane : UserControl
{
    /// <summary>
    /// The time in milliseconds before a loading ring shows, so a fast open does not flash it.
    /// </summary>
    internal const int LoadingDelay = 300;

    private int _version;

    // The version of the conversation that the loading ring waits for, or 0.
    private int _loading;
    private int _current;
    private bool _focusOnLoad;
    private bool _page;
    private double _inset = PageEdge.Box;
    private double _actionsWidth;
    private double _slack;
    private (uint Account, long ThreadId)? _thread;

    // The open row, for RefreshOpen, and whether the reader takes reactions (not Trash, Spam or a preview).
    private SummaryItem? _row;
    private bool _canReact;

    // A load of Refresh runs, and a change came during it.
    private bool _refreshing;
    private bool _refreshAgain;

    // Print runs, from its dialog to the last page.
    private bool _printing;

    // The Gmail IDs of the drafts that Send of their card sent and that the core still holds.
    private readonly Dictionary<string, ulong> _sendingDrafts = [];

    // Until the user scrolls, clicks or types in the reader, the view follows the focused message while its size
    // changes, such as when a canvas gets its height. A touchpad scroll also stops it. A UI Automation scroll (the
    // scroll pattern) does not stop it: it gives no user input event.
    private Pin _pin;
    private readonly ScrollViewer _host;

    /// <summary>
    /// Creates an empty reader. <see cref="Show"/> fills it.
    /// </summary>
    public ReaderPane()
    {
        InitializeComponent();
        // A wheel over the subject scrolls the thread.
        Header.PointerWheelChanged += (_, e) => HorizontalScroll.ForwardWheel(Scroller, e);

        // Pin
        _host = Scroller;
        Watch(Scroller);

        Scroller.ViewChanged += (_, _) => ScrollEdge.Visibility = Scroller.VerticalOffset > 0.5 ? Visibility.Visible : Visibility.Collapsed;
        Conversation.SizeChanged += (_, _) => FollowPin();
        SizeChanged              += (_, _) => ShowHeaderPadding();
        Loaded                   += (_, _) => FollowPin();

        // Error: shows only while open
        _ = ErrorBar.RegisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.InfoBar.IsOpenProperty,
            (_, _) => ErrorBar.Visibility = ErrorBar.IsOpen ? Visibility.Visible : Visibility.Collapsed);

        // Live Updates: the open conversation follows every change of its account that the core pushes, from a sync, a
        // send or an action, on a page too. No timer.
        CoreClient.EventRaised += coreEvent =>
        {
            if (coreEvent.Event == "changed" && _row is { } row && coreEvent.Account == row.Summary.Account)
            {
                Refresh(row);
            }

            // A failed send keeps its draft, so its card works again. The event does not name the draft.
            if (coreEvent.Event == "send_failed" && _sendingDrafts.Count > 0)
            {
                _sendingDrafts.Clear();
                ShowDraftStates();
            }
        };
    }

    private enum Pin
    {
        None,
        Focus,
    }

    /// <summary>
    /// Gets or sets the setting "Minimize old emails in thread view": true to collapse the messages before the focused
    /// one when a conversation opens. On by default. It applies to the next conversation that opens.
    /// </summary>
    internal static bool Minimize { get; set; } = true;

    /// <summary>
    /// Gets the index of the focused message of the open conversation: the first unread message, or the newest when
    /// none is unread. A Gatekeeper preview focuses the newest.
    /// </summary>
    internal int FocusedIndex { get; private set; }

    /// <summary>
    /// Gets the number of messages of the open conversation, or 0 while the reader does not show.
    /// </summary>
    internal int MessageCount => Visibility == Visibility.Visible ? MessageList.Children.Count : 0;

    /// <summary>
    /// Expands every message of the open conversation.
    /// </summary>
    internal void ExpandAll()
    {
        foreach (MessageView view in MessageList.Children.OfType<MessageView>())
        {
            view.ShowBody();
        }
    }

    /// <summary>
    /// Collapses every message of the open conversation except the newest, as in Spark. The current message stays where
    /// it is in the view, so its header stays in view.
    /// </summary>
    internal void CollapseAll()
    {
        if (_current >= 0 && _current < MessageList.Children.Count && MessageList.Children[_current] is MessageView current)
        {
            KeepInPlace(current);
        }

        foreach (MessageView view in MessageList.Children.OfType<MessageView>().SkipLast(1))
        {
            view.Collapse();
        }
    }

    /// <summary>
    /// Occurs when the user asks for an answer to a message, with the kind (<c>reply</c>, <c>reply_all</c> or
    /// <c>forward</c>), the message and its account.
    /// </summary>
    internal event Action<string, long, uint>? ReplyRequested;

    /// <summary>
    /// Occurs when the user clicks a button of the sender card of a preview: <c>accept</c>, <c>accept_open</c> or
    /// <c>block</c>.
    /// </summary>
    internal event Action<string>? PreviewActionRequested;

    /// <summary>
    /// Occurs when the user clicks Back on a thread page.
    /// </summary>
    internal event Action? BackRequested;

    /// <summary>
    /// Occurs when the colors of an open message change or can no longer switch, and when another conversation opens.
    /// The window then shows the sun/moon button again: <see cref="CanSwitchColors"/>, <see cref="ShowsOriginal"/>.
    /// </summary>
    internal event Action? ColorsChanged;

    /// <summary>
    /// Gets a value indicating whether an expanded HTML message of the conversation can switch between dark and
    /// original colors. A collapsed message does not count.
    /// </summary>
    internal bool CanSwitchColors => Canvases().Any(canvas => canvas.CanSwitchColors);

    /// <summary>
    /// Gets a value indicating whether the messages that can switch colors show their original colors.
    /// </summary>
    internal bool ShowsOriginal => Canvases().Any(canvas => canvas.CanSwitchColors && canvas.ShowOriginal);

    /// <summary>
    /// Shows every HTML message of the conversation in its original colors (true) or in dark colors (false), also the
    /// messages that expand later. Another conversation starts with dark colors again.
    /// </summary>
    /// <param name="original">True for the original colors.</param>
    internal void SetOriginal(bool original)
    {
        foreach (MessageView view in MessageList.Children.OfType<MessageView>())
        {
            view.Original = original;
        }
    }

    private IEnumerable<MailCanvas> Canvases() =>
        MessageList.Children.OfType<MessageView>().Select(view => view.Canvas).OfType<MailCanvas>();

    /// <summary>
    /// Keeps the subject clear of the thread actions of the window, which lie over the right part of the header row.
    /// </summary>
    /// <param name="width">The width from the right edge of the reader to the left edge of the first action, or 0
    /// when no action shows.</param>
    internal void SetActionsWidth(double width)
    {
        _actionsWidth = width;
        ShowHeaderPadding();
    }

    // 12 between the subject and the first action. 15 above the subject, as above the list title, and 12 under
    // the header. A reader too narrow for a subject of 200 beside the actions puts the
    // subject under them, 47 under the top of the action row of the window. Back does not move: it is not in the
    // header (PageBackButtonStyle). Under the actions, Back is not beside the subject, so the subject starts on the
    // edge of the cards in the split view, and on the arrow of Back on a thread page.
    private void ShowHeaderPadding()
    {
        double right  = _actionsWidth > 0 ? Math.Max(_inset, _actionsWidth + 12) : _inset;
        double beside = _page ? PageEdge.AfterBack : _inset;
        bool under    = ActualWidth > 0 && ActualWidth - beside - right < 200;

        // A thread page puts the subject on the top of Back and the actions. Split view keeps 15.
        double top     = PageEdge.TitleTop;
        double left    = _page ? PageEdge.Avatar : _inset;
        Header.Padding = under ? new Thickness(left, PageEdge.BarTop + 47, _inset, 12) : new Thickness(beside, top, right, 12);
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    /// <summary>
    /// Gets the ID of the newest message to answer, or null when there is none or the reader is read-only.
    /// </summary>
    internal long? ReplyId { get; private set; }

    /// <summary>
    /// Occurs when a reaction went to the core, which holds it: the undo token, the hold in milliseconds, the message and
    /// the emoji.
    /// </summary>
    internal event Action<ulong, ulong, long, string>? ReactionSent;

    /// <summary>
    /// Occurs when the user clicks a reaction chip of their own: the message and the emoji.
    /// </summary>
    internal event Action<long, string>? OwnReactionClicked;

    /// <summary>
    /// Loads the open conversation again, such as after an undo, so its reactions are up to date.
    /// </summary>
    internal void RefreshOpen()
    {
        if (_row is { } row)
        {
            Refresh(row);
        }
    }

    // Sends a reaction. The core holds it as a send; the toast has Undo for the hold. A refusal shows in the error bar.
    // A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    private async void React(long id, string emoji)
    {
        SendReply? reply;
        try
        {
            reply = await CoreClient.CallAsync<SendReply>(new ReactRequest(ReplyAccount, id, emoji));
        }
        catch (CoreException ex)
        {
            ShowError(ex.Message);
            return;
        }

        if (reply is null)
        {
            return;
        }

        ReactionPicker.Count(emoji);
        ReactionSent?.Invoke(reply.Undo, reply.HoldMs, id, emoji);
        RefreshOpen();
    }

    /// <summary>
    /// Gets the account of <see cref="ReplyId"/>. The answer goes out from this account.
    /// </summary>
    internal uint ReplyAccount { get; private set; }

    /// <summary>
    /// Shows the conversation of a row, or hides the reader for null.
    /// </summary>
    /// <param name="row">The open row, or null.</param>
    /// <remarks>
    /// A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    /// </remarks>
    internal async void Show(SummaryItem? row)
    {
        // A newer conversation takes the place of one that still loads, so the focus request of that one ends.
        int version  = ++_version;
        _thread      = row?.ThreadKey;
        _row         = row;
        _focusOnLoad = false;
        _slack       = 0;
        ReplyId      = null;
        MessageList.Children.Clear();
        ShowDrafts(null);
        ErrorBar.IsOpen = false;
        HideLoading();
        Visibility      = row is null ? Visibility.Collapsed : Visibility.Visible;
        bool preview    = row?.IsNewSender == true;
        ShowPreview(preview ? row : null);
        SubjectText.Text = preview ? SenderOf(row!.Summary) : row?.Subject ?? "";
        AccountText.Text = row is null ? "" : preview ? row.Summary.FromAddress : AccountColors.EmailOf(row.Summary.Account);
        ShowHeader();
        ColorsChanged?.Invoke();
        if (row is null)
        {
            return;
        }

        ThreadReply? reply;
        ShowLoadingLater(version);
        try
        {
            reply = await CoreClient.CallAsync<ThreadReply>(new ThreadRequest(row.Summary.Account, row.ThreadId, row.Id, preview));
        }
        catch (CoreException ex)
        {
            if (version == _version)
            {
                HideLoading();
                ShowError(ex.Message);
                FocusBackIfWaiting();
            }

            return;
        }

        if (version == _version)
        {
            HideLoading();
        }

        // A newer conversation opened during the call.
        if (reply is not { Messages.Count: > 0 } || version != _version)
        {
            if (version == _version)
            {
                FocusBackIfWaiting();
            }

            return;
        }

        // The first unread message, else the newest, is in focus. A preview shows only the newest. No reaction in
        // Trash, Spam or a preview, as no reply.
        _canReact    = !(row.View == NavItems.Trash || row.IsSpam || preview);
        int newest   = reply.Messages.Count - 1;
        int unread   = preview ? -1 : reply.Messages.ToList().FindIndex(message => message.Unread);
        FocusedIndex = unread >= 0 ? unread : newest;
        ShowPadding();
        for (int i = 0; i < reply.Messages.Count; i++)
        {
            bool expanded = preview ? i == newest : !Minimize || i >= FocusedIndex;
            MessageList.Children.Add(NewView(reply.Messages[i], expanded, preview));
        }

        _current = FocusedIndex;
        MarkCurrent();
        ReplyId      = row.View == NavItems.Trash || row.IsSpam || preview ? null : reply.Messages[^1].Id;
        ReplyAccount = row.Summary.Account;
        ShowReplyButtons();
        ShowDrafts(preview ? null : reply.Drafts, reply.Messages.All(message => message.Images == "allow"));
        _pin = Pin.Focus;
        _host.UpdateLayout();
        FollowPin();
        if (_focusOnLoad)
        {
            FocusConversation();
        }
    }

    // Each message answers itself. The newest one also has the keys and the top bar, so it changes with a new message.
    private void ShowReplyButtons()
    {
        foreach (MessageView view in MessageList.Children.OfType<MessageView>())
        {
            view.ShowReplyButtons(ReplyId is not null, newest: view.MessageId == ReplyId);
        }
    }

    // Shows the loading ring when the conversation has not come after LoadingDelay, so a fast open does not flash.
    // A UI entry point is async void. See Show.
    private async void ShowLoadingLater(int version)
    {
        _loading = version;
        await Task.Delay(LoadingDelay);
        if (_loading == version && version == _version)
        {
            ReaderLoading.IsActive   = true;
            ReaderLoading.Visibility = Visibility.Visible;
        }
    }

    private void HideLoading()
    {
        _loading                 = 0;
        ReaderLoading.IsActive   = false;
        ReaderLoading.Visibility = Visibility.Collapsed;
    }

    // The view of one message, with the events that the reader follows.
    private MessageView NewView(ThreadMessage message, bool expanded, bool preview)
    {
        var view               = new MessageView(message, expanded, ShowError, preview);
        view.ShowReactions(message.Reactions, message.CanReact && _canReact);
        view.ReactRequested     += React;
        view.OwnReactionClicked += (id, emoji) => OwnReactionClicked?.Invoke(id, emoji);
        view.ReplyRequested     += (kind, id) => ReplyRequested?.Invoke(kind, id, ReplyAccount);
        view.ColorsChanged    += () => ColorsChanged?.Invoke();
        view.HeaderCollapsing += KeepInPlace;
        view.Opened           += DropSlack;
        view.SelectionStarted += ClearOtherSelections;
        return view;
    }

    /// <summary>
    /// Brings the open conversation up to date after its messages changed, such as after a reply that the user sent
    /// (it shows at once as the outbox row of the core) or a new message from elsewhere. It is not a new open.
    /// </summary>
    /// <param name="row">The new row of the open conversation.</param>
    /// <remarks>
    /// <para>
    /// The messages merge by ID: the view of a message that is still there stays as it is (its expanded state, canvas
    /// and selection), a new message goes in at its place, expanded, and a message that is gone goes. The focused
    /// message and the scroll stay, but while the reader is still pinned (the user did not scroll, click or type in it)
    /// the newest new message becomes the focused one and scrolls into view as <see cref="FocusTarget"/> places it.
    /// </para>
    /// <para>
    /// A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    /// </para>
    /// </remarks>
    internal async void Refresh(SummaryItem row)
    {
        // A conversation that still loads shows the new messages by itself.
        if (Visibility != Visibility.Visible || MessageList.Children.Count == 0 || _thread != row.ThreadKey)
        {
            return;
        }

        // One load at a time: a change that comes during a load loads once more after it, so none is lost and a burst
        // of changes makes at most two loads.
        if (_refreshing)
        {
            _refreshAgain = true;
            return;
        }

        _refreshing = true;
        try
        {
            await RefreshOnce(row);
        }
        finally
        {
            _refreshing = false;
        }

        if (_refreshAgain)
        {
            _refreshAgain = false;
            if (_row is { } open)
            {
                Refresh(open);
            }
        }
    }

    // Loads the open conversation once and merges it into the reader. See Refresh.
    private async Task RefreshOnce(SummaryItem row)
    {
        int version  = _version;
        bool preview = row.IsNewSender;
        ThreadReply? reply;
        try
        {
            // Peek: a refresh never marks mail read, so Mark as unread on the open conversation stays.
            reply = await CoreClient.CallAsync<ThreadReply>(new ThreadRequest(row.Summary.Account, row.ThreadId, row.Id, Peek: true));
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
            return;
        }

        // Another conversation opened during the call, or the conversation is gone. The list closes a gone one.
        if (reply is not { Messages.Count: > 0 } || version != _version)
        {
            return;
        }

        List<MessageView> views = [.. MessageList.Children.OfType<MessageView>()];
        var ids                 = reply.Messages.Select(message => message.Id).ToHashSet();
        MessageView? current    = _current >= 0 && _current < views.Count ? views[_current] : null;
        int removed             = 0;
        foreach (MessageView gone in views.Where(view => !ids.Contains(view.MessageId)))
        {
            _ = MessageList.Children.Remove(gone);
            removed++;
        }

        // Reactions change on messages that stay, such as one that the user just sent.
        foreach (MessageView view in views.Where(view => ids.Contains(view.MessageId)))
        {
            ThreadMessage message = reply.Messages.First(message => message.Id == view.MessageId);
            view.ShowReactions(message.Reactions, message.CanReact && _canReact);
        }

        var kept  = views.Select(view => view.MessageId).ToHashSet();
        int added = -1;
        for (int i = 0; i < reply.Messages.Count; i++)
        {
            if (!kept.Contains(reply.Messages[i].Id))
            {
                MessageList.Children.Insert(Math.Min(i, MessageList.Children.Count), NewView(reply.Messages[i], expanded: true, preview));
                added = i;
            }
        }

        ShowDrafts(preview ? null : reply.Drafts, reply.Messages.All(message => message.Images == "allow"));
        if (added < 0 && removed == 0)
        {
            return;
        }

        // The current message stays current. When it went, the newest is.
        int index = current is null ? -1 : MessageList.Children.IndexOf(current);
        _current  = index >= 0 ? index : MessageList.Children.Count - 1;
        if (ReplyId is not null)
        {
            ReplyId = reply.Messages[^1].Id;
        }

        ShowReplyButtons();

        if (_pin == Pin.Focus && added >= 0)
        {
            FocusedIndex = added;
            _current     = added;
        }

        FocusedIndex = Math.Min(FocusedIndex, MessageList.Children.Count - 1);
        MarkCurrent();
        _host.UpdateLayout();
        FollowPin();
    }

    /// <summary>
    /// Puts the keyboard focus in the focused message, such as when a thread page opens. A conversation that still
    /// loads takes the focus when it shows. A thread page with no conversation and no load, as after an error, puts it
    /// on Back.
    /// </summary>
    /// <returns>True when the focus moved now or moves when the conversation shows; false when nothing in the reader
    /// can take it.</returns>
    internal bool FocusConversation()
    {
        if (_current < 0 || _current >= MessageList.Children.Count)
        {
            _focusOnLoad = _loading != 0;
            return _focusOnLoad || FocusBack();
        }

        _focusOnLoad = false;

        return FocusManager.FindFirstFocusableElement(MessageList.Children[_current]) is Control target && InputMode.Focus(target);
    }

    // The focus that waited for a conversation that did not come goes to Back.
    private void FocusBackIfWaiting()
    {
        if (_focusOnLoad)
        {
            _focusOnLoad = false;
            _ = FocusBack();
        }
    }

    // Puts the focus on Back of a thread page. False in the split view, which has no Back.
    private bool FocusBack() => _page && BackButton.Visibility == Visibility.Visible && InputMode.Focus(BackButton);

    // A scroll that the user makes stops the pin. Only the events of the current scroller count.
    private void Watch(ScrollViewer scroller)
    {
        void Stop(object? sender)
        {
            if (ReferenceEquals(sender, _host))
            {
                _pin = Pin.None;
            }
        }

        // A touchpad scroll runs as a direct manipulation, with no wheel event. The scroller can also end a move on
        // its own, such as when the window gets a new size, so the end of a move is not a reason to stop.
        scroller.DirectManipulationStarted += (sender, _) => Stop(sender);
        scroller.AddHandler(PointerPressedEvent, new PointerEventHandler((sender, _) => Stop(sender)), handledEventsToo: true);
        scroller.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((sender, _) => Stop(sender)), handledEventsToo: true);
        scroller.AddHandler(KeyDownEvent, new KeyEventHandler((sender, _) => Stop(sender)), handledEventsToo: true);
    }

    /// <summary>
    /// Asks for an answer to the newest message. Nothing happens while there is none, such as in Trash.
    /// </summary>
    /// <param name="kind"><c>reply</c>, <c>reply_all</c> or <c>forward</c>.</param>
    internal void Reply(string kind)
    {
        if (ReplyId is long id)
        {
            ReplyRequested?.Invoke(kind, id, ReplyAccount);
        }
    }

    /// <summary>
    /// Moves to the next (1) or the previous (-1) message of the conversation, as N and P do: the message expands and
    /// scrolls to the top of the view. The focused message is the current one after a conversation opens.
    /// </summary>
    /// <param name="step">1 or -1.</param>
    internal void StepMessage(int step)
    {
        int count = MessageList.Children.Count;
        if (count == 0 || Visibility != Visibility.Visible)
        {
            return;
        }

        _current = Math.Clamp(_current + step, 0, count - 1);
        MarkCurrent();
        var message = (MessageView)MessageList.Children[_current];
        message.ShowBody();
        _pin = Pin.None;
        _host.UpdateLayout();
        _ = _host.ChangeView(null, Math.Clamp(TopOf(message), 0, _host.ScrollableHeight), null, disableAnimation: true);
    }

    /// <summary>
    /// Runs Ctrl+C (copy) or Ctrl+A (select all) for the message that has the keyboard focus or a selection. Ctrl+C
    /// copies the selection; Ctrl+A selects all the text of the focused message, else of the selected one.
    /// </summary>
    /// <param name="copy">True for Ctrl+C, false for Ctrl+A.</param>
    /// <returns>True when a message took the key.</returns>
    internal bool RunTextKey(bool copy)
    {
        object? focused         = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
        List<MessageView> views = [.. MessageList.Children.OfType<MessageView>()];
        MessageView? selected   = views.Find(view => view.HasSelection);
        MessageView? inFocus    = focused is DependencyObject element ? views.Find(view => InputMode.IsInside(element, view)) : null;
        if ((copy ? selected ?? inFocus : inFocus ?? selected) is not { } target)
        {
            return false;
        }

        if (copy)
        {
            target.CopySelection();
        }
        else
        {
            target.SelectAll();
        }

        return true;
    }

    // One selection at a time in the reader: a new one clears the selection of every other message.
    private void ClearOtherSelections(MessageView started)
    {
        foreach (MessageView view in MessageList.Children.OfType<MessageView>())
        {
            if (view != started)
            {
                view.ClearSelection();
            }
        }
    }

    /// <summary>
    /// Scrolls the conversation one line down (1) or up (-1), as Down and Up do on a thread page. The window sees the
    /// arrow keys first, so the scroller does not get them.
    /// </summary>
    /// <param name="step">1 or -1.</param>
    internal void ScrollLine(int step)
    {
        _pin = Pin.None;
        _    = _host.ChangeView(null, Math.Clamp(_host.VerticalOffset + (step * 48), 0, _host.ScrollableHeight), null);
    }

    // The current message tells UI Automation that it is current.
    private void MarkCurrent()
    {
        for (int i = 0; i < MessageList.Children.Count; i++)
        {
            AutomationProperties.SetItemStatus(MessageList.Children[i], i == _current ? "Current message" : "");
        }
    }

    // The focused message: its top 100 under the top of the view, as in Spark, so the end of the message before it
    // shows. Less when the conversation ends sooner.
    private void FollowPin()
    {
        double viewport = _host.ViewportHeight;
        double target   = _pin switch
        {
            Pin.Focus when MessageList.Children.Count > 0 => FocusTarget(viewport),
            _         => double.NaN,
        };
        if (double.IsNaN(target))
        {
            return;
        }

        _ = _host.ChangeView(null, Math.Clamp(target, 0, _host.ScrollableHeight), null, disableAnimation: true);
    }

    // The top of the view: 0 when the conversation fits, or when the focused message is the first one, such as a
    // single message, also under the sender card of a preview (its top padding is not a reason to scroll). Else 100
    // above the top of the focused message. The caller keeps it in the scroll range.
    private double FocusTarget(double viewport)
    {
        bool fits = Conversation.ActualHeight <= viewport;
        return fits || FocusedIndex <= 0 ? 0 : TopOf(MessageList.Children[Math.Min(FocusedIndex, MessageList.Children.Count - 1)]) - 100;
    }

    // A collapse keeps a message in place: its top stays where it was in the view, or at the nearest place where its
    // 56 epx line shows, and what is under it moves up. Near the end of the conversation, space under the conversation
    // lets the view stay. The old top comes before the collapse. The move waits until the layout and the focus change
    // of the collapse are done, because they can scroll the view too.
    private void KeepInPlace(MessageView view)
    {
        double before = Math.Clamp(TopOf(view) - _host.VerticalOffset, 0, Math.Max(0, _host.ViewportHeight - 56));
        int version   = _version;
        _pin          = Pin.None;
        _             = Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
        {
            if (version != _version)
            {
                return;
            }

            _host.UpdateLayout();
            // The scroller stretches a short conversation to its height, so the room comes from the desired height.
            double target = TopOf(view) - before;
            double room   = Conversation.DesiredSize.Height - _host.ViewportHeight;
            if (target > room)
            {
                _slack += target - room;
                ShowPadding();
                _host.UpdateLayout();
            }

            _ = _host.ChangeView(null, Math.Clamp(target, 0, _host.ScrollableHeight), null, disableAnimation: true);
        });
    }

    // A message that opens makes the conversation taller, so the space under it is no longer needed. The part of the
    // space that the view still shows stays, so the scroller does not clamp the offset and the view does not jump.
    private void DropSlack()
    {
        if (_slack <= 0)
        {
            return;
        }

        _host.UpdateLayout();
        double content = Conversation.DesiredSize.Height - _slack;
        double needed  = _host.VerticalOffset + _host.ViewportHeight - content;
        _slack         = Math.Clamp(needed, 0, _slack);
        ShowPadding();
    }

    private void ShowPadding() => Conversation.Padding = new Thickness(_inset, 12, _inset, 12 + _slack);

    // The place of an element in the content of the scroller.
    private double TopOf(UIElement element) => element.TransformToVisual(_host).TransformPoint(default).Y + _host.VerticalOffset;

    /// <summary>
    /// Saves the open conversation as a PDF, as Spark does: asks where, then the core writes each message, oldest first,
    /// under its From, To and Date lines, in light colors. The remote images of a message show when the reader shows
    /// them. A test run writes <c>saved.pdf</c> in its data folder with no dialog. When the save fails, the empty file
    /// that the picker made is deleted.
    /// </summary>
    // A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    internal async void SaveAsPdf()
    {
        MessageView[] views = [.. MessageList.Children.OfType<MessageView>()];
        if (views.Length == 0)
        {
            return;
        }

        string title = SubjectText.Text.Length > 0 ? SubjectText.Text : "Mail";
        string? path = TestHooks.DataDir is { } dataDir ? Path.Combine(dataDir, "saved.pdf") : await PickPdfPathAsync(title);
        if (path is null)
        {
            return;
        }

        // The picker makes an empty file for a new name. An existing file keeps its size until the core writes it.
        var info     = new FileInfo(path);
        bool created = !info.Exists || info.Length == 0;
        try
        {
            await CoreClient.CallAsync(new SavePdfRequest(views[0].Account, title, (PdfMessage[])[.. views.Select(view => view.PdfPart)], path));
        }
        catch (CoreException ex)
        {
            ShowError(ex.Message);
            if (created)
            {
                try
                {
                    File.Delete(path);
                }
                catch (IOException deleteError)
                {
                    AppLog.Error(deleteError, handled: true);
                }
            }
        }
    }

    /// <summary>
    /// Prints the open conversation: the print dialog of Windows picks the printer, the paper and the pages, then the
    /// core prints the messages as <see cref="SaveAsPdf"/> writes them. A second Print does nothing while one runs. A
    /// test run with <c>--print-to-file</c> prints <c>printed.pdf</c> in its data folder with no dialog.
    /// </summary>
    // A UI entry point is async void. See SaveAsPdf.
    internal async void Print()
    {
        MessageView[] views = [.. MessageList.Children.OfType<MessageView>()];
        nint owner          = XamlWindow.HwndFor(XamlRoot);
        if (views.Length == 0 || owner == 0 || _printing)
        {
            return;
        }

        // Read before the dialog: the reader can show another conversation when the dialog closes.
        uint account          = views[0].Account;
        string title          = SubjectText.Text.Length > 0 ? SubjectText.Text : "Mail";
        PdfMessage[] messages = [.. views.Select(view => view.PdfPart)];
        nint printer          = 0;
        _printing             = true;
        try
        {
            string? output      = TestHooks.PrintFile;
            PrintChoice? choice = output is null ? await PrintDialog.ShowAsync(owner) : new PrintChoice(TestHooks.OpenPdfPrinter(), []);
            if (choice is null)
            {
                return;
            }

            printer = choice.Printer;
            await CoreClient.CallAsync(new PrintRequest(account, title, messages, printer, choice.Pages, output));
        }
        catch (CoreException ex)
        {
            ShowError(ex.Message);
        }
        catch (Win32Exception ex)
        {
            AppLog.Error(ex, handled: true);
            ShowError("Could not open the print dialog.");
        }
        finally
        {
            PrintDialog.Close(printer);
            _printing = false;
        }
    }

    // Asks where to save the PDF, named after the subject. Null when the user cancels or the dialog fails. The file
    // type list is a named List, because Native AOT makes WinRT wrappers only for the conversions that it can see.
    private async Task<string?> PickPdfPathAsync(string title)
    {
        nint owner = XamlWindow.HwndFor(XamlRoot);
        if (owner == 0)
        {
            return null;
        }

        try
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            string name    = new string([.. title.Select(c => invalid.Contains(c) ? '_' : c)]).Trim();
            var picker     = new FileSavePicker
            {
                SuggestedFileName      = name.Length > 0 ? name[..Math.Min(name.Length, 100)] : "Mail",
                SuggestedStartLocation = PickerLocationId.Downloads,
            };
            var choices = new List<string> { ".pdf" };
            picker.FileTypeChoices.Add("PDF", choices);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, owner);
            return (await picker.PickSaveFileAsync())?.Path;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Error(ex, handled: true);
            ShowError("Could not open the save dialog.");
            return null;
        }
    }

    /// <summary>
    /// Shows only an error in place of a conversation, such as for a thread that is gone.
    /// </summary>
    /// <param name="message">The error text.</param>
    internal void ShowMissing(string message)
    {
        Show(null);
        Visibility = Visibility.Visible;
        ShowError(message);
    }

    /// <summary>
    /// Sets the layout of a thread page or of the split view. A thread page shows Back left of the subject, and the
    /// account under the subject. In both the message cards start on <see cref="PageEdge.Box"/> of the reader, with
    /// the same room on the right, so the avatars and the text of the messages are on <see cref="PageEdge.Avatar"/> (the
    /// card content is 20 in), as the list has its avatars in its pane. The subject starts on the edge of the cards in the
    /// split view, as the list title does, and after Back on a thread page (<see cref="PageEdge.AfterBack"/>).
    /// </summary>
    /// <param name="page">True on a thread page.</param>
    internal void SetPage(bool page)
    {
        double inset           = PageEdge.Box;
        _page                  = page;
        _inset                 = inset;
        AccountText.Visibility = page || PreviewBar.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility  = page ? Visibility.Visible : Visibility.Collapsed;
        ShowPadding();
        ErrorBar.Margin        = new Thickness(inset, 0, inset, 8);
        ShowHeaderPadding();
        ShowHeader();
    }

    // No subject, as for a thread that is gone: the split view shows no empty header over the error. A thread page
    // keeps the header for Back.
    private void ShowHeader()
    {
        bool subject           = SubjectText.Text.Length > 0;
        SubjectText.Visibility = subject ? Visibility.Visible : Visibility.Collapsed;
        Header.Visibility      = subject || _page ? Visibility.Visible : Visibility.Collapsed;
    }

    // =========================================================================
    // DRAFTS
    // =========================================================================

    /// <summary>
    /// Gets or sets the hook that tells whether a Gmail draft is open in a compose pane, by its Gmail ID. The card of
    /// such a draft has Delete and Send off, as in Spark.
    /// </summary>
    internal Func<string, bool>? IsDraftOpen { get; set; }

    /// <summary>
    /// Occurs when the user clicks Edit on the card of a draft: the window opens it in the compose pane.
    /// </summary>
    internal event Action<ThreadDraft>? DraftEditRequested;

    /// <summary>
    /// Occurs when a draft went after Delete of its card. The window shows "Draft removed".
    /// </summary>
    internal event Action? DraftRemoved;

    /// <summary>
    /// Occurs when Send of the card of a draft went to the core, which holds it: the undo token and the hold in
    /// milliseconds.
    /// </summary>
    internal event Action<ulong, ulong>? DraftSent;

    // A card for each draft of the thread, under the messages, with its content. Null or none hides the list. A card
    // whose draft did not change stays, so a refresh does not render its content again; a saved draft is a new draft
    // id, so an autosave or a Gmail change gives a new card. Its images load as those of the thread do (`showImages`).
    private void ShowDrafts(IReadOnlyList<ThreadDraft>? drafts, bool showImages = false)
    {
        // A draft that left its thread was sent, so its send is not queued anymore.
        if (drafts is not null)
        {
            foreach (string id in _sendingDrafts.Keys.Where(id => drafts.All(draft => draft.DraftId != id)).ToList())
            {
                _ = _sendingDrafts.Remove(id);
            }
        }

        // A card whose content stays is kept in the tree: a remove and add would unload its canvas and close its render.
        List<DraftCard> old    = [.. DraftList.Children.OfType<DraftCard>()];
        List<DraftCard> wanted = [];
        foreach (ThreadDraft draft in drafts ?? [])
        {
            if (old.FirstOrDefault(card => !wanted.Contains(card) && SameContent(card.Draft, draft)) is { } kept)
            {
                // Queued and the recipients' names can change while the content stays.
                kept.Draft = draft;
                wanted.Add(kept);
                continue;
            }

            var card              = new DraftCard(draft, showImages);
            card.EditRequested   += shown => DraftEditRequested?.Invoke(shown.Draft);
            card.DeleteRequested += DeleteDraft;
            card.SendRequested   += SendDraft;
            wanted.Add(card);
        }

        // Only the cards that went leave, only the new ones come in, and a kept card moves only when the order changed.
        foreach (UIElement gone in DraftList.Children.Where(child => child is not DraftCard card || !wanted.Contains(card)).ToList())
        {
            _ = DraftList.Children.Remove(gone);
        }

        for (int i = 0; i < wanted.Count; i++)
        {
            int at = DraftList.Children.IndexOf(wanted[i]);
            if (at == i)
            {
                continue;
            }

            if (at < 0)
            {
                DraftList.Children.Insert(i, wanted[i]);
            }
            else
            {
                DraftList.Children.Move((uint)at, (uint)i);
            }
        }

        DraftList.Visibility = DraftList.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowDraftStates();
    }

    // True when two drafts show the same content: the same stored draft, saved at the same time, with the same text.
    private static bool SameContent(ThreadDraft a, ThreadDraft b) =>
        a.Account == b.Account && a.Id == b.Id && a.DraftId == b.DraftId && a.Date == b.Date && a.Text == b.Text && a.Snippet == b.Snippet;

    /// <summary>
    /// Turns Delete and Send of each draft card off while its draft is open in a compose pane or sending, and on again
    /// after. The window calls it when a compose pane opens or closes.
    /// </summary>
    internal void ShowDraftStates()
    {
        foreach (DraftCard card in DraftList.Children.OfType<DraftCard>())
        {
            string id = card.Draft.DraftId;
            // The core says when a send of the draft waits, also after the thread opens again. The app's own set
            // covers the time from the click to the next refresh.
            card.SetBusy(card.Draft.Queued || _sendingDrafts.ContainsKey(id) || IsDraftOpen?.Invoke(id) == true);
        }
    }

    // Delete asks first, as in Spark, then the draft goes from Gmail and the card goes.
    // A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    private async void DeleteDraft(DraftCard card)
    {
        ContentDialog dialog = Dialogs.Confirm(this, "DeleteDraftDialog", "Do you want to permanently delete the draft?", "", "Delete", "Cancel");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            await CoreClient.CallAsync(new DraftDeleteRequest(card.Draft.Account, card.Draft.DraftId));
        }
        catch (CoreException ex)
        {
            ShowError(ex.Message);
            return;
        }

        _ = DraftList.Children.Remove(card);
        DraftList.Visibility = DraftList.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DraftRemoved?.Invoke();
    }

    // Send sends the draft as it is, as the compose pane would: the core holds it for the Undo Send Timer, and the
    // draft goes from Gmail after SMTP took it. Until then its card stays with Delete and Send off.
    // A UI entry point is async void. See DeleteDraft.
    private async void SendDraft(DraftCard card)
    {
        ThreadDraft draft = card.Draft;
        _sendingDrafts[draft.DraftId] = 0;
        card.SetBusy(true);
        SendReply? reply;
        try
        {
            OpenedDraft opened = await CoreClient.CallAsync<OpenedDraft>(new DraftOpenRequest(draft.Account, draft.Id))
                ?? throw new CoreException("invalid", "This message is not a draft.");
            reply = await CoreClient.CallAsync<SendReply>(new SendRequest(
                draft.Account,
                opened.To,
                opened.Cc,
                opened.Bcc,
                opened.Subject,
                opened.Body,
                opened.Quote,
                false,
                ReplyToId: opened.Kind == "reply" ? opened.SourceId : null,
                ForwardId: opened.Kind == "forward" ? opened.SourceId : null,
                DraftId: opened.DraftId,
                InReplyTo: opened.InReplyTo,
                References: opened.References,
                Signature: opened.Signature,
                ForwardAttachments: opened.Attachments is { Count: > 0 } files ? (int[])[.. files.Select(file => file.Index)] : null,
                Html: opened.Html));
        }
        catch (CoreException ex)
        {
            _ = _sendingDrafts.Remove(draft.DraftId);
            ShowDraftStates();
            ShowError(ex.Message);
            return;
        }

        if (reply is null)
        {
            _ = _sendingDrafts.Remove(draft.DraftId);
            ShowDraftStates();
            return;
        }

        // Delete and Send stay off while the send is queued: until the draft leaves the thread after SMTP took it (see
        // ShowDrafts), a send fails, or an undo takes it back (see DraftSendUndone).
        _sendingDrafts[draft.DraftId] = reply.Undo;
        DraftSent?.Invoke(reply.Undo, reply.HoldMs);
    }

    /// <summary>
    /// Turns Delete and Send on again for the drafts whose held send an undo took back.
    /// </summary>
    /// <param name="tokens">The undo tokens that the undo took back.</param>
    internal void DraftSendUndone(IReadOnlyList<ulong> tokens)
    {
        foreach (string id in _sendingDrafts.Where(pair => tokens.Contains(pair.Value)).Select(pair => pair.Key).ToList())
        {
            _ = _sendingDrafts.Remove(id);
        }

        ShowDraftStates();
    }

    // =========================================================================
    // GATEKEEPER PREVIEW
    // =========================================================================

    // The sender card and the subject of a preview, or none for null. The top of the reader names the sender with the
    // address under it, also in the split view.
    private void ShowPreview(SummaryItem? row)
    {
        Visibility shown          = row is null ? Visibility.Collapsed : Visibility.Visible;
        PreviewBar.Visibility     = shown;
        PreviewSubject.Visibility = shown;
        AccountText.Visibility    = _page || row is not null ? Visibility.Visible : Visibility.Collapsed;
        if (row is null)
        {
            return;
        }

        string sender             = SenderOf(row.Summary);
        PreviewName.Text          = sender;
        PreviewAddress.Text       = row.Summary.FromAddress;
        PreviewAvatar.DisplayName = sender;
        PreviewSubject.Text       = row.Subject;
    }

    private static string SenderOf(Summary summary) => summary.FromName.Length > 0 ? summary.FromName : summary.FromAddress;

    // A card too narrow for the name and the three buttons puts the buttons under the name, so none goes past its
    // edge. The buttons are measured at their own width, so the choice does not change with where they are.
    private void OnPreviewBarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        PreviewButtons.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));

        // The padding (19 a side), the avatar (40), two gaps of 12, and room for 120 of name.
        bool under = e.NewSize.Width < 38 + 40 + 12 + 120 + 12 + PreviewButtons.DesiredSize.Width;
        Grid.SetRow(PreviewButtons, under ? 1 : 0);
        Grid.SetColumn(PreviewButtons, under ? 1 : 2);
        PreviewButtons.Margin = new Thickness(0, under ? 12 : 0, 0, 0);
    }

    private void OnPreviewActionClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string action)
        {
            PreviewActionRequested?.Invoke(action);
        }
    }

    private void ShowError(string message)
    {
        ErrorBar.Message = message;
        ErrorBar.IsOpen  = true;
    }
}
