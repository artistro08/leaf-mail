using System.Globalization;
using System.Text.RegularExpressions;
using Mail.App.Core;
using Mail.App.Windowing;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Input;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace Mail.App.Views;

/// <summary>
/// Shows one message of a conversation on a card: collapsed to one line, or expanded with its header, its body and its
/// attachments.
/// </summary>
/// <remarks>
/// HTML mail shows in a <see cref="MailCanvas"/> on the paper that the core gives: white, or dark in the dark theme. The
/// sun/moon button of the toolbar switches the conversation between dark and original colors (<see cref="Original"/>).
/// The canvas is made only when the message first expands, so a message that never expanded holds no render document.
/// A collapsed message keeps its canvas, so it opens again at once. Plain-text mail shows as text in the app font and
/// the theme colors, on the card, with its web links. A click on the collapsed card expands the message. A click on the
/// header of the open message, or Enter or Space on it, collapses it again, as in Spark.
/// </remarks>
public sealed partial class MessageView : UserControl
{
    private readonly ThreadMessage _message;
    private readonly Action<string> _showError;
    private readonly List<(Hyperlink Link, Uri Uri)> _links = [];

    // The count of links in the new text of plain text mail. The links after them are in the shown history.
    private int _newLinks;
    private MailCanvas? _canvas;
    private Button? _hideHistory;
    private bool _bodyShown;
    private bool _imagesShown;
    private Point? _press;
    private readonly bool _preview;

    /// <summary>
    /// Gets the ID of the message.
    /// </summary>
    internal long MessageId => _message.Id;

    /// <summary>
    /// Creates the view of a message.
    /// </summary>
    /// <param name="message">The message from the <c>thread</c> reply.</param>
    /// <param name="expanded">True to show the body at once.</param>
    /// <param name="showError">Shows an error of the message in the reader.</param>
    /// <param name="preview">True in a Gatekeeper preview: the sender card names the sender, so the open message has no
    /// From line, and remote images stay off with no Show images bar.</param>
    internal MessageView(ThreadMessage message, bool expanded, Action<string> showError, bool preview = false)
    {
        InitializeComponent();
        _message     = message;
        _showError   = showError;
        _preview     = preview;
        _imagesShown = message.Images == "allow" && !preview;

        string sender   = message.FromName.Length > 0 ? message.FromName : message.FromAddress;
        string initials = SummaryItem.MakeInitials(sender);
        string time     = SummaryItem.RelativeTime(message.Date);
        Brush avatar    = SummaryItem.AvatarBrushFor(message.FromAddress);
        string id       = message.Id.ToString(CultureInfo.InvariantCulture);
        AutomationProperties.SetAutomationId(this, "ReaderMessage_" + id);
        AutomationProperties.SetName(this, sender);

        AutomationProperties.SetAutomationId(Card, "MessageCard_" + id);
        AutomationProperties.SetAutomationId(AttachmentScroller, "Attachments_" + id);
        AutomationProperties.SetAutomationId(HistoryButton, "HistoryButton_" + id);
        AutomationProperties.SetAutomationId(CutNotice, "Reader.CutNotice_" + id);

        // Collapsed: a message with no text says so, as in Spark.
        string snippet = message.Snippet.Length > 0 ? message.Snippet
            : message.Attachments.Count > 0 ? "Empty message with attachments."
            : "No Content";
        CollapsedAvatar.Background = avatar;
        CollapsedInitials.Text     = initials;
        CollapsedSender.Text       = sender;
        CollapsedSnippet.Text      = snippet;
        CollapsedTime.Text         = time;
        AutomationProperties.SetName(CollapsedLine, $"{sender}, {snippet}, {time}. Select to expand.");
        AutomationProperties.SetName(Header, $"{sender}, {time}. Select to collapse.");

        // Expanded
        Avatar.Background   = avatar;
        Initials.Text       = initials;
        SenderText.Text     = sender;
        RecipientsText.Text = "to " + string.Join(", ", message.To.Concat(message.Cc));
        TimeText.Text       = time;
        if (preview)
        {
            AvatarBox.Visibility  = Visibility.Collapsed;
            SenderText.Visibility = Visibility.Collapsed;
        }

        ShowRing();
        ToolTipService.SetToolTip(SenderText, message.FromAddress);
        ToolTipService.SetToolTip(TimeText, DateTimeOffset.FromUnixTimeSeconds(message.Date).LocalDateTime.ToString("f", CultureInfo.CurrentCulture));

        // The photo of the sender takes the place of the initials when it comes.
        ShowPhoto(Photos.Get(message.Account, message.FromAddress, ShowPhoto));

        foreach (Attachment attachment in message.Attachments)
        {
            AttachmentList.Children.Add(MakeChip(attachment));
        }

        AttachmentScroller.Visibility = message.Attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (expanded)
        {
            Expand();
        }
        else
        {
            ShowIds();
        }
    }

