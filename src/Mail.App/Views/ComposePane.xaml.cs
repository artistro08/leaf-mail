using Mail.App.Core;
using Mail.App.Windowing;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Muxc = Microsoft.UI.Xaml.Controls;

namespace Mail.App.Views;

/// <summary>
/// Writes a new message, a reply or a forward. The main window shows one pane in its dock at the bottom right of the
/// island, as Spark does. Pop out moves the draft into its own window, <see cref="ComposeWindow"/>, which holds a new
/// pane with the same state. See <see cref="Export"/> and <see cref="Import"/>.
/// </summary>
/// <remarks>
/// <para>
/// For a reply or a forward, the <c>compose</c> call of the core gives the prefilled fields: the recipients, the
/// subject and the quote (the quote of a reply, or the forwarded message). The quote waits rolled up under the "…"
/// button, which shows and hides it in its own box. The send and the save always give the text of that box apart from
/// the body, so the core adds it after the body and the signature, also after the user rolled it up again. The send
/// also gives the ID of the source message, so the core can add the thread headers.
/// </para>
/// <para>
/// The pane checks the addresses before the send. See <see cref="ParseAddresses"/>. A failed send keeps the draft and
/// shows the error. Discard asks first when the pane has text of the user.
/// </para>
/// <para>
/// The pane saves the draft to the Drafts folder of Gmail 2 s after the last change, and on Close, Minimize, Pop out
/// and when the window closes. Each save replaces the previous one: the core appends the new draft first, then deletes
/// the old one. A failed save keeps the text in the pane and shows "Couldn't save the draft." until a save succeeds.
/// See <see cref="SaveAsync"/>.
/// </para>
/// </remarks>
public sealed partial class ComposePane : UserControl
{
    private string _kind = "new";
    private long? _sourceId;
    private uint _account;

    // The accounts that filled the From box. The shared list can change while a draft is open.
    private List<Account> _fromAccounts = [];
    private (string To, string Cc, string Bcc, string Subject, string Body, string Quote) _prefill = ("", "", "", "", "", "");
    private bool _busy;
    private TaskCompletionSource? _sendDone;
    private int _version;

    // The Gmail draft of this compose and its account. Pop out copies them.
    private string? _draftId;
    private uint _draftAccount;

    // The thread headers of an opened draft. A save and a send keep them when the answered message is not stored.
    private string? _inReplyTo;
    private IReadOnlyList<string>? _references;

    // The chosen signature: a sendAs address or "local", "" for No signature, or null until the default is known.
    // The signatures of the From account fill the picker; a newer load drops the reply of an older one.
    private string? _signature;

    // The text of the chosen signature that the pane put at the end of the body, or "" for none, and the block as a
    // live range of the document, or null. See ShowSignature.
    private string _signatureText = "";
    private ITextRange? _signatureRange;

    // What the signature block was made from: the signature HTML, or its plain text. A reload of the same one leaves
    // the block as it is.
    private string _signatureSource = "";

    // The HTML of the signature block as the pane put it there, to see edits of format only: bold, a color, a link.
    private string _signatureHtml = "";

    // Until Edit, the signature shows below the body as the mail shows it, and the "…" button hides and shows it.
    // _signatureCard names the account and the sendAs of the canvas on the paper, so a reload keeps it.
    private bool _signatureEdited;
    private bool _signatureShown = true;
    private string? _signatureCard;

    // After Edit, the "…" button takes the signature block, and what follows it, out of the editor while it is hidden.
    // Its HTML puts it back as it was, with its pictures (RTF of the editor drops them); the text and the HTML go out
    // in its place; Kept says whether the block was unchanged, so the send names the stored signature. Null while
    // nothing is hidden. See HideEditedSignature.
    private string? _hiddenBlock;
    private string _hiddenText = "";
    private string _hiddenHtml = "";
    private bool _hiddenKept;
    private int _hiddenLines;

    // The fields of a draft with nothing of the user: the prefilled To, Cc, Bcc, Subject, quote and forwarded files.
    // A draft with these and an empty body is never saved. See IsEmpty.
    private (string To, string Cc, string Bcc, string Subject, string Quote, string Files) _defaults = ("", "", "", "", "", "");
    private List<Attachment> _files = [];
    private SignaturesReply? _signatures;
    private Task _signaturesLoading = Task.CompletedTask;
    private int _signatureCall;
    private bool _fillingPicker;
    private bool _fillingFrom;

    // Auto-save: the timer waits 2 s after the last change. One save runs at a time. The fields of the last save, so
    // an unchanged draft is not saved again.
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private Task<bool> _saving                  = Task.FromResult(true);
    private SavedFields? _saved;

    // Address suggestions: the field that asks, and the number of the newest search, so an older reply is dropped.
    private readonly DispatcherTimer _suggestTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private TextBox? _suggestBox;
    private int _suggestCall;

    // The field that got the last key of the user, the IME state, and the place of the field while the list shows.
    private TextBox? _keyBox;
    private bool _composing;
    private UIElement? _suggestRoot;
    private Rect _suggestPlace;
    private readonly PointerEventHandler _outsidePress;

    /// <summary>
    /// Creates a closed pane. <see cref="Open"/> or <see cref="Import"/> shows it.
    /// </summary>
    public ComposePane()
    {
        InitializeComponent();
        Visibility = Visibility.Collapsed;

        foreach (TextBox box in (TextBox[])[ToBox, CcBox, BccBox])
        {
            box.TextChanged              += OnAddressTextChanged;
            box.PreviewKeyDown           += OnAddressKeyDown;
            box.LostFocus                += OnSuggestLostFocus;
            box.TextCompositionStarted   += OnAddressCompositionStarted;
            box.TextCompositionEnded     += OnAddressCompositionEnded;
        }

        foreach (TextBox box in (TextBox[])[ToBox, CcBox, BccBox, SubjectBox, QuoteBox])
        {
            box.TextChanged += (_, _) => ScheduleSave();
        }

        BodyBox.TextChanged += (_, _) => ScheduleSave();
        _saveTimer.Tick     += (_, _) => _ = SaveAsync();

        // The format bar has the formats, so the menu of the body has no Bold, Italic or Underline. The menu fills its
        // commands as it opens, so they go after that.
        BodyBox.Loaded += (_, _) =>
        {
            if (BodyBox.ContextFlyout is TextCommandBarFlyout menu)
            {
                menu.Opening -= OnBodyMenuOpening;
                menu.Opening += OnBodyMenuOpening;
            }
        };

        // The editor grows with its text inside the one body scroller, so the scroller follows the caret.
        BodyBox.SelectionChanged += (_, _) => KeepCaretInView();
        BodyBox.SizeChanged      += (_, _) => KeepCaretInView();

        _outsidePress               = OnOutsidePress;
        SuggestionsList.LostFocus  += OnSuggestLostFocus;
        SubjectBox.TextChanged     += (_, _) => ShowHeading();

        _suggestTimer.Tick += (_, _) =>
        {
            _suggestTimer.Stop();
            Suggest();
        };
    }

    /// <summary>
    /// Occurs after the pane closes, when the user closes, discards or sends the message, or after a pop out.
    /// </summary>
    internal event Action? Closed;

    /// <summary>
    /// Occurs when the user presses Pop out. The owner moves the draft into its own window.
    /// </summary>
    internal event Action? PopOutRequested;

    /// <summary>
    /// Occurs after a send, when the pane closed: the core holds the message for the Undo Send Timer. It gives the state
    /// of the pane before the send, the undo token and the hold in milliseconds. The owner shows the send toast, and its
    /// Undo opens the state again. See <see cref="Import"/>.
    /// </summary>
    internal event Action<ComposeState, ulong, ulong>? Sent;

    /// <summary>
    /// Occurs when the pane goes to the strip or back. See <see cref="IsMinimized"/>.
    /// </summary>
    internal event Action? MinimizedChanged;

    /// <summary>
    /// Occurs when <see cref="Heading"/> changes.
    /// </summary>
    internal event Action? HeadingChanged;

    /// <summary>
    /// Gets whether the pane had the focus when it closed last. The owner then puts the focus back.
    /// </summary>
    internal bool HadFocus { get; private set; }

    /// <summary>
    /// Occurs when Gmail refused the app password on send, with the account. The window then shows sign-in, and the
    /// draft stays open.
    /// </summary>
    internal event Action<uint>? SignInAgainRequested;

    /// <summary>
    /// Gets the account that sends the draft.
    /// </summary>
    internal uint Account => _account;

    /// <summary>
    /// Gets the kind of the draft: <c>new</c>, <c>reply</c>, <c>reply_all</c> or <c>forward</c>.
    /// </summary>
    internal string Kind => _kind;

    /// <summary>
    /// Gets the title of the kind: "New message", "Reply", "Reply all" or "Forward".
    /// </summary>
    internal string Title => _kind switch
    {
        "reply"     => "Reply",
        "reply_all" => "Reply all",
        "forward"   => "Forward",
        _           => "New message",
    };

    /// <summary>
    /// Gets the subject once the user typed one, else <see cref="Title"/>. The strip and the pop-out window show it.
    /// </summary>
    internal string Heading => SubjectBox.Text.Trim() is { Length: > 0 } subject ? subject : Title;

    /// <summary>
    /// Gets a value indicating whether the pane shows.
    /// </summary>
    internal bool IsOpen => Visibility == Visibility.Visible;