    // With more than one account the avatars sit in the ring of the account of the message, as on the list rows.
    // The ring has the name and the tooltip of the account and its color as status, as a row ring has.
    private void ShowRing()
    {
        if (!AccountColors.ShowRings)
        {
            return;
        }

        string id    = _message.Id.ToString(CultureInfo.InvariantCulture);
        string email = AccountColors.EmailOf(_message.Account);
        string color = SummaryItem.ColorNames[AccountColors.ColorOf(_message.Account) % (uint)SummaryItem.ColorNames.Length];
        foreach ((Island ring, string automationId) in (ValueTuple<Island, string>[])[(AvatarRing, "MessageRing_" + id), (CollapsedRing, "MessageCollapsedRing_" + id)])
        {
            ring.BorderBrush = AccountColors.BrushFor(_message.Account);
            ring.Visibility  = Visibility.Visible;
            AutomationProperties.SetAutomationId(ring, automationId);
            AutomationProperties.SetName(ring, email);
            AutomationProperties.SetItemStatus(ring, color);
            ToolTipService.SetToolTip(ring, email);
        }
    }

    private void ShowPhoto(ImageSource? image)
    {
        if (image is null)
        {
            return;
        }

        var photo                  = Photos.Brush(image);
        Avatar.Background          = photo;
        CollapsedAvatar.Background = photo;
        Initials.Text              = "";
        CollapsedInitials.Text     = "";
    }

    /// <summary>
    /// Occurs when the paper or the colors of the mail change, as <see cref="MailCanvas.ColorsChanged"/>.
    /// </summary>
    internal event Action? ColorsChanged;

    /// <summary>
    /// Occurs when the user picks an emoji to react to this message with: the message ID and the emoji.
    /// </summary>
    internal event Action<long, string>? ReactRequested;

    /// <summary>
    /// Occurs when the user clicks a reaction chip of their own, which undoes a reaction that is still held.
    /// </summary>
    internal event Action<long, string>? OwnReactionClicked;

    /// <summary>
    /// Occurs when the user clicks Reply, Reply all or Forward of this message: the kind (<c>reply</c>,
    /// <c>reply_all</c> or <c>forward</c>) and the message ID.
    /// </summary>
    internal event Action<string, long>? ReplyRequested;

    /// <summary>
    /// Shows Reply, Reply all and Forward at the bottom of the open message, or hides them.
    /// </summary>
    /// <param name="shown">False where the reader is read-only: in Trash, Spam and a new-sender preview.</param>
    /// <param name="newest">True for the newest message, which R, Shift+R and F answer too, so its tooltips have these
    /// keys. Its buttons have the AutomationIds <c>ReaderReply</c>, <c>ReaderReplyAll</c> and <c>ReaderForward</c>; those
    /// of another message end with its ID.</param>
    internal void ShowReplyButtons(bool shown, bool newest)
    {
        string suffix = newest ? "" : "_" + _message.Id.ToString(CultureInfo.InvariantCulture);
        foreach ((Button button, string id, string key) in (ValueTuple<Button, string, string>[])[(ReplyButton, "ReaderReply", "R"), (ReplyAllButton, "ReaderReplyAll", "Shift+R"), (ForwardButton, "ReaderForward", "F")])
        {
            string name = AutomationProperties.GetName(button);
            AutomationProperties.SetAutomationId(button, id + suffix);
            ToolTipService.SetToolTip(button, newest ? $"{name} ({key})" : name);
        }

        ReplyButtons.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnReplyClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string kind)
        {
            ReplyRequested?.Invoke(kind, _message.Id);
        }
    }

    /// <summary>
    /// Shows the reaction chips of the message, one for each emoji in first-seen order, and the reaction button.
    /// </summary>
    /// <param name="reactions">The reactions folded into the message, or null.</param>
    /// <param name="canReact">True to show the reaction button: Gmail takes a reaction, and the reader is not in
    /// Trash, Spam or a new-sender preview.</param>
    internal void ShowReactions(IReadOnlyList<Reaction>? reactions, bool canReact)
    {
        string id = _message.Id.ToString(CultureInfo.InvariantCulture);
        AutomationProperties.SetAutomationId(ReactionListBox, "ReactionList_" + id);
        AutomationProperties.SetAutomationId(ReactButton, "ReactButton_" + id);
        ReactionList.Children.Clear();
        var summary = new List<string>();
        int n       = 0;
        foreach (IGrouping<string, Reaction> group in (reactions ?? []).GroupBy(reaction => reaction.Emoji))
        {
            bool mine                  = group.Any(reaction => reaction.Mine);
            int count                  = group.Count();
            IEnumerable<string> others = group.Where(reaction => !reaction.Mine).Select(FirstName);
            string names               = string.Join(", ", (mine ? (string[])["You"] : []).Concat(others.Distinct()));
            string label               = $"{names} reacted with {group.Key}";
            var chip                   = new Button
            {
                // Emoji and count, as Spark's chips.
                Content = new TextBlock { Text = $"{group.Key} {count.ToString(CultureInfo.CurrentCulture)}" },
                Padding = new Thickness(8, 2, 8, 2),
            };
            if (mine)
            {
                // Your own chip is accent-tinted.
                var accent       = (SolidColorBrush)Application.Current.Resources["AccentFillColorDefaultBrush"];
                chip.Background  = new SolidColorBrush(accent.Color) { Opacity = 0.2 };
                chip.BorderBrush = accent;
            }

            AutomationProperties.SetAutomationId(chip, $"Reaction_{id}_{n++}");
            AutomationProperties.SetName(chip, label);
            ToolTipService.SetToolTip(chip, label);
            string emoji = group.Key;
            chip.Click  += (_, _) =>
            {
                if (mine)
                {
                    OwnReactionClicked?.Invoke(_message.Id, emoji);
                }
                else if (canReact)
                {
                    ReactRequested?.Invoke(_message.Id, emoji);
                }
            };
            ReactionList.Children.Add(chip);
            summary.Add($"{group.Key} {count.ToString(CultureInfo.CurrentCulture)}");
        }

        // The collapsed line shows the same emoji and counts.
        AutomationProperties.SetAutomationId(CollapsedReactions, "CollapsedReactions_" + id);
        CollapsedReactions.Text       = string.Join("  ", summary);
        CollapsedReactions.Visibility = summary.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        ReactButton.Visibility = canReact ? Visibility.Visible : Visibility.Collapsed;
        ReactionRow.Visibility = canReact || n > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // The first name of a person who reacted, else the address.
    private static string FirstName(Reaction reaction) =>
        reaction.FromName.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [{ } first, ..] ? first : reaction.FromAddress;

    private void OnReactClick(object sender, RoutedEventArgs e) =>
        ReactionPicker.Show(ReactButton, emoji => ReactRequested?.Invoke(_message.Id, emoji));

    /// <summary>
    /// Occurs when a click, Enter or Space on the header is about to collapse the message, while the layout is still
    /// the one of the open message.
    /// </summary>
    internal event Action<MessageView>? HeaderCollapsing;

    /// <summary>
    /// Occurs when the message expands.
    /// </summary>
    internal event Action? Opened;

    /// <summary>
    /// Gets the canvas of HTML mail while the message is expanded, or null while it is collapsed or for plain-text
    /// mail.
    /// </summary>
    internal MailCanvas? Canvas => IsExpanded ? _canvas : null;

    /// <summary>
    /// Gets a value indicating whether the message shows its header and its body.
    /// </summary>
    internal bool IsExpanded => Expanded.Visibility == Visibility.Visible;

    /// <summary>
    /// Gets the message for Save as PDF and Print: its ID, the From, To, Cc and Date lines of its header, and whether its
    /// remote images show.
    /// </summary>
    internal PdfMessage PdfPart
    {
        get
        {
            string from        = _message.FromName.Length > 0 ? $"{_message.FromName} <{_message.FromAddress}>" : _message.FromAddress;
            List<string> lines = ["From: " + from];
            if (_message.To.Count > 0)
            {
                lines.Add("To: " + string.Join(", ", _message.To));
            }

            if (_message.Cc.Count > 0)
            {
                lines.Add("Cc: " + string.Join(", ", _message.Cc));
            }

            lines.Add("Date: " + DateTimeOffset.FromUnixTimeSeconds(_message.Date).LocalDateTime.ToString("f", CultureInfo.CurrentCulture));
            return new PdfMessage(_message.Id, lines, _imagesShown);
        }
    }

    /// <summary>
    /// Gets the account of the message.
    /// </summary>
    internal uint Account => _message.Account;

    /// <summary>
    /// Occurs when a selection starts in the message, so the reader clears the selection of the other messages.
    /// </summary>
    internal event Action<MessageView>? SelectionStarted;

    /// <summary>
    /// Gets a value indicating whether text of the open message is selected. A header click then clears the selection
    /// and does not collapse the message. A collapsed message has no selection.
    /// </summary>
    internal bool HasSelection =>
        IsExpanded && (_canvas?.HasSelection == true || (PlainText.Visibility == Visibility.Visible && PlainText.SelectedText.Length > 0));

    /// <summary>
    /// Removes the selection of the message.
    /// </summary>
    internal void ClearSelection()
    {
        _canvas?.ClearSelection();
        if (PlainText.SelectedText.Length > 0)
        {
            PlainText.Select(PlainText.ContentStart, PlainText.ContentStart);
        }
    }

    /// <summary>
    /// Selects all the text of the open message.
    /// </summary>
    internal void SelectAll()
    {
        if (!IsExpanded)
        {
            return;
        }

        if (_canvas is { } canvas)
        {
            canvas.SelectAll();
        }
        else if (PlainText.Visibility == Visibility.Visible)
        {
            PlainText.SelectAll();
        }
    }

    /// <summary>
    /// Copies the selected text of the message as plain text.
    /// </summary>
    internal void CopySelection()
    {
        if (_canvas is { } canvas)
        {
            canvas.CopySelection();
        }
        else
        {
            TextMenu.Copy(PlainText.SelectedText);
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether the mail shows its original colors where dark colors apply. A message
    /// that expands later takes the value too.
    /// </summary>
    internal bool Original
    {
        get;
        set
        {
            field = value;
            if (_canvas is { } canvas && canvas.ShowOriginal != value)
            {
                canvas.ShowOriginal = value;
            }
        }
    }

    /// <inheritdoc/>
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    /// <summary>
    /// Gives a file size as people read it, such as <c>9 bytes</c>, <c>12 KB</c> or <c>3.4 MB</c>.
    /// </summary>
    /// <param name="bytes">The size in bytes.</param>
    /// <returns>The text.</returns>
    internal static string FormatSize(long bytes) => bytes switch
    {
        < 1024        => string.Format(CultureInfo.CurrentCulture, "{0} bytes", bytes),
        < 1024 * 1024 => string.Format(CultureInfo.CurrentCulture, "{0:0} KB", bytes / 1024.0),
        _             => string.Format(CultureInfo.CurrentCulture, "{0:0.#} MB", bytes / (1024.0 * 1024)),
    };

    private void OnExpandClick(object sender, RoutedEventArgs e) => Expand();

    /// <summary>
    /// Expands the message, or does nothing when it shows its body already.
    /// </summary>
    internal void ShowBody()
    {
        if (CollapsedLine.Visibility == Visibility.Visible)
        {
            Expand();
        }
    }

    /// <summary>
    /// Collapses the message to one line, or does nothing when it is collapsed already. The keyboard focus on the
    /// header moves to the collapsed line.
    /// </summary>
    internal void Collapse()
    {
        if (!IsExpanded)
        {
            return;
        }

        // The text that hides is not selected any more, so Ctrl+C cannot copy it.
        ClearSelection();
        FocusState focus         = Header.FocusState;
        Expanded.Visibility      = Visibility.Collapsed;
        CollapsedLine.Visibility = Visibility.Visible;
        ShowIds();
        if (focus != FocusState.Unfocused)
        {
            _ = CollapsedLine.Focus(focus);
        }

        ColorsChanged?.Invoke();
    }

    // UI Automation can still see the hidden state, so the IDs go to the state that shows.
    private void ShowIds()
    {
        string id     = _message.Id.ToString(CultureInfo.InvariantCulture);
        bool expanded = IsExpanded;
        AutomationProperties.SetAutomationId(CollapsedLine, expanded ? "" : "MessageExpand_" + id);
        AutomationProperties.SetAutomationId(CollapsedAvatar, expanded ? "" : "MessageAvatar_" + id);
        AutomationProperties.SetAutomationId(CollapsedSender, expanded ? "" : "MessageSender_" + id);
        AutomationProperties.SetAutomationId(Header, expanded ? "MessageHeader_" + id : "");
        AutomationProperties.SetAutomationId(Avatar, expanded ? "MessageAvatar_" + id : "");
        AutomationProperties.SetAutomationId(SenderText, expanded ? "MessageSender_" + id : "");
    }

    // A click: a press and a release of the left button within 4 DIPs, not on a button, and not at the end of a text
    // selection.
    // A left or right press on the sender name opens the contact card (R7a) and never collapses the message.
    private void OnHeaderPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(Header);
        if (IsExpanded && !_preview && InSender(e.OriginalSource as DependencyObject)
            && (point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed))
        {
            _press    = null;
            e.Handled = true;
            ContactCard.Show(SenderText, _message.Account, _message.FromName, _message.FromAddress);
            return;
        }

        _press             = point.Properties.IsLeftButtonPressed && !OnButton(e.OriginalSource as DependencyObject) ? point.Position : null;
    }

    private void OnHeaderPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_press is not { } press)
        {
            return;
        }

        _press   = null;
        Point at = e.GetCurrentPoint(Header).Position;
        if (Math.Abs(at.X - press.X) > 4 || Math.Abs(at.Y - press.Y) > 4)
        {
            return;
        }

        // As in a browser, a click away from the selection clears it first.
        if (HasSelection)
        {
            ClearSelection();
        }
        else
        {
            CollapseFromHeader();
        }
    }

    private void OnHeaderKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Enter or VirtualKey.Space)
        {
            e.Handled = true;
            CollapseFromHeader();
        }
    }

    private void CollapseFromHeader()
    {
        if (IsExpanded)
        {
            HeaderCollapsing?.Invoke(this);
            Collapse();
        }
    }

    private bool InSender(DependencyObject? element)
    {
        for (; element is not null && !ReferenceEquals(element, Header); element = VisualTreeHelper.GetParent(element))
        {
            if (ReferenceEquals(element, SenderText))
            {
                return true;
            }
        }

        return false;
    }

    private bool OnButton(DependencyObject? element)
    {
        for (; element is not null && !ReferenceEquals(element, Header); element = VisualTreeHelper.GetParent(element))
        {
            if (element is ButtonBase)
            {
                return true;
            }
        }

        return false;
    }

    private void Expand()
    {
        FocusState focus         = CollapsedLine.FocusState;
        CollapsedLine.Visibility = Visibility.Collapsed;
        Expanded.Visibility      = Visibility.Visible;
        ShowIds();
        if (focus != FocusState.Unfocused)
        {
            _ = Header.Focus(focus);
        }

        Opened?.Invoke();

        // The body is made once. A message that opens again shows it as it was.
        if (_bodyShown)
        {
            ColorsChanged?.Invoke();
            return;
        }

        _bodyShown = true;
        if (_message.Text is { } text)
        {
            ShowPlainText(text);
            HistoryButton.Visibility = _message.Quote is null ? Visibility.Collapsed : Visibility.Visible;
            return;
        }

        Paper.Visibility         = Visibility.Visible;
        AutomationProperties.SetAutomationId(MailLoading, "MailLoading_" + _message.Id.ToString(CultureInfo.InvariantCulture));
        _canvas                  = new MailCanvas(_message.Account, _message.Id, _imagesShown) { QuoteShown = false };
        if (Original)
        {
            _canvas.ShowOriginal = true;
        }

        _canvas.Opened          += doc => ImagesBar.Visibility = doc.HasRemoteImages && !_imagesShown && !_preview ? Visibility.Visible : Visibility.Collapsed;
        _canvas.Opened          += _ => ShowHistoryState();
        _canvas.Opened          += doc => CutNotice.Visibility = doc.Cut ? Visibility.Visible : Visibility.Collapsed;
        _canvas.LayoutChanged   += PlaceHideHistory;
        _canvas.Failed          += _showError;
        _canvas.LoadingChanged  += ShowLoading;
        _canvas.ColorsChanged   += ShowColors;
        _canvas.SelectionStarted += () => SelectionStarted?.Invoke(this);
        Paper.Child              = _canvas;
    }

    // =========================================================================
    // HISTORY
    // =========================================================================

    // "…" shows the history: HTML opens the canvas again with it, plain text adds it after the new text.
    private void OnHistoryClick(object sender, RoutedEventArgs e) => ShowHistory(true);

    /// <summary>
    /// Shows or hides the quoted history of the message. Shown, "Hide history" sits right above it.
    /// </summary>
    /// <param name="show">True to show the history.</param>
    internal void ShowHistory(bool show)
    {
        if (_canvas is { } canvas)
        {
            canvas.ShowQuote(show);
            return;
        }

        if (_message.Quote is not { } quote)
        {
            return;
        }

        // The history follows the new text in the same text, after the "Hide history" line.
        while (PlainText.Blocks.Count > 1)
        {
            PlainText.Blocks.RemoveAt(1);
        }

        _links.RemoveRange(_newLinks, _links.Count - _newLinks);

        if (show)
        {
            PlainText.Blocks.Add(new Paragraph { Inlines = { new InlineUIContainer { Child = HideHistory() } } });
            PlainText.Blocks.Add(Linked(quote));
        }

        HistoryButton.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
    }

    // The "…" button and "Hide history" follow the state of the canvas after each open.
    private void ShowHistoryState()
    {
        if (_canvas is not { } canvas)
        {
            return;
        }

        HistoryButton.Visibility = canvas.HasQuote && !canvas.QuoteShown ? Visibility.Visible : Visibility.Collapsed;
        PlaceHideHistory();
    }

    // "Hide history" lies over the canvas in the 32 DIP gap before the shown history.
    private void PlaceHideHistory()
    {
        if (_canvas is not { } canvas)
        {
            return;
        }

        Button hide = HideHistory();
        if (canvas.QuoteShown && canvas.QuoteTop is { } top)
        {
            if (hide.Parent is null)
            {
                Body.Children.Add(hide);
            }

            hide.Margin     = new Thickness(Paper.Padding.Left, Paper.Padding.Top + top + 6, 0, 0);
            hide.Visibility = Visibility.Visible;
        }
        else
        {
            hide.Visibility = Visibility.Collapsed;
        }
    }

    // The text button "Hide history" (Spark copy): 12 px, SemiBold, the accent text color, no frame.
    private Button HideHistory()
    {
        if (_hideHistory is { } made)
        {
            return made;
        }

        _hideHistory = new Button
        {
            Content             = "Hide history",
            FontSize            = 12,
            FontWeight          = Windows.UI.Text.FontWeights.SemiBold,
            Padding             = new Thickness(0),
            MinHeight           = 0,
            Background          = new SolidColorBrush(Windows.UI.Colors.Transparent),
            BorderThickness     = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment   = VerticalAlignment.Top,
        };
        if (Application.Current.Resources.TryGetValue("AccentTextFillColorPrimaryBrush", out object accent) && accent is Brush brush)
        {
            _hideHistory.Foreground = brush;
        }

        AutomationProperties.SetAutomationId(_hideHistory, "HideHistory_" + _message.Id.ToString(CultureInfo.InvariantCulture));
        _hideHistory.Click += (_, _) => ShowHistory(false);
        return _hideHistory;
    }

    // The ring on the paper while the body renders. The paper is then 246 tall: 100, the ring of 46, and 100.
    private void ShowLoading(bool loading)
    {
        MailLoading.IsActive   = loading;
        MailLoading.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        Paper.MinHeight        = loading ? 246 : 0;
    }

    // The paper takes the color of the canvas.
    private void ShowColors()
    {
        if (_canvas is { } canvas)
        {
            Paper.Background = new SolidColorBrush(canvas.Paper);
            ColorsChanged?.Invoke();
        }
    }

    // A paragraph of plain text with its web links. The core makes the same web links for the canvas. Punctuation at
    // the end usually ends the sentence, not the URL.
    private Paragraph Linked(string text)
    {
        var paragraph = new Paragraph();
        text          = text.ReplaceLineEndings("\n").TrimEnd();
        int done      = 0;
        foreach (Match match in WebLink().Matches(text))
        {
            string url = match.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '\'');
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            {
                continue;
            }

            paragraph.Inlines.Add(new Run { Text = text[done..match.Index] });
            var link = new Hyperlink { Inlines = { new Run { Text = url } } };
            link.Click += async (_, _) => await MailCanvas.OpenLinkAsync(uri);
            paragraph.Inlines.Add(link);
            _links.Add((link, uri));
            done = match.Index + url.Length;
        }

        paragraph.Inlines.Add(new Run { Text = text[done..] });
        return paragraph;
    }

    private void ShowPlainText(string text)
    {
        AutomationProperties.SetAutomationId(PlainText, "MailText_" + _message.Id.ToString(CultureInfo.InvariantCulture));
        PlainText.Blocks.Add(Linked(text));
        PlainText.Visibility = Visibility.Visible;

        // The menu of the mail replaces the menu of the text, and no stock popup shows over a selection.
        // The window sends Ctrl+C to CopySelection.
        PlainText.ContextFlyout     = null;
        PlainText.SelectionFlyout   = null;
        PlainText.ContextRequested += OnPlainTextContextRequested;
        PlainText.AddHandler(KeyDownEvent, new KeyEventHandler(OnPlainTextKeyDown), handledEventsToo: true);
        PlainText.SelectionChanged += (_, _) =>
        {
            if (PlainText.SelectedText.Length > 0)
            {
                SelectionStarted?.Invoke(this);
            }
        };
        // Text selection can handle the moves, so the handler takes handled moves too. Shown history can add links.
        PlainText.AddHandler(PointerMovedEvent, new PointerEventHandler(OnPlainTextPointerMoved), handledEventsToo: true);
        _newLinks = _links.Count;
    }

    // The island does not show the hand over a Hyperlink, so the text shows it on each move over a link.
    // The page keys on the plain text page the reader with the same step as HTML mail (90 %, no animation). A focused
    // link takes Space to open.
    private void OnPlainTextKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool linkSpace = e.Key == VirtualKey.Space && FocusManager.GetFocusedElement(XamlRoot) is Hyperlink;
        if (!e.Handled && !linkSpace)
        {
            e.Handled = HorizontalScroll.PageOuter(PlainText, e.Key);
        }
    }

    private void OnPlainTextPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (LinkAt(e.GetCurrentPoint(PlainText).Position) is not null)
        {
            PointerCursor.Show(PointerCursor.Hand);
        }
    }

    // A right-click never clears the selection.
    private void OnPlainTextContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        e.Handled    = true;
        bool pointer = e.TryGetPosition(PlainText, out Point at);
        Uri? link    = pointer ? LinkAt(at) : null;
        TextMenu.Show(PlainText, at, link, PlainText.SelectedText.Length > 0, CopySelection, SelectAll);
    }

    // The web link at a point of the text, or null. The pointer must be on the line of the nearest position and near
    // it, so the empty space after a line is not on the link.
    private Uri? LinkAt(Point point)
    {
        if (_links.Count == 0 || PlainText.GetPositionFromPoint(point) is not { } at)
        {
            return null;
        }

        Rect box  = at.GetCharacterRect(LogicalDirection.Forward);
        bool near = point.Y >= box.Top && point.Y <= box.Bottom && Math.Abs(point.X - box.Left) <= 12;
        return near ? _links.Find(link => at.Offset >= link.Link.ElementStart.Offset && at.Offset <= link.Link.ElementEnd.Offset).Uri : null;
    }

    [GeneratedRegex(@"https?://[^\s<>""]+", RegexOptions.IgnoreCase)]
    private static partial Regex WebLink();

    private void OnShowImagesClick(object sender, RoutedEventArgs e)
    {
        _imagesShown         = true;
        ImagesBar.Visibility = Visibility.Collapsed;
        _canvas?.ShowImages();
    }

    // A chip with the Windows file icon (the glyph when there is none), the name and the size. A click opens the file;
    // the right-click menu has Open and Save….
    private Button MakeChip(Attachment attachment)
    {
        string size  = FormatSize(attachment.Size);
        string index = attachment.Index.ToString(CultureInfo.InvariantCulture);
        var glyph    = new FontIcon { FontSize = 16, Glyph = attachment.Mime.StartsWith("image/", StringComparison.Ordinal) ? "" : "" };
        var icon     = new Image { Width = 20, Height = 20, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(icon, "AttachmentIcon_" + index);
        var chip = new Button
        {
            Padding = new Thickness(10, 6, 12, 6),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing     = 8,
                Children    =
                {
                    glyph,
                    icon,
                    new TextBlock { Text = attachment.Name, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 240, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = size, VerticalAlignment = VerticalAlignment.Center, Style = (Style)Resources["ChipSizeStyle"] },
                },
            },
        };
        // The shell icon at the display scale, once the chip is in the window.
        chip.Loaded += (_, _) =>
        {
            if (FileIcons.For(attachment.Name, 20, chip.XamlRoot?.RasterizationScale ?? 1) is { } source)
            {
                icon.Source      = source;
                icon.Visibility  = Visibility.Visible;
                glyph.Visibility = Visibility.Collapsed;
            }
        };
        AutomationProperties.SetAutomationId(chip, "Attachment_" + index);
        // Ruling: the accessible name is the file name only.
        AutomationProperties.SetName(chip, attachment.Name);
        ToolTipService.SetToolTip(chip, "Open");
        chip.Click        += (_, _) => Open(attachment);
        chip.ContextFlyout = new MenuFlyout
        {
            Items =
            {
                MailListView.MenuItem("MenuOpenAttachment", "Open", "", () => Open(attachment)),
                MailListView.MenuItem("MenuSaveAttachment", "Save…", "", () => Save(attachment)),
            },
        };
        return chip;
    }

    // The file name of an attachment with the characters Windows refuses replaced. An empty name, dots only or a
    // device name (CON, NUL.txt, COM1…) gets "_" in front, so the path is never the folder, its parent or a device.
    private static string SafeName(Attachment attachment)
    {
        string name = string.Concat(Path.GetFileName(attachment.Name).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
        string stem = Path.GetFileNameWithoutExtension(name).TrimEnd('.', ' ');
        bool device = stem.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" || ReservedPort().IsMatch(stem);
        return name.Trim('.').Length == 0 || device ? "_" + name : name;
    }

    [GeneratedRegex(@"^(COM|LPT)[0-9¹²³]$", RegexOptions.IgnoreCase)]
    private static partial Regex ReservedPort();

    // The core writes a temp copy (with the Mark of the Web), and Windows opens it with its app. A test run writes the
    // path to opened-file.txt in its data folder instead.
    // A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    private async void Open(Attachment attachment)
    {
        string folder = Path.Combine(App.OpenedFolder, $"{_message.Account}-{_message.Id}-{attachment.Index}");
        string path   = Path.Combine(folder, SafeName(attachment));
        try
        {
            // A copy from an earlier click is opened again, not written again: the app that has it open may hold it.
            if (new FileInfo(path) is not { Exists: true } copy || copy.Length != attachment.Size)
            {
                _ = Directory.CreateDirectory(folder);
                await CoreClient.CallAsync(new SaveAttachmentRequest(_message.Account, _message.Id, attachment.Index, path));
            }
        }
        catch (CoreException ex)
        {
            _showError(ex.Message);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error(ex, handled: true);
            _showError("Windows blocked this file from opening. Save it instead.");
            return;
        }

        if (TestHooks.DataDir is { } dataDir)
        {
            await File.WriteAllTextAsync(Path.Combine(dataDir, "opened-file.txt"), path);
            return;
        }

        bool opened;
        try
        {
            opened = await Launcher.LaunchFileAsync(await StorageFile.GetFileFromPathAsync(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            AppLog.Error(ex, handled: true);
            opened = false;
        }

        if (!opened)
        {
            _showError("Windows blocked this file from opening. Save it instead.");
        }
    }

    // Asks where to save, then the core writes the file. The file type list is a named List, because Native AOT makes
    // WinRT wrappers only for the conversions that it can see. When the save fails, the empty file that the picker made
    // is deleted. A file that was there before stays, because the user chose to replace it and its data can still be
    // in it.
    // A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    private async void Save(Attachment attachment)
    {
        nint owner = XamlWindow.HwndFor(XamlRoot);
        if (owner == 0)
        {
            return;
        }

        StorageFile? file;
        try
        {
            string name      = SafeName(attachment);
            string extension = Path.GetExtension(name);
            var picker       = new FileSavePicker
            {
                SuggestedFileName      = Path.GetFileNameWithoutExtension(name),
                SuggestedStartLocation = PickerLocationId.Downloads,
            };
            var choices = new List<string> { extension.Length > 1 ? extension : ".bin" };
            picker.FileTypeChoices.Add("File", choices);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, owner);
            file = await picker.PickSaveFileAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Error(ex, handled: true);
            _showError($"Could not open the save dialog for {attachment.Name}.");
            return;
        }

        if (file is null)
        {
            return;
        }

        // The picker makes an empty file for a new name. An existing file keeps its size until the core writes it.
        // An empty file that was there before has no data to lose, so the delete is safe.
        var info     = new FileInfo(file.Path);
        bool created = !info.Exists || info.Length == 0;
        try
        {
            await CoreClient.CallAsync(new SaveAttachmentRequest(_message.Account, _message.Id, attachment.Index, file.Path));
        }
        catch (CoreException ex)
        {
            _showError(ex.Message);
            if (created)
            {
                await DeleteQuietlyAsync(file);
            }
        }
    }

    private static async Task DeleteQuietlyAsync(StorageFile file)
    {
        try
        {
            await file.DeleteAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Error(ex, handled: true);
        }
    }
}

/// <summary>
/// The header of an open message: the avatar, the sender, the recipients and the time. A control with a UI Automation
/// element, so it takes the keyboard focus and a screen reader names it.
/// </summary>
public sealed partial class MessageHeader : ContentControl
{
    /// <summary>
    /// Gives the header a UI Automation element.
    /// </summary>
    /// <returns>The automation peer of the header.</returns>
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