    /// <summary>
    /// Gets whether the pane shows only its header, as the 40 px strip of the dock.
    /// </summary>
    internal bool IsMinimized { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the pane shows a draft that the user changed.
    /// </summary>
    internal bool HasChanges => IsOpen && Current() != _prefill;

    /// <summary>
    /// Gets the Gmail ID of the saved draft of this compose, or null before the first save.
    /// </summary>
    internal string? DraftId => _draftId;

    /// <summary>
    /// Gets whether a send or a Discard runs. Pop out, Close and a second send wait until it ends.
    /// </summary>
    internal bool IsBusy => _busy;

    /// <summary>
    /// Gets a task that completes when the send that runs ends. It is complete when no send runs.
    /// </summary>
    internal Task Sending => _sendDone?.Task ?? Task.CompletedTask;

    /// <summary>
    /// Gets whether the draft has changes that are not in Gmail yet. An unchanged new message or reply, a draft during
    /// a send or Discard, and a draft of an account that is gone need no save.
    /// </summary>
    internal bool NeedsSave =>
        IsOpen
        && !_busy
        && Snapshot() != _saved
        && !IsEmpty
        && (_draftId is not null || Current() != _prefill)
        && AccountColors.Accounts.Any(a => a.Number == _account);

    // True while the draft has nothing of the user: no body text and no pasted picture, and the prefilled To, Cc, Bcc,
    // Subject, quote and files. The signature that the pane added is not body until the user edits it.
    private bool IsEmpty =>
        string.IsNullOrWhiteSpace(BodyText)
        && (ToBox.Text, CcBox.Text, BccBox.Text, SubjectBox.Text, QuoteBox.Text, FilesKey) == _defaults
        && !BodyHasPicture;

    // True when the body holds a picture (U+FFFC), not counting the signature that the pane added.
    private bool BodyHasPicture
    {
        get
        {
            BodyBox.Document.GetText(TextGetOptions.None, out string raw);
            return raw.AsSpan(0, Math.Min(raw.Length, BodyPart().End)).Contains('\uFFFC');
        }
    }

    // The files of the draft, as one text to compare.
    private string FilesKey => string.Join(",", _files.Select(file => file.Index));

    /// <summary>
    /// Makes this pane the content of the pop-out window: the window has its own title bar, so the header with
    /// Minimize, Pop out and Close goes.
    /// </summary>
    internal void MakePopOut() => Header.Visibility = Visibility.Collapsed;

    /// <summary>
    /// Shows an empty draft, or the prefilled draft of a reply or a forward.
    /// </summary>
    /// <param name="kind"><c>new</c>, <c>reply</c>, <c>reply_all</c> or <c>forward</c>.</param>
    /// <param name="sourceId">The message to answer or forward. Null for <c>new</c>.</param>
    /// <param name="account">
    /// The account that sends the message. The source message is in this account. A new message can pick another
    /// account in <c>ComposeFrom</c>.
    /// </param>
    /// <param name="to">The address for To of a new message, as the contact card gives it, or null.</param>
    /// <remarks>
    /// A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    /// </remarks>
    internal async void Open(string kind, long? sourceId, uint account, string? to = null)
    {
        int version = ++_version;
        _kind       = kind;
        _sourceId   = sourceId;
        _account    = account;
        _busy         = false;
        _draftId      = null;
        _draftAccount = account;
        _saved        = null;
        _inReplyTo    = null;
        _references   = null;
        _signature    = null;
        _signatureEdited = false;
        _signatureShown  = true;
        SetMinimized(false);
        ShowFrom(kind == "new");
        LoadSignatures();
        Fill(new Draft(to is null ? (string[])[] : [to], (string[])[], "", ""));
        HideError();
        DraftStatus.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Visible;
        ShowHeading();

        if (kind != "new")
        {
            Draft? draft;
            try
            {
                draft = await CoreClient.CallAsync<Draft>(new ComposeRequest(account, kind, sourceId));
            }
            catch (CoreException ex)
            {
                if (version == _version)
                {
                    ShowError(ex.Message);
                }

                return;
            }

            // The user closed the pane, opened another draft, or started to type during the call.
            if (draft is null || version != _version || !IsOpen || Current() != _prefill)
            {
                return;
            }

            Fill(draft);
        }

        FocusStart();
    }

    /// <summary>
    /// Shows a saved draft of the Drafts view. The next save replaces it.
    /// </summary>
    /// <param name="account">The account of the draft.</param>
    /// <param name="id">The ID of the draft row.</param>
    /// <remarks>
    /// A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    /// </remarks>
    internal async void OpenDraft(uint account, long id)
    {
        int version = ++_version;
        _kind         = "new";
        _sourceId     = null;
        _account      = account;
        _busy         = false;
        _draftId      = null;
        _draftAccount = account;
        _saved        = null;
        _inReplyTo    = null;
        _references   = null;
        _signature    = null;
        _signatureEdited = false;
        _signatureShown  = true;
        SetMinimized(false);
        ShowFrom(canChange: false);
        Fill(new Draft([], [], "", ""));
        HideError();
        DraftStatus.Visibility = Visibility.Collapsed;
        Visibility             = Visibility.Visible;
        ShowHeading();

        OpenedDraft? draft;
        try
        {
            draft = await CoreClient.CallAsync<OpenedDraft>(new DraftOpenRequest(account, id));
        }
        catch (CoreException ex)
        {
            if (version == _version)
            {
                ShowError(ex.Message);
            }

            return;
        }

        // The user closed the pane, opened another draft, or started to type during the call.
        if (draft is null || version != _version || !IsOpen || Current() != _prefill)
        {
            return;
        }

        // A quote that the user did not change comes apart from the body, rolled up. Else the body holds it.
        _kind       = draft.Kind;
        _sourceId   = draft.SourceId;
        _draftId    = draft.DraftId;
        _inReplyTo  = draft.InReplyTo;
        _references = draft.References;
        _signature  = draft.Signature ?? "";
        ShowFrom(draft.Kind == "new");
        LoadSignatures();
        ToBox.Text      = string.Join(", ", draft.To);
        CcBox.Text      = string.Join(", ", draft.Cc);
        BccBox.Text     = string.Join(", ", draft.Bcc);
        SubjectBox.Text = draft.Subject;
        SetBody(draft.Body, draft.Html);
        SetQuote(draft.Quote, shown: false);
        ShowFiles(draft.Attachments);
        _prefill        = Current();
        _saved          = Snapshot();

        // The prefilled fields of the first open are unknown here, so only blank fields count as empty. The quote of the
        // answered message is not the user's. Files are: a saved draft with files is never empty.
        _defaults = ("", "", "", "", QuoteBox.Text, "");
        ShowCcBcc(draft.Cc.Count + draft.Bcc.Count > 0);
        ShowHeading();
        FocusStart();
    }

    /// <summary>
    /// Saves the draft to the Drafts folder of Gmail when <see cref="NeedsSave"/>. The previous draft of this compose
    /// goes after the new one exists. Saves run one at a time.
    /// </summary>
    /// <returns>
    /// True when the draft is saved or needs no save. False when the save failed: the pane keeps the text and shows
    /// "Couldn't save the draft.". The next change or Close tries again.
    /// </returns>
    internal Task<bool> SaveAsync()
    {
        _saveTimer.Stop();
        return _saving = SaveAfterAsync(_saving);
    }

    // Each save waits for the save before it. All of them run on the UI thread.
    private async Task<bool> SaveAfterAsync(Task<bool> before)
    {
        _ = await before;
        return !NeedsSave || await SaveOnceAsync();
    }

    // Sends one save to the core. A draft that moved to another account in From goes from the old account after the
    // save. An address that is not valid yet stays out of the draft, and stays in the box.
    private async Task<bool> SaveOnceAsync()
    {
        // The save names the signature, so a load of the picker ends first. An Open or a Close during the wait shows
        // other fields: this save is then not for them.
        int version = _version;
        while (!_signaturesLoading.IsCompleted)
        {
            await _signaturesLoading;
        }

        if (version != _version)
        {
            return true;
        }

        if (TestHooks.SaveDelay > 0)
        {
            await Task.Delay((int)TestHooks.SaveDelay);
            if (version != _version)
            {
                return true;
            }
        }

        SavedFields text = Snapshot();
        uint account     = _account;
        string? old      = _draftId;
        uint oldAccount  = _draftAccount;
        DraftSaveRequest request = SaveRequest();

        DraftSaved? saved;
        try
        {
            saved = await CoreClient.CallAsync<DraftSaved>(request);
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
            saved = null;
        }

        if (saved is null)
        {
            if (version == _version)
            {
                DraftStatus.Visibility = Visibility.Visible;
            }

            return false;
        }

        // Gmail has the draft, but its ID is unknown: the previous draft stays, and the text counts as saved.
        if (saved.DraftId is null)
        {
            if (version == _version)
            {
                _saved                 = text;
                DraftStatus.Visibility = Visibility.Collapsed;
            }

            return true;
        }

        if (old is not null && oldAccount != account)
        {
            _ = DeleteDraftAsync(oldAccount, old);
        }

        // The pane closed or shows another draft. The saved draft stays in Drafts.
        if (version != _version)
        {
            return true;
        }

        _draftId               = saved.DraftId;
        _draftAccount          = account;
        _saved                 = text;
        DraftStatus.Visibility = Visibility.Collapsed;
        return true;
    }

    // The save request of the fields as they show now. An address that is not valid yet goes in Unfinished.
    private DraftSaveRequest SaveRequest()
    {
        var unfinishedTo  = new List<string>();
        var unfinishedCc  = new List<string>();
        var unfinishedBcc = new List<string>();
        return new DraftSaveRequest(
            _account,
            _draftAccount == _account ? _draftId : null,
            _kind,
            ParseAddresses(ToBox.Text, unfinishedTo),
            ParseAddresses(CcBox.Text, unfinishedCc),
            ParseAddresses(BccBox.Text, unfinishedBcc),
            SubjectBox.Text,
            BodyText,
            QuoteToSend,
            false,
            ReplyToId: _kind is "reply" or "reply_all" ? _sourceId : null,
            ForwardId: _kind == "forward" ? _sourceId : null,
            Unfinished: new UnfinishedAddresses(unfinishedTo, unfinishedCc, unfinishedBcc),
            InReplyTo: _inReplyTo,
            References: _references,
            Signature: SignatureToSend,
            ForwardAttachments: ForwardFiles,
            Html: BodyHtml);
    }

    /// <summary>
    /// Saves the draft at once and blocks for at most <paramref name="bound"/>, for the end of the Windows session, when
    /// the process can stop as soon as the handler returns. A save that already runs is left to finish by itself.
    /// </summary>
    /// <param name="bound">The longest wait.</param>
    internal void SaveNow(TimeSpan bound)
    {
        if (!NeedsSave || !_saving.IsCompleted)
        {
            return;
        }

        _saveTimer.Stop();
        try
        {
            // The core call runs on the thread pool, so the wait on the UI thread cannot block it.
            _ = CoreClient.CallAsync<DraftSaved>(SaveRequest()).Wait(bound);
        }
        catch (AggregateException ex) when (ex.InnerException is CoreException core)
        {
            AppLog.Error(core, handled: true);
        }
    }

    // Deletes a Gmail draft. A failure only goes to the log: the core keeps the delete and tries again.
    private static async Task DeleteDraftAsync(uint account, string draftId)
    {
        try
        {
            await CoreClient.CallAsync(new DraftDeleteRequest(account, draftId));
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
        }
    }

    // Each change of a field starts the 2 s wait again.
    private void ScheduleSave()
    {
        if (!IsOpen)
        {
            return;
        }

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    // The fields that a save writes.
    private SavedFields Snapshot() =>
        new(_account, ToBox.Text, CcBox.Text, BccBox.Text, SubjectBox.Text, BodyHtml, QuoteBox.Text, _signature, string.Join(",", ForwardFiles));

    // =========================================================================
    // FORWARD ATTACHMENTS
    // =========================================================================

    // The indexes of the kept files of a forward, for the core.
    private int[] ForwardFiles => _kind == "forward" ? [.. _files.Select(file => file.Index)] : [];

    // Shows the kept files of a forward as chips under the subject: the name, the size, and a remove button.
    private void ShowFiles(IReadOnlyList<Attachment>? files)
    {
        _files = files is null ? [] : [.. files];
        ComposeAttachments.Children.Clear();
        foreach (Attachment file in _files)
        {
            ComposeAttachments.Children.Add(MakeFileChip(file));
        }

        ComposeAttachmentsScroller.Visibility = _files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // A chip: the name and the size, then the remove glyph. Removing one drops it from this forward.
    private Border MakeFileChip(Attachment file)
    {
        string index = file.Index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var remove   = new Button
        {
            Content         = new FontIcon { Glyph = "\uE711", FontSize = 10 },
            Padding         = new Thickness(4),
            MinWidth        = 0,
            MinHeight       = 0,
            Background      = new SolidColorBrush(Windows.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetAutomationId(remove, "RemoveAttachment_" + index);
        AutomationProperties.SetName(remove, "Remove attachment");
        ToolTipService.SetToolTip(remove, "Remove attachment");
        remove.Click += (_, _) =>
        {
            ShowFiles(_files.Where(kept => kept.Index != file.Index).ToArray());
            ScheduleSave();
        };

        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        // The Windows file icon, or the glyph when there is none.
        var glyph = new FontIcon { Glyph = "\uE8A5", FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        var icon  = new Image { Width = 16, Height = 16, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(icon, "ComposeAttachmentIcon_" + index);
        line.Loaded += (_, _) =>
        {
            if (FileIcons.For(file.Name, 16, line.XamlRoot?.RasterizationScale ?? 1) is { } source)
            {
                icon.Source      = source;
                icon.Visibility  = Visibility.Visible;
                glyph.Visibility = Visibility.Collapsed;
            }
        };
        line.Children.Add(glyph);
        line.Children.Add(icon);
        line.Children.Add(new TextBlock { Text = file.Name, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        line.Children.Add(new TextBlock { Text = MessageView.FormatSize(file.Size), Style = (Style)Resources["FileChipSizeStyle"] });
        line.Children.Add(remove);
        var chip = new Border { Child = line, Style = (Style)Resources["FileChipStyle"] };
        AutomationProperties.SetAutomationId(chip, "ComposeAttachment_" + index);
        AutomationProperties.SetName(chip, $"{file.Name}, {MessageView.FormatSize(file.Size)}");
        return chip;
    }

    /// <summary>
    /// Gives the whole state of the open draft, so a new pane can take it over. See <see cref="Import"/>.
    /// </summary>
    /// <returns>The state.</returns>
    internal ComposeState Export()
    {
        // A hidden edited signature goes back into the editor first, so the HTML of the body has it.
        ShowEditedSignature();
        return new(
        _kind,
        _account,
        _sourceId,
        ToBox.Text,
        CcBox.Text,
        BccBox.Text,
        CcRow.Visibility == Visibility.Visible,
        SubjectBox.Text,
        BodyText,
        QuoteBox.Text,
        QuoteBox.Visibility == Visibility.Visible,
        _files,
        _prefill,
        _signature,
        _draftId,
        BodyBox.Document.Selection.StartPosition,
        Snapshot() == _saved,
        _draftAccount,
        _inReplyTo,
        _references,
        BodyMarkup,
        _signatureText,
        _signatureRange?.StartPosition ?? -1,
        _signatureRange?.EndPosition ?? -1,
        _signatureSource,
        _signatureHtml,
        _signatureEdited,
        _signatureShown,
        _defaults);
    }

    /// <summary>
    /// Shows a draft from the state of another pane, with the caret in the body where it was.
    /// </summary>
    /// <param name="state">The state from <see cref="Export"/>.</param>
    /// <param name="undone">
    /// True when Undo of a send opens the state again: the caret goes to the end of the body, and a draft that was not
    /// saved yet saves soon, without the "Couldn't save the draft." note, as no save failed.
    /// </param>
    internal void Import(ComposeState state, bool undone = false)
    {
        ArgumentNullException.ThrowIfNull(state);

        _version++;
        _kind      = state.Kind;
        _account   = state.Account;
        _sourceId  = state.SourceId;
        _busy         = false;
        _draftId      = state.DraftId;
        _draftAccount = state.DraftAccount;
        _inReplyTo    = state.InReplyTo;
        _references   = state.References;
        _signature    = state.Signature;
        _signatureEdited = state.SignatureEdited;
        _signatureShown  = state.SignatureShown;
        _hiddenBlock     = null;
        SetMinimized(false);
        ShowFrom(state.Kind == "new");
        LoadSignatures();
        ToBox.Text      = state.To;
        CcBox.Text      = state.Cc;
        BccBox.Text     = state.Bcc;
        SubjectBox.Text = state.Subject;
        if (state.Html is { } html)
        {
            // The formatting, the pictures and the signature at the end come back as they were.
            RichBody.SetHtml(BodyBox.Document, html);
            _signatureText   = state.SignatureText;
            _signatureSource = state.SignatureSource;
            _signatureHtml   = state.SignatureHtml;
            _signatureRange = state.SignatureStart >= 0 ? BodyBox.Document.GetRange(state.SignatureStart, state.SignatureEnd) : null;
        }
        else
        {
            SetBody(state.Body);
        }

        _prefill        = state.Prefill;
        _defaults       = state.Defaults;
        ShowCcBcc(state.CcBccShown);
        ShowFiles(state.Attachments);
        SetQuote(state.Quote, state.QuoteShown);
        int caret = undone ? BodyPart().End : state.Caret;
        BodyBox.Document.Selection.SetRange(caret, caret);
        _saved                 = state.Saved ? Snapshot() : null;
        HideError();
        DraftStatus.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Visible;
        ShowHeading();

        // Pop out saves first, so unsaved text here means that save failed. This pane shows the failure and tries
        // again.
        if (!state.Saved && NeedsSave)
        {
            DraftStatus.Visibility = undone ? Visibility.Collapsed : Visibility.Visible;
            ScheduleSave();
        }
    }

    /// <summary>
    /// Puts the focus in the pane again: in To while it is empty, otherwise at the start of the body.
    /// </summary>
    internal void FocusStart()
    {
        if (ToBox.Text.Length == 0)
        {
            _ = ToBox.Focus(FocusState.Programmatic);
            return;
        }

        BodyBox.Document.Selection.SetRange(0, 0);
        _ = BodyBox.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Puts the focus in the body, or in To while it is empty, and keeps the caret where it is.
    /// </summary>
    internal void FocusField() => _ = (ToBox.Text.Length == 0 ? (Control)ToBox : BodyBox).Focus(FocusState.Programmatic);

    /// <summary>
    /// Closes the pane, as Close, Esc and a new compose do. A changed draft is saved first, without a question. When
    /// the save fails, the pane stays open with the text and the error. Nothing happens during a send.
    /// </summary>
    /// <returns>True when the pane is closed. False when the save failed or a send runs.</returns>
    internal async Task<bool> CloseAsync()
    {
        if (_busy)
        {
            SetMinimized(false);
            FocusField();
            return false;
        }

        // Text typed during a save goes in the next save.
        while (NeedsSave)
        {
            if (!await SaveAsync())
            {
                SetMinimized(false);
                FocusField();
                return false;
            }
        }

        // An empty draft is not kept: one that an earlier save put in Gmail goes. A save that runs ends first.
        _ = await _saving;
        string? empty = IsOpen && IsEmpty ? _draftId : null;
        uint account  = _draftAccount;
        if (IsOpen)
        {
            Close();
        }

        if (empty is not null)
        {
            await DeleteDraftAsync(account, empty);
        }

        return true;
    }

    /// <summary>
    /// Drops the draft and deletes it from Gmail, as the trash button does. When the pane has text of the user, a
    /// dialog asks first. During a send the pane stays and gets the focus.
    /// </summary>
    /// <returns>True when the pane is closed. False when the user keeps writing or a send runs.</returns>
    internal async Task<bool> DiscardAsync()
    {
        if (_busy)
        {
            SetMinimized(false);
            FocusField();
            return false;
        }

        if (!IsOpen)
        {
            return true;
        }

        // From the question until Close, no save, send or second Discard starts. Close ends the busy state.
        _busy = true;
        if (Current() != _prefill || _draftId is not null)
        {
            ContentDialog dialog = Dialogs.Confirm(this, "DiscardDialog", "Discard this draft?", "The text you wrote will be lost.", "Discard", "Keep writing");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                _busy = false;
                SetMinimized(false);
                FocusField();
                return false;
            }
        }

        // A save that runs ends first, so its draft goes too.
        _saveTimer.Stop();
        _ = await _saving;
        string? draftId = _draftId;
        uint account    = _draftAccount;
        Close();

        if (draftId is not null)
        {
            await DeleteDraftAsync(account, draftId);
        }

        return true;
    }

    /// <summary>
    /// Checks the addresses and sends the message. The core holds it for the Undo Send Timer and answers at once, so the
    /// pane closes at once and <see cref="Sent"/> asks the owner for the send toast. A failure keeps the draft and shows
    /// the error.
    /// </summary>
    /// <remarks>
    /// A UI entry point is async void, so an error other than a CoreException goes to the UI synchronization context.
    /// </remarks>
    internal async void Send()
    {
        if (_busy || !IsOpen)
        {
            return;
        }

        var bad          = new List<string>();
        List<string> to  = ParseAddresses(ToBox.Text, bad);
        List<string> cc  = ParseAddresses(CcBox.Text, bad);
        List<string> bcc = ParseAddresses(BccBox.Text, bad);
        if (bad.Count > 0)
        {
            ShowError((bad.Count == 1 ? "Check this address: " : "Check these addresses: ") + string.Join(", ", bad));
            return;
        }

        if (to.Count + cc.Count + bcc.Count == 0)
        {
            ShowError("Add at least one recipient.");
            return;
        }

        HideError();
        _busy       = true;
        // The waits on Sending run after this method, so a close that waits sees the pane closed, not the sent text.
        var done    = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sendDone   = done;
        bool from   = FromBox.IsEnabled;
        SetSendControls(false, false);
        int version = _version;

        // A save that runs ends first. The core deletes the draft after SMTP accepted the message. A From change during
        // the signature load starts a new load, so the wait goes on until no load runs.
        _saveTimer.Stop();
        _ = await _saving;
        while (!_signaturesLoading.IsCompleted)
        {
            await _signaturesLoading;
        }

        // A Close during the wait emptied the fields, so nothing is sent. The buttons come back for the next compose,
        // unless that compose sends now.
        if (version != _version)
        {
            SetSendControls(!_busy, from && !_busy);
            done.TrySetResult();
            return;
        }

        // Test runs can make the send slow, to act during it.
        if (TestHooks.ActionDelay > 0)
        {
            await Task.Delay((int)TestHooks.ActionDelay);
        }

        string? draftId   = _draftId;
        uint draftAccount = _draftAccount;
        ComposeState state = Export();
        SendReply? reply;
        TestHooks.Record("send.txt", $"{_kind} signature={SignatureToSend ?? "null"} reply_to_id={(_kind is "reply" or "reply_all" ? _sourceId : null)}", append: true);
        try
        {
            reply = await CoreClient.CallAsync<SendReply>(new SendRequest(
                _account,
                to,
                cc,
                bcc,
                SubjectBox.Text,
                BodyText,
                QuoteToSend,
                false,
                ReplyToId: _kind is "reply" or "reply_all" ? _sourceId : null,
                ForwardId: _kind == "forward" ? _sourceId : null,
                DraftId: draftAccount == _account ? draftId : null,
                InReplyTo: _inReplyTo,
                References: _references,
                Signature: SignatureToSend,
                ForwardAttachments: ForwardFiles,
                Html: BodyHtml));
        }
        catch (CoreException ex)
        {
            bool google = _fromAccounts.Any(a => a.Number == _account && a.IsGoogle);
            ShowError(ex.Kind switch
            {
                "auth" when google => ex.Message,
                "auth"             => "Gmail didn't accept your app password.",
                "network"          => "Can't reach Gmail. Check your connection.",
                _                  => ex.Message,
            }, signInAgain: ex.Kind == "auth");

            // The status names the account the send was for.
            AutomationProperties.SetItemStatus(ErrorBar, $"From {_fromAccounts.FirstOrDefault(a => a.Number == _account)?.Email}");
            return;
        }
        finally
        {
            // A Close or an Open during the send owns the busy state and From now. The buttons come back, unless that
            // compose sends now.
            if (version == _version)
            {
                _busy = false;
                SetSendControls(true, from);
            }
            else
            {
                SetSendControls(!_busy, FromBox.IsEnabled);
            }

            done.TrySetResult();
        }

        // A draft that stayed in another account after a change of From goes too.
        if (draftId is not null && draftAccount != _account)
        {
            _ = DeleteDraftAsync(draftAccount, draftId);
        }

        if (version == _version)
        {
            Close();
        }

        if (reply is not null)
        {
            Sent?.Invoke(state, reply.Undo, reply.HoldMs);
        }
    }

    // Turns the controls that a send must lock on or off: Send, Discard, Pop out, and From when it can change.
    private void SetSendControls(bool on, bool from)
    {
        SendButton.IsEnabled    = on;
        DiscardButton.IsEnabled = on;
        PopOutButton.IsEnabled  = on;
        FromBox.IsEnabled       = from;
    }

    /// <summary>
    /// Closes the pane at once and drops the draft. Sign-out uses it, and Pop out after the new window took the state.
    /// </summary>
    internal void Close()
    {
        _version++;
        _busy      = false;
        _saveTimer.Stop();
        HadFocus   = XamlRoot is not null && FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused && InputMode.IsInside(focused, this);
        HideSuggestions();
        Visibility = Visibility.Collapsed;
        _signatureCall++;
        _signatures              = null;
        SignatureArea.Visibility = Visibility.Collapsed;
        Fill(new Draft([], [], "", ""));
        HideError();
        DraftStatus.Visibility = Visibility.Collapsed;
        SetMinimized(false);
        Closed?.Invoke();
    }

    /// <summary>
    /// Splits a list of addresses on commas and semicolons, and checks each one.
    /// </summary>
    /// <param name="text">The text of an address box.</param>
    /// <param name="bad">Gets each entry that is not a valid address.</param>
    /// <returns>The valid entries, trimmed. An entry keeps its name, as in <c>Ann Lee &lt;ann@example.com&gt;</c>.</returns>
    /// <remarks>
    /// An entry is an address, or a name followed by the address in angle brackets. The address is valid when it has
    /// exactly one <c>@</c>, text on both sides of it, a dot in the domain and no whitespace. The core checks each
    /// address again.
    /// </remarks>
    private static List<string> ParseAddresses(string text, List<string> bad)
    {
        // ponytail: a quoted name with a comma ("Lee, Ann" <ann@example.com>) splits in two. Parse quotes if users type such names.
        var good = new List<string>();
        foreach (string entry in text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int open       = entry.LastIndexOf('<');
            string address = open >= 0 && entry.EndsWith('>') ? entry[(open + 1)..^1].Trim() : entry;
            (IsAddress(address) ? good : bad).Add(entry);
        }

        return good;
    }

    private static bool IsAddress(string address)
    {
        int at = address.IndexOf('@', StringComparison.Ordinal);
        return at > 0
            && at == address.LastIndexOf('@')
            && address[(at + 1)..].Contains('.', StringComparison.Ordinal)
            && !address.Any(c => char.IsWhiteSpace(c) || c is '<' or '>');
    }

    // Writes a draft into the boxes and keeps it, so Discard can tell whether the user changed it. Cc and Bcc show
    // when they have text, and stay shown until the pane closes. The quote starts rolled up.
    private void Fill(Draft draft)
    {
        ToBox.Text      = string.Join(", ", draft.To);
        CcBox.Text      = string.Join(", ", draft.Cc);
        BccBox.Text     = "";
        SubjectBox.Text = draft.Subject;
        SetBody(draft.Body);
        SetQuote(draft.Quote, shown: false);
        _prefill        = Current();
        ShowCcBcc(draft.Cc.Count > 0);
        ShowFiles(draft.Attachments);
        _defaults       = (ToBox.Text, CcBox.Text, BccBox.Text, SubjectBox.Text, QuoteBox.Text, FilesKey);
    }

    // The quote box text that a send and a save give: none when it has only white space.
    private string QuoteToSend => string.IsNullOrWhiteSpace(QuoteBox.Text) ? "" : QuoteBox.Text;

    private void SetQuote(string quote, bool shown)
    {
        QuoteBox.Text = quote;
        ShowQuote(shown);
    }

    // The quote box shows under the "…" button, at the height of its text, in the body scroller. The button stays
    // while the quote shows or has text, and its name says what a press does.
    private void ShowQuote(bool shown)
    {
        QuoteBox.Visibility    = shown ? Visibility.Visible : Visibility.Collapsed;
        QuoteToggle.Visibility = shown || !string.IsNullOrWhiteSpace(QuoteBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        string name            = shown ? "Hide quoted text" : "Show quoted text";
        AutomationProperties.SetName(QuoteToggle, name);
        ToolTipService.SetToolTip(QuoteToggle, name);
    }

    // The "…" button shows or hides the quote box. The text stays as the user left it. When the button goes with an
    // empty quote, the focus goes to the body.
    private void OnQuoteToggleClick(object sender, RoutedEventArgs e)
    {
        ShowQuote(QuoteBox.Visibility != Visibility.Visible);
        if (QuoteToggle.Visibility != Visibility.Visible)
        {
            _ = InputMode.Focus(BodyBox);
        }
    }

    // The strip keeps only the header: the heading, Restore, Pop out and Close.
    private void SetMinimized(bool minimized)
    {
        if (minimized == IsMinimized)
        {
            return;
        }

        bool hadFocus = minimized && XamlRoot is not null && FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused && InputMode.IsInside(focused, this);
        IsMinimized   = minimized;
        Visibility rest = minimized ? Visibility.Collapsed : Visibility.Visible;
        foreach (UIElement part in (UIElement[])[ErrorBar, Fields, BodyScroll, Footer])
        {
            part.Visibility = rest;
        }

        MinimizeButton.Visibility = rest;
        RestoreButton.Visibility  = minimized ? Visibility.Visible : Visibility.Collapsed;
        HideSuggestions();
        ShowHeading();
        if (hadFocus)
        {
            _ = InputMode.Focus(RestoreButton);
        }

        MinimizedChanged?.Invoke();
    }

    // The header shows the kind, or in the strip the subject once typed.
    private void ShowHeading()
    {
        TitleText.Text = IsMinimized ? Heading : Title;
        HeadingChanged?.Invoke();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        SetMinimized(true);
        _ = SaveAsync();
    }

    /// <summary>
    /// Shows the whole pane again after Minimize, and puts the focus in it.
    /// </summary>
    internal void Restore()
    {
        SetMinimized(false);
        FocusField();
    }

    private void OnRestoreClick(object sender, RoutedEventArgs e) => Restore();

    private void OnTitleTapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsMinimized)
        {
            OnRestoreClick(sender, e);
        }
    }

    private void OnPopOutClick(object sender, RoutedEventArgs e)
    {
        if (!_busy)
        {
            PopOutRequested?.Invoke();
        }
    }

    private async void OnCloseClick(object sender, RoutedEventArgs e) => _ = await CloseAsync();

    // Lists the accounts by address, as Gmail does, and selects the account of the draft. An answer must go out from
    // the account of its source message, so only a new message can change it.
    private void ShowFrom(bool canChange)
    {
        FromBox.Items.Clear();
        _fromAccounts = AccountColors.Accounts.ToList();
        foreach (Account account in _fromAccounts)
        {
            var item = new ComboBoxItem { Content = account.Email };
            AutomationProperties.SetName(item, account.Email);
            FromBox.Items.Add(item);
        }

        _fillingFrom          = true;
        FromBox.SelectedIndex = _fromAccounts.FindIndex(a => a.Number == _account);
        _fillingFrom          = false;
        FromBox.IsEnabled     = canChange && FromBox.Items.Count > 1;
    }

    private void OnFromChanged(object sender, SelectionChangedEventArgs e)
    {
        // The index into the list that fills the box. A boxed Tag can fail to unbox in the AOT build.
        if (FromBox.SelectedIndex >= 0 && FromBox.SelectedIndex < _fromAccounts.Count)
        {
            _account = _fromAccounts[FromBox.SelectedIndex].Number;
            ScheduleSave();

            // A new From takes the default signature of its account.
            if (!_fillingFrom)
            {
                _signature = null;
                LoadSignatures();
            }
        }
    }

    // =========================================================================
    // SIGNATURE
    // =========================================================================

    // The signature that a save and a send name, or null for none.
    private string? ChosenSignature => string.IsNullOrEmpty(_signature) ? null : _signature;

    // Fills the picker with the signatures of the From account and "No signature". A choice that the account does
    // not have, or no choice yet, takes the default. Save and send wait for the load.
    private void LoadSignatures() => _signaturesLoading = LoadSignaturesAsync();

    private async Task LoadSignaturesAsync()
    {
        int call     = ++_signatureCall;
        uint account = _account;
        SignaturesReply? reply;
        try
        {
            reply = await CoreClient.CallAsync<SignaturesReply>(new SignaturesRequest(account));
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
            reply = null;
        }

        if (call != _signatureCall)
        {
            return;
        }

        _signatures = reply;
        IReadOnlyList<SignatureItem> items = reply?.Items ?? [];
        if (_signature is null || (_signature.Length > 0 && !items.Any(item => item.SendAs == _signature)))
        {
            _signature = items.FirstOrDefault(item => item.Default)?.SendAs ?? "";
        }

        string email   = _fromAccounts.FirstOrDefault(a => a.Number == account)?.Email ?? "";
        _fillingPicker = true;
        SignaturePicker.Items.Clear();
        foreach (SignatureItem item in items)
        {
            string name = item.SendAs == "local" ? email : item.Name.Length > 0 ? $"{item.Name} <{item.SendAs}>" : item.SendAs;
            var choice  = new ComboBoxItem { Content = name };
            AutomationProperties.SetName(choice, name);
            SignaturePicker.Items.Add(choice);
        }

        var none = new ComboBoxItem { Content = "No signature" };
        AutomationProperties.SetName(none, "No signature");
        SignaturePicker.Items.Add(none);
        int index                     = items.ToList().FindIndex(item => item.SendAs == _signature);
        SignaturePicker.SelectedIndex = index >= 0 ? index : items.Count;
        _fillingPicker                = false;
        SignatureArea.Visibility      = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowSignature();
        _ = LoadSignatureImagesAsync(items);
    }

    // The index into the list that fills the picker; the last item is "No signature".
    private void OnSignaturePicked(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingPicker || _signatures is not { } signatures || SignaturePicker.SelectedIndex < 0)
        {
            return;
        }

        int index  = SignaturePicker.SelectedIndex;
        _signature = index < signatures.Items.Count ? signatures.Items[index].SendAs : "";
        ShowSignature();
        ScheduleSave();
    }

    // Shows the chosen signature. Until Edit, it shows below the body as the mail shows it (see ShowSignatureCard), and
    // the body has none. A change that only the pane made to the body, such as the signature that Edit put there, is no
    // change of the user: the prefilled fields take it in, so a late reply prefill still fills the pane.
    private void ShowSignature(bool again = false)
    {
        if (!_signatureEdited)
        {
            ShowSignatureCard();
            return;
        }

        bool untouched = Current() == _prefill;
        if (!again)
        {
            ShowEditedSignature();
        }
        else if (_hiddenBlock is not null)
        {
            return;
        }

        PlaceSignature(again);
        if (untouched)
        {
            _prefill = Current();
        }
    }

    // Shows the chosen signature below the body: the Gmail HTML on the canvas of the reader, with its pictures and its
    // layout, or the plain text. The "…" button hides and shows it; a hidden signature still goes out. Edit moves it
    // into the body. A canvas that fails shows the plain text.
    private void ShowSignatureCard()
    {
        SignatureItem? chosen = _signatures?.Items.FirstOrDefault(i => i.SendAs == _signature);
        SignatureItem? item   = _signatureEdited ? null : chosen;
        SignatureToggle.Visibility     = chosen is null ? Visibility.Collapsed : Visibility.Visible;
        SignatureEditButton.Visibility = item is null ? Visibility.Collapsed : Visibility.Visible;
        SignatureBox.Visibility        = item is not null && _signatureShown ? Visibility.Visible : Visibility.Collapsed;
        if (item is null)
        {
            SignaturePaper.Child = null;
            _signatureCard       = null;
            return;
        }

        bool rich                 = item.Html is { Length: > 0 };
        SignaturePaper.Visibility = rich ? Visibility.Visible : Visibility.Collapsed;
        SignatureText.Visibility  = rich ? Visibility.Collapsed : Visibility.Visible;
        SignatureText.Text        = rich ? "" : item.Text;
        string key                = $"{_account}/{item.SendAs}/{item.Html}";
        if (!rich || key == _signatureCard)
        {
            SignaturePaper.Child = rich ? SignaturePaper.Child : null;
            _signatureCard       = rich ? key : null;
            return;
        }

        _signatureCard        = key;
        var canvas            = new MailCanvas(_account, item.SendAs, showImages: true);
        canvas.ColorsChanged += () => SignaturePaper.Background = new SolidColorBrush(canvas.Paper);
        canvas.Failed        += _ =>
        {
            SignaturePaper.Child      = null;
            SignaturePaper.Visibility = Visibility.Collapsed;
            SignatureText.Text        = item.Text;
            SignatureText.Visibility  = Visibility.Visible;
            _signatureCard            = null;
        };
        SignaturePaper.Child = canvas;
    }

    // The "…" button hides or shows the signature, below the body or, after Edit, in it. A hidden signature still goes
    // out.
    private void OnSignatureToggleClick(object sender, RoutedEventArgs e)
    {
        if (_signatureEdited)
        {
            if (_hiddenBlock is null)
            {
                HideEditedSignature();
            }
            else
            {
                ShowEditedSignature();
            }

            ShowSignatureCard();
            return;
        }

        _signatureShown = !_signatureShown;
        ShowSignatureCard();
    }

    // Hides the signature block of the editor: it goes out of the editor with the lines after it, and waits as HTML for
    // the editor, and as text and HTML for the send. The empty lines above it go too. Hidden text of the editor is no
    // choice: the HTML of the body leaves hidden text out, as it must for the address part of a link.
    private void HideEditedSignature()
    {
        ITextDocument document = BodyBox.Document;
        document.GetText(TextGetOptions.None, out string raw);
        string text = raw.TrimEnd('\r');
        if (SignatureBlock(text) is not (int start, _))
        {
            return;
        }

        int from = start;
        while (from > 0 && start - from < 2 && text[from - 1] == '\r')
        {
            from--;
        }

        _hiddenKept  = BodyPart().Kept;
        _hiddenLines = start - from;
        _hiddenText  = new string('\r', _hiddenLines) + RichBody.Text(document, text.Length, start);
        _hiddenBlock = RichBody.ToHtml(document, text.Length, start);
        _hiddenHtml  = string.Concat(Enumerable.Repeat("<div><br></div>", Math.Max(0, _hiddenLines - 1))) + _hiddenBlock;
        _signatureRange = null;
        document.GetRange(from, text.Length).Text = "";
        _signatureShown = false;
    }

    // Puts a hidden signature block back at the end of the editor, below its empty lines, as it was.
    private void ShowEditedSignature()
    {
        if (_hiddenBlock is not { } block)
        {
            return;
        }

        _signatureShown        = true;
        _hiddenBlock           = null;
        ITextDocument document = BodyBox.Document;
        document.GetText(TextGetOptions.None, out string raw);
        int at = raw.TrimEnd('\r').Length;
        document.GetRange(at, at).SetText(TextSetOptions.None, new string('\r', _hiddenLines));
        int start = at + _hiddenLines;
        RichBody.InsertHtml(document, start, block);
        _signatureRange = document.GetRange(start, start);
    }

    // Edit moves the signature into the body as text that the user can change, and puts the caret at its start. A
    // hidden signature shows first.
    private void OnSignatureEditClick(object sender, RoutedEventArgs e)
    {
        _signatureEdited = true;
        _signatureShown  = true;
        ShowSignatureCard();
        PlaceSignature();
        int at = _signatureRange?.StartPosition ?? BodyPart().End;
        BodyBox.Document.Selection.SetRange(at, at);
        _ = BodyBox.Focus(FocusState.Programmatic);
        ScheduleSave();
    }

    // After Edit: puts the chosen signature at the end of the body as text that the user can edit, as in Spark.
    //
    // Only the start of the block is a live range of the document (_signatureRange): it moves with edits above it. Its
    // end is never taken from the range, which can grow over text typed after it: the block is the lines that the
    // signature had, counted from the start (see SignatureBlock). So text after the block is always body.
    //
    // A new choice (From, the picker) takes the place of the old block in place, also after the user changed its
    // lines, and never adds a second one. Text after the block stays where it is. A block that no longer starts with
    // the first line of the signature (deleted or rewritten) is left as body, and the new signature goes at the end.
    // A reload of the same choice (pop out, Undo of a send, a late load of the signatures) leaves the block as it is.
    //
    // A Gmail signature shows from its sanitized HTML, with its links and pictures. The pictures
    // load after it; then an unchanged block shows again with them. A changed block goes out as body HTML, with the
    // pictures at their original sources.
    //
    // The send names the signature only while the block has its text unchanged and nothing follows it; then the core
    // adds the stored Gmail HTML once, with its images. Else the editor goes out whole as the body and the send names
    // no signature.
    private void PlaceSignature(bool again = false)
    {
        SignatureItem? item = _signatures?.Items.FirstOrDefault(i => i.SendAs == _signature);
        bool rich           = item?.Html is { Length: > 0 };
        string source       = item is null ? "" : rich ? item.Html! : Lines(item.Text).Trim('\r');
        if (!again && _signatureRange is not null && source == _signatureSource)
        {
            return;
        }

        ITextDocument document = BodyBox.Document;
        document.GetText(TextGetOptions.None, out string text);
        string head = _signatureText.Split('\r')[0];
        if (SignatureBlock(text) is (int start, int end) && text.AsSpan(start).StartsWith(head, StringComparison.Ordinal))
        {
            // Pictures that came in show only in a block that the user did not change.
            if (again && !BlockUnchanged(text, start, end))
            {
                return;
            }

            // The new signature takes the place of the old lines.
            if (source.Length > 0)
            {
                document.GetRange(start, end).SetText(TextSetOptions.None, "");
                PutSignature(document, start, source, rich);
                return;
            }

            // No signature: the block goes with the empty line that the pane put above it, not with lines the user
            // typed. The last paragraph of the body keeps its format.
            int from = start;
            for (int i = 0; i < 2 && from > 0 && text[from - 1] == '\r'; i++)
            {
                from--;
            }

            ITextParagraphFormat keep = document.GetRange(from, from).ParagraphFormat.GetClone();
            document.GetRange(from, end).Text = "";
            document.GetRange(from, from).ParagraphFormat = keep;
        }
        else if (again)
        {
            return;
        }

        _signatureRange  = null;
        _signatureText   = "";
        _signatureHtml   = "";
        _signatureSource = source;
        if (source.Length == 0)
        {
            return;
        }

        // The block goes after the last text, below an empty line. The first new paragraph mark ends the last paragraph
        // of the body and takes its format, so only the empty line and the signature get the plain format.
        document.GetText(TextGetOptions.None, out string raw);
        int tail              = raw.TrimEnd('\r').Length;
        ITextRange part       = document.GetRange(tail, tail);
        part.SetText(TextSetOptions.None, "\r\r");
        part.CharacterFormat  = document.GetDefaultCharacterFormat();
        ITextRange lines      = document.GetRange(tail + 1, int.MaxValue);
        lines.ParagraphFormat = document.GetDefaultParagraphFormat();
        PutSignature(document, tail + 2, source, rich);
    }

    // Puts a signature at `at`: its HTML with links and pictures, or its plain text. Then notes the block as the
    // editor has it.
    private void PutSignature(ITextDocument document, int at, string source, bool rich)
    {
        string shown;
        if (rich)
        {
            RichBody.InsertHtml(document, at, source);
            shown = RichBody.ParseHtml(source).Text;
        }
        else
        {
            ITextRange part      = document.GetRange(at, at);
            part.SetText(TextSetOptions.None, source);
            part.CharacterFormat = document.GetDefaultCharacterFormat();
            part.ParagraphFormat = document.GetDefaultParagraphFormat();
            shown                = source;
        }

        document.GetText(TextGetOptions.None, out string text);
        int end          = LineEnd(text, at, shown.Count(c => c == '\r') + 1);
        _signatureText   = text[Math.Min(at, end)..end];
        _signatureSource = source;
        _signatureRange  = document.GetRange(at, end);
        _signatureHtml   = RichBody.ToHtml(document, end, at);
    }

    // True while the block has the text and the formats that the pane put there.
    private bool BlockUnchanged(string text, int start, int end) =>
        text[start..end] == _signatureText && RichBody.ToHtml(BodyBox.Document, end, start) == _signatureHtml;

    // Shows the pictures of the signatures once they load. Only a block that the user did not change gets them.
    private async Task LoadSignatureImagesAsync(IEnumerable<SignatureItem> items)
    {
        int call = _signatureCall;
        if (await BodyImages.LoadAsync(items.Select(item => item.Html ?? "")) && call == _signatureCall)
        {
            ShowSignature(again: true);
        }
    }

    // Where the signature block is in the editor text: from the start of the live range to the end of the line where
    // the last line of the signature is, as many lines down as the signature has. Null when there is no block.
    private (int Start, int End)? SignatureBlock(string text)
    {
        if (_signatureRange is null || _signatureText.Length == 0)
        {
            return null;
        }

        int start = Math.Min(_signatureRange.StartPosition, text.Length);
        return (start, LineEnd(text, start, _signatureText.Count(c => c == '\r') + 1));
    }

    // The end of the line that is `lines` lines down from `start`, counting the line of `start`.
    private static int LineEnd(string text, int start, int lines)
    {
        int end = Math.Min(start, text.Length);
        for (int i = 0; i < lines && end < text.Length; i++)
        {
            int from  = i == 0 ? end : end + 1;
            int found = from < text.Length ? text.IndexOf('\r', from) : -1;
            end       = found < 0 ? text.Length : found;
        }

        return end;
    }

    // =========================================================================
    // RICH BODY
    // =========================================================================

    // Paragraph ends of the editor are CR alone.
    private static string Lines(string text) => text.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r');

    // The body without the signature block: End is where it ends in the document. Kept is true while the block has
    // the text that the pane put there and only empty lines follow it. Once the user changed it or typed after it,
    // all is body.
    private (int End, bool Kept) BodyPart()
    {
        BodyBox.Document.GetText(TextGetOptions.None, out string raw);
        string text = raw.TrimEnd('\r');
        if (SignatureBlock(text) is not (int start, int last) || last < text.Length || !BlockUnchanged(text, start, last))
        {
            return (text.Length, false);
        }

        int end = start;
        while (end > 0 && text[end - 1] == '\r')
        {
            end--;
        }

        return (end, true);
    }

    // The plain text of the body, for the text part and the draft. See RichBody.Text.
    private string BodyText => RichBody.Text(BodyBox.Document, BodyPart().End) + (_hiddenBlock is null || _hiddenKept ? "" : _hiddenText);

    // The HTML of the body, for the HTML part. See RichBody.ToHtml.
    private string BodyHtml => RichBody.ToHtml(BodyBox.Document, BodyPart().End) + (_hiddenBlock is null || _hiddenKept ? "" : _hiddenHtml);

    // The whole editor with its formatting, its pictures and the signature, for a pop out and an undone send. HTML, not
    // RTF: the RTF of the editor leaves out the pictures of a signature, and the text after one on its line.
    private string BodyMarkup
    {
        get
        {
            BodyBox.Document.GetText(TextGetOptions.None, out string raw);
            return RichBody.ToHtml(BodyBox.Document, raw.TrimEnd('\r').Length);
        }
    }

    // The signature that a save and a send name: the chosen one while it shows below the body, also while it is hidden,
    // and none once the user changed it in the body after Edit.
    private string? SignatureToSend => !_signatureEdited || (_hiddenBlock is null ? BodyPart().Kept : _hiddenKept) ? ChosenSignature : null;

    // Puts a body in the editor, then the chosen signature after it: the HTML of a reopened draft with its formats
    // when it has one, else the plain text.
    private void SetBody(string text, string? html = null)
    {
        ITextDocument document = BodyBox.Document;
        if (html is { Length: > 0 })
        {
            RichBody.SetHtml(document, html);
        }
        else
        {
            document.SetText(TextSetOptions.None, Lines(text));
            ITextRange all      = document.GetRange(0, int.MaxValue);
            all.CharacterFormat = document.GetDefaultCharacterFormat();
            all.ParagraphFormat = document.GetDefaultParagraphFormat();
        }

        _signatureRange  = null;
        _signatureText   = "";
        _signatureSource = "";
        _signatureHtml   = "";
        _hiddenBlock     = null;
        ShowSignature();
    }

    // =========================================================================
    // FORMAT BAR
    // =========================================================================

    // Tab and Shift+Tab move the focus out of the body, as they did from the text box, so the keyboard reaches the format
    // bar, Discard and Send. The rich editor would type a tab. Ctrl+Tab stays with the editor.
    //
    // In a list item, Tab and Shift+Tab move the item one level in and out instead, and Enter in an empty item ends the
    // list there, as in Gmail.
    private void OnBodyPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool shift = NativeMethods.GetKeyState(0x10) < 0;
        bool ctrl  = NativeMethods.GetKeyState(0x11) < 0;
        if (e.Key == VirtualKey.Enter && !shift && !ctrl && RichBody.EndList(BodyBox.Document))
        {
            e.Handled = true;
            ScheduleSave();
            return;
        }

        if (e.Key != VirtualKey.Tab || ctrl || XamlRoot?.Content is not UIElement root)
        {
            return;
        }

        if (RichBody.Indent(BodyBox.Document, outdent: shift))
        {
            e.Handled = true;
            ScheduleSave();
            return;
        }

        FocusNavigationDirection direction = shift ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next;
        e.Handled = FocusManager.TryMoveFocus(direction, new FindNextElementOptions { SearchRoot = root });
    }

    // The editor never scrolls by itself: it is as high as its text, in the body scroller (compose feedback). So when the
    // caret goes under or over the part that shows, as Enter at the bottom, a long line or the arrow keys do, the body
    // scroller brings the caret line into view, with a little room under it.
    private void KeepCaretInView()
    {
        if (BodyBox.FocusState == FocusState.Unfocused)
        {
            return;
        }

        // The rect is in the client coordinates of the editor, inside its padding.
        BodyBox.Document.Selection.GetRect(PointOptions.ClientCoordinates, out Rect caret, out _);
        if (caret.Height <= 0)
        {
            return;
        }

        var line = new Rect(0, Math.Max(0, caret.Y + BodyBox.Padding.Top), 1, caret.Height + BodyBox.Padding.Bottom);
        BodyBox.StartBringIntoView(new BringIntoViewOptions { TargetRect = line, AnimationDesired = false });
    }

    // Takes the format toggles out of the menu of the body. See the constructor.
    private void OnBodyMenuOpening(object? sender, object e)
    {
        if (sender is not TextCommandBarFlyout menu)
        {
            return;
        }

        foreach (ICommandBarElement toggle in menu.PrimaryCommands.OfType<AppBarToggleButton>().ToArray())
        {
            _ = menu.PrimaryCommands.Remove(toggle);
        }
    }

    // Bold, Italic, Underline, Strikethrough, the lists, Quote and Clear formatting act on the selection of the body,
    // and the focus goes back to it.
    private void OnFormatClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string command })
        {
            return;
        }

        RichBody.Run(BodyBox.Document, command);
        _ = BodyBox.Focus(FocusState.Programmatic);
        ScheduleSave();
    }

    private void OnLinkFlyoutOpened(object sender, object e)
    {
        LinkBox.Text = "";
        _ = LinkBox.Focus(FocusState.Programmatic);
    }

    // Enter in the link box makes the selection a link to the typed address. An address that is not a web or mail
    // link keeps the box open.
    private void OnLinkBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        e.Handled = true;
        if (!RichBody.Link(BodyBox.Document, LinkBox.Text))
        {
            return;
        }

        LinkFlyout.Hide();
        _ = BodyBox.Focus(FocusState.Programmatic);
        ScheduleSave();
    }

    // Text color: the colors of the account palette, by their names. Clear formatting takes a color off.
    private void OnColorClick(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        for (uint i = 0; i < SummaryItem.ColorNames.Length; i++)
        {
            string name = SummaryItem.ColorNames[i];
            Color color = SummaryItem.PaletteBrush(i).Color;
            var item    = new MenuFlyoutItem { Text = name, Icon = new FontIcon { Glyph = "\uEA3B", Foreground = new SolidColorBrush(color) } };
            AutomationProperties.SetAutomationId(item, "FormatColor_" + name);
            item.Click += (_, _) =>
            {
                RichBody.SetColor(BodyBox.Document, color);
                _ = BodyBox.Focus(FocusState.Programmatic);
                ScheduleSave();
            };
            menu.Items.Add(item);
        }

        menu.ShowAt(FormatColorButton);
    }

    // =========================================================================
    // ADDRESS SUGGESTIONS
    // =========================================================================

    // The text after the last comma or semicolon: the address that the user types now.
    private static string Typed(string text) => text[(text.LastIndexOfAny([',', ';']) + 1)..].TrimStart();

    // A name with a comma or a semicolon would split the list, so such a match gives the address only.
    private static string Entry(ContactMatch match) =>
        match.Name.Length > 0 && match.Name.IndexOfAny([',', ';', '<', '>', '"']) < 0 ? $"{match.Name} <{match.Email}>" : match.Email;

    // True while Ctrl, Shift or Alt is down.
    private static bool AnyModifierDown() =>
        NativeMethods.GetKeyState(0x11) < 0 || NativeMethods.GetKeyState(0x10) < 0 || NativeMethods.GetKeyState(0x12) < 0;

    // Each typed change of the address waits 150 ms for the next key, then asks the core. Only a key of the user
    // starts a search: a text that the pane sets does not open the list. A comma or a semicolon takes what was
    // typed and closes the list.
    private void OnAddressTextChanged(object sender, TextChangedEventArgs e)
    {
        var box = (TextBox)sender;
        _suggestCall++;
        if (_keyBox != box || _composing)
        {
            return;
        }

        _keyBox = null;
        ScheduleSuggest(box);
    }

    private void ScheduleSuggest(TextBox box)
    {
        _suggestTimer.Stop();
        if (Typed(box.Text).Length == 0)
        {
            HideSuggestions();
            return;
        }

        _suggestBox = box;
        _suggestTimer.Start();
    }

    // An IME shows its own candidates. The search waits for the end of the composition.
    private void OnAddressCompositionStarted(TextBox sender, TextCompositionStartedEventArgs args)
    {
        _composing = true;
        HideSuggestions();
    }

    private void OnAddressCompositionEnded(TextBox sender, TextCompositionEndedEventArgs args)
    {
        _composing = false;
        ScheduleSuggest(sender);
    }

    // A UI entry point is async void. A failed search shows no list.
    private async void Suggest()
    {
        if (_suggestBox is not { } box)
        {
            return;
        }

        int call = ++_suggestCall;
        List<ContactMatch>? matches;
        try
        {
            matches = await CoreClient.CallAsync<List<ContactMatch>>(new ContactsSearchRequest(_account, Typed(box.Text)));
        }
        catch (CoreException ex)
        {
            AppLog.Error(ex, handled: true);
            return;
        }

        // The user typed on, left the field, or closed the list during the call.
        if (call != _suggestCall || box.FocusState == FocusState.Unfocused || !IsOpen || XamlRoot?.Content is not UIElement root)
        {
            return;
        }

        if (matches is not { Count: > 0 })
        {
            HideSuggestions();
            return;
        }

        Point under                       = box.TransformToVisual(SuggestionsPopup).TransformPoint(new Point(0, box.ActualHeight));
        SuggestionsPopup.HorizontalOffset = under.X;
        SuggestionsPopup.VerticalOffset   = under.Y;
        SuggestionsList.Width             = box.ActualWidth;
        SuggestionsList.ItemsSource       = matches.Take(10).Select(Entry).ToList();
        SuggestionsList.SelectedIndex     = 0;

        // A popup does not take the theme of the page that holds it.
        SuggestionsBorder.RequestedTheme = ActualTheme;
        if (!SuggestionsPopup.IsOpen)
        {
            _suggestRoot  = root;
            _suggestPlace = Place(box, root);
            root.AddHandler(PointerPressedEvent, _outsidePress, handledEventsToo: true);
            LayoutUpdated += OnSuggestLayoutUpdated;
        }

        SuggestionsPopup.IsOpen = true;
    }

    // The place and width of the field in the window. A change means that the field scrolled or the window resized.
    private static Rect Place(TextBox box, UIElement root) =>
        new(box.TransformToVisual(root).TransformPoint(default), new Size(box.ActualWidth, box.ActualHeight));

    // The list sits under the field. When the field moves, the list closes, as a flyout does.
    private void OnSuggestLayoutUpdated(object? sender, object e)
    {
        if (_suggestBox is not { } box || _suggestRoot is not { } root || Place(box, root) != _suggestPlace)
        {
            HideSuggestions();
        }
    }

    // A press outside the field and the list closes the list. The list is in a popup, so its presses do not come here.
    private void OnOutsidePress(object sender, PointerRoutedEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source || !InputMode.IsInside(source, _suggestBox))
        {
            HideSuggestions();
        }
    }

    // While the list shows, the field keeps the focus and the list takes these keys. The window does not route keys
    // while a popup is open, so the field also sends on Ctrl+Enter.
    private void OnAddressKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!SuggestionsPopup.IsOpen)
        {
            _keyBox = (TextBox)sender;
            return;
        }

        int count = SuggestionsList.Items.Count;
        switch (e.Key)
        {
            case VirtualKey.Enter when NativeMethods.GetKeyState(0x11) < 0:
                HideSuggestions();
                Send();
                break;
            case VirtualKey.Down:
                SuggestionsList.SelectedIndex = Math.Min(SuggestionsList.SelectedIndex + 1, count - 1);
                SuggestionsList.ScrollIntoView(SuggestionsList.SelectedItem);
                break;
            case VirtualKey.Up:
                SuggestionsList.SelectedIndex = Math.Max(SuggestionsList.SelectedIndex - 1, 0);
                SuggestionsList.ScrollIntoView(SuggestionsList.SelectedItem);
                break;
            case VirtualKey.Enter or VirtualKey.Tab when !AnyModifierDown():
                PickSuggestion(SuggestionsList.SelectedItem as string);
                break;
            case VirtualKey.Escape:
                HideSuggestions();
                break;
            default:
                _keyBox = (TextBox)sender;
                return;
        }

        e.Handled = true;
    }

    private void OnSuggestionClick(object sender, ItemClickEventArgs e)
    {
        PickSuggestion(e.ClickedItem as string);
        _ = _suggestBox?.Focus(FocusState.Programmatic);
    }

    // When the focus leaves the field or the list for another place, the list closes.
    private void OnSuggestLostFocus(object sender, RoutedEventArgs e) => _ = XamlHost.Dispatcher.TryEnqueue(() =>
    {
        if (XamlRoot is null || FocusManager.GetFocusedElement(XamlRoot) is not DependencyObject focused
            || !(InputMode.IsInside(focused, SuggestionsList) || InputMode.IsInside(focused, _suggestBox)))
        {
            HideSuggestions();
        }
    });

    // Puts the pick in place of the typed address, then a comma for the next one.
    private void PickSuggestion(string? entry)
    {
        if (_suggestBox is not { } box || entry is null)
        {
            HideSuggestions();
            return;
        }

        string text   = box.Text;
        int start     = text.LastIndexOfAny([',', ';']) + 1;
        string before = start == 0 ? "" : text[..start] + " ";
        HideSuggestions();
        box.Text           = before.TrimStart() + entry + ", ";
        box.SelectionStart = box.Text.Length;
    }

    private void HideSuggestions()
    {
        _suggestCall++;
        _suggestTimer.Stop();
        _keyBox = null;
        if (_suggestRoot is { } root)
        {
            root.RemoveHandler(PointerPressedEvent, _outsidePress);
            LayoutUpdated -= OnSuggestLayoutUpdated;
            _suggestRoot = null;
        }

        SuggestionsPopup.IsOpen = false;
    }

    private (string To, string Cc, string Bcc, string Subject, string Body, string Quote) Current() =>
        (ToBox.Text, CcBox.Text, BccBox.Text, SubjectBox.Text, BodyText, QuoteBox.Text);

    private void ShowCcBcc(bool show)
    {
        CcRow.Visibility     = show ? Visibility.Visible : Visibility.Collapsed;
        BccRow.Visibility    = show ? Visibility.Visible : Visibility.Collapsed;
        CcBccLink.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowError(string message, bool signInAgain = false)
    {
        ErrorBar.Message             = message;
        ErrorBar.IsOpen              = true;
        SignInAgainButton.Visibility = signInAgain ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(ErrorBar, message);
    }

    private void HideError()
    {
        ErrorBar.IsOpen = false;
        AutomationProperties.SetName(ErrorBar, "");
        AutomationProperties.SetItemStatus(ErrorBar, "");
    }

    private void OnErrorClosed(Muxc.InfoBar sender, Muxc.InfoBarClosedEventArgs args) => AutomationProperties.SetName(ErrorBar, "");

    private void OnCcBccClick(object sender, RoutedEventArgs e)
    {
        ShowCcBcc(true);
        _ = CcBox.Focus(FocusState.Programmatic);
    }

    private async void OnDiscardClick(object sender, RoutedEventArgs e) => _ = await DiscardAsync();

    private void OnSignInAgainClick(object sender, RoutedEventArgs e) => SignInAgainRequested?.Invoke(_account);

    private void OnSendClick(object sender, RoutedEventArgs e) => Send();

}

/// <summary>
/// The whole state of a draft in a <see cref="ComposePane"/>, so that a new pane in another window takes it over.
/// </summary>
/// <param name="Kind"><c>new</c>, <c>reply</c>, <c>reply_all</c> or <c>forward</c>.</param>
/// <param name="Account">The account that sends.</param>
/// <param name="SourceId">The message to answer or forward, or null.</param>
/// <param name="To">The text of To.</param>
/// <param name="Cc">The text of Cc.</param>
/// <param name="Bcc">The text of Bcc.</param>
/// <param name="CcBccShown">True while the Cc and Bcc rows show.</param>
/// <param name="Subject">The subject.</param>
/// <param name="Body">The body.</param>
/// <param name="Quote">The text of the quote box, with the changes of the user.</param>
/// <param name="QuoteShown">True while the quote box shows.</param>
/// <param name="Attachments">The kept files of the forwarded message.</param>
/// <param name="Prefill">The fields as the core prefilled them, so Close can tell whether the user changed them.</param>
/// <param name="Signature">The chosen signature: a sendAs address or <c>local</c>, an empty string for none, or null for the default.</param>
/// <param name="DraftId">The Gmail draft of this compose, or null.</param>
/// <param name="Caret">The caret position in the body.</param>
/// <param name="Saved">True when the draft in Gmail has the text of the fields, so the new pane need not save it.</param>
/// <param name="DraftAccount">The account of the Gmail draft. It differs from Account after a change of From until the next save.</param>
/// <param name="InReplyTo">The In-Reply-To id of an opened draft, or null.</param>
/// <param name="References">The References ids of an opened draft, or null.</param>
/// <param name="Html">The whole rich body as HTML, with its formatting, pictures and the signature at its end, or null for the plain <paramref name="Body"/>.</param>
/// <param name="SignatureText">The signature text that the pane put at the end of the body, or an empty string for none.</param>
/// <param name="SignatureStart">The start of the signature block in <paramref name="Html"/>, as the user left it, or -1 for none.</param>
/// <param name="SignatureEnd">The end of the signature block in <paramref name="Html"/>, or -1 for none.</param>
/// <param name="SignatureSource">What the signature block was made from: the signature HTML or its text, or an empty string for none.</param>
/// <param name="SignatureHtml">The HTML of the signature block as the pane put it there, or an empty string for none.</param>
/// <param name="SignatureEdited">True once Edit moved the signature into the body.</param>
/// <param name="SignatureShown">False while the "…" button hides the signature below the body.</param>
/// <param name="Defaults">The fields of a draft with nothing of the user. See <c>IsEmpty</c>.</param>
internal sealed record ComposeState(
    string Kind,
    uint Account,
    long? SourceId,
    string To,
    string Cc,
    string Bcc,
    bool CcBccShown,
    string Subject,
    string Body,
    string Quote,
    bool QuoteShown,
    IReadOnlyList<Attachment> Attachments,
    (string To, string Cc, string Bcc, string Subject, string Body, string Quote) Prefill,
    string? Signature,
    string? DraftId,
    int Caret,
    bool Saved,
    uint DraftAccount,
    string? InReplyTo,
    IReadOnlyList<string>? References,
    string? Html = null,
    string SignatureText = "",
    int SignatureStart = -1,
    int SignatureEnd = -1,
    string SignatureSource = "",
    string SignatureHtml = "",
    bool SignatureEdited = false,
    bool SignatureShown = true,
    (string To, string Cc, string Bcc, string Subject, string Quote, string Files) Defaults = default);

/// <summary>
/// The fields that a draft save writes. See <see cref="ComposePane.SaveAsync"/>.
/// </summary>
/// <param name="Account">The account of the draft.</param>
/// <param name="To">The text of To.</param>
/// <param name="Cc">The text of Cc.</param>
/// <param name="Bcc">The text of Bcc.</param>
/// <param name="Subject">The subject.</param>
/// <param name="Body">The HTML of the body, so a change of format counts as a change too.</param>
/// <param name="Quote">The text of the quote box.</param>
/// <param name="Signature">The chosen signature.</param>
internal sealed record SavedFields(uint Account, string To, string Cc, string Bcc, string Subject, string Body, string Quote, string? Signature, string Files = "");
