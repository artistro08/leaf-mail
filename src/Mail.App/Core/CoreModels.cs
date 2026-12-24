using System.Text.Json.Serialization;

namespace Mail.App.Core;

// =========================================================================
// REQUESTS
// =========================================================================

/// <summary>Asks for the signed-in accounts. The reply is <see cref="AccountsReply"/>.</summary>
internal sealed record AccountsRequest
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "accounts";
}

/// <summary>
/// Checks the login, saves the password and starts the sync. A new address adds an account. The reply is
/// <see cref="Account"/>.
/// </summary>
/// <param name="Email">The Gmail address.</param>
/// <param name="AppPassword">The app password, with no whitespace.</param>
internal sealed record SignInRequest(string Email, string AppPassword)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "sign_in";

    /// <summary>Gives the op name only, so a log never holds the password.</summary>
    /// <returns>The op name.</returns>
    public override string ToString() => Op;
}

/// <summary>Deletes the password and the mail of one account. The reply is null.</summary>
/// <param name="Account">The account number.</param>
internal sealed record SignOutRequest(uint Account)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "sign_out";
}

/// <summary>Starts a sync at once. The reply is null.</summary>
internal sealed record SyncNowRequest
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "sync_now";
}

/// <summary>Lists one row per thread. The reply is <see cref="ListReply"/>.</summary>
/// <param name="View">
/// <c>smart</c>, <c>new_senders</c>, <c>pinned</c>, <c>snoozed</c>, <c>sent</c>, <c>done</c>, <c>trash</c> or <c>spam</c>.
/// </param>
/// <param name="Account">The account to list, or null for all accounts merged.</param>
internal sealed record ListRequest(string View, uint? Account = null)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "list";
}

/// <summary>Lists the threads that match a search. The reply is <see cref="ListReply"/>.</summary>
/// <param name="View">The search.</param>
/// <param name="Account">The account to search, or null for all accounts.</param>
internal sealed record SearchRequest(SearchView View, uint? Account = null)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "list";
}

/// <summary>The view of a <see cref="SearchRequest"/>.</summary>
/// <param name="Search">The text to find.</param>
internal sealed record SearchView(string Search);

/// <summary>Lists the threads with a Gmail user label. The reply is <see cref="ListReply"/>.</summary>
/// <param name="View">The label.</param>
/// <param name="Account">The account to list, or null for all accounts.</param>
internal sealed record LabelListRequest(LabelView View, uint? Account = null)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "list";
}

/// <summary>The view of a <see cref="LabelListRequest"/>.</summary>
/// <param name="Label">The label name, such as <c>Work/Clients</c>.</param>
internal sealed record LabelView(string Label);

/// <summary>Lists the Gmail user labels. The reply is <see cref="LabelsReply"/>.</summary>
/// <param name="Account">The account, or null for the labels of all accounts, with the counts summed by name.</param>
internal sealed record LabelsRequest(uint? Account = null)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "labels";
}

/// <summary>Gives the messages of a thread and marks them read. The reply is <see cref="ThreadReply"/>.</summary>
/// <param name="Account">The account of the list row.</param>
/// <param name="ThreadId">The thread ID of a list row.</param>
/// <param name="Id">The ID of the list row. Its folder, All Mail or Spam, picks the messages. Null for All Mail.</param>
/// <param name="Peek">True for the Gatekeeper preview: the core changes nothing (no read mark) and blocks remote
/// images.</param>
internal sealed record ThreadRequest(uint Account, long ThreadId, long? Id, bool Peek = false)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "thread";
}

/// <summary>Changes messages. The reply is <see cref="UndoReply"/>.</summary>
/// <param name="Account">The account of the messages.</param>
/// <param name="Action">
/// <c>archive</c>, <c>move_to_inbox</c>, <c>trash</c>, <c>mark_read</c>, <c>mark_unread</c>, <c>pin</c>, <c>unpin</c>,
/// <c>snooze</c>, <c>unsnooze</c>, <c>priority</c>, <c>unpriority</c>, <c>report_spam</c> or <c>not_spam</c>. Mail in
/// Spam only takes <c>not_spam</c>.
/// </param>
/// <param name="Ids">The row or message IDs. Most actions apply to the whole thread of a row.</param>
/// <param name="Until">The end of a snooze in Unix seconds. Only <c>snooze</c> uses it.</param>
internal sealed record ActionRequest(uint Account, string Action, IReadOnlyList<long> Ids, long? Until = null)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "action";
}

/// <summary>Asks what the contact card of a sender shows. The reply is <see cref="SenderCard"/>.</summary>
/// <param name="Account">The account of the message.</param>
/// <param name="Address">The sender address.</param>
internal sealed record SenderCardRequest(uint Account, string Address)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "sender_card";
}

/// <summary>What the contact card of a sender shows.</summary>
/// <param name="Category"><c>personal</c>, <c>notification</c>, <c>newsletter</c> or <c>invitation</c>.</param>
/// <param name="Vip">True for a VIP sender.</param>
/// <param name="NewSender">True while Gatekeeper holds the sender as new.</param>
internal sealed record SenderCard(string Category, bool Vip, bool NewSender);

/// <summary>
/// Changes what the user decided about senders of one account. The reply is <see cref="UndoReply"/>, one token for all
/// the addresses.
/// </summary>
/// <param name="Account">The account.</param>
/// <param name="Action"><c>accept</c>, <c>block</c>, <c>unblock</c>, <c>set_category</c>, <c>set_vip</c> or <c>clear_vip</c>.</param>
/// <param name="Addresses">The sender addresses. At least one.</param>
/// <param name="Category">
/// The category for <c>set_category</c>: <c>personal</c>, <c>notification</c>, <c>newsletter</c> or
/// <c>invitation</c>. Null clears the override.
/// </param>
internal sealed record SenderRequest(uint Account, string Action, IReadOnlyList<string> Addresses, string? Category = null)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "sender";
}

/// <summary>
/// Lists the blocked senders of an account, newest block first. The reply is a list of
/// <see cref="BlockedSenderItem"/>.
/// </summary>
/// <param name="Account">The account.</param>
internal sealed record BlockedSendersRequest(uint Account)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "blocked_senders";
}

/// <summary>One sender of <see cref="BlockedSendersRequest"/>.</summary>
/// <param name="Address">The address, in lower case.</param>
/// <param name="Name">The name of a contact, else the newest name on the sender's mail, else the address.</param>
/// <param name="BlockedAt">When the block was made, in Unix seconds, or null for a block from before v9.</param>
internal sealed record BlockedSenderItem(string Address, string Name, long? BlockedAt);

/// <summary>
/// Moves threads to a Gmail label, as the Move of Gmail: the label goes on and the threads leave the inbox. The reply
/// is <see cref="UndoReply"/>.
/// </summary>
/// <param name="Account">The account of the threads.</param>
/// <param name="Ids">The row IDs. Each stands for its thread.</param>
/// <param name="Label">The user label, such as <c>Work/Clients</c>.</param>
internal sealed record MoveRequest(uint Account, IReadOnlyList<long> Ids, string Label)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "move";
}

/// <summary>Marks the threads of one Smart Inbox card as done. The reply is <see cref="UndoReply"/>.</summary>
/// <param name="Section"><c>priority</c>, <c>people</c>, <c>notifications</c> or <c>newsletters</c>.</param>
/// <param name="Account">The account, or null for all accounts under one token.</param>
internal sealed record SweepRequest(string Section, uint? Account = null)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "sweep";
}

/// <summary>
/// Undoes one action. The reply is null. The core refuses with a <c>gone</c> error when the change already went to Gmail,
/// the token is old or used, or a later action changed the same mail.
/// </summary>
/// <param name="Token">The token of <see cref="UndoReply"/>.</param>
internal sealed record UndoRequest(ulong Token)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "undo";
}

/// <summary>
/// Sends a Gmail reaction to a message, to everyone on it (reply-all). The reply is a <see cref="SendReply"/>: the core
/// holds the reaction for the Undo Send Timer, as a send. The core refuses with "You can't react to this message."
/// </summary>
/// <param name="Account">The account of the message.</param>
/// <param name="Id">The message.</param>
/// <param name="Emoji">The emoji.</param>
internal sealed record ReactRequest(uint Account, long Id, string Emoji)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "react";
}

/// <summary>Sets the color of an account. The reply is null.</summary>
/// <param name="Account">The account.</param>
/// <param name="Color">The palette index, 0 to 9.</param>
internal sealed record SetAccountColorRequest(uint Account, uint Color)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "set_account_color";
}

/// <summary>Gives the prefilled fields of a new message. The reply is <see cref="Draft"/>.</summary>
/// <param name="Account">The account that sends the message.</param>
/// <param name="Kind"><c>new</c>, <c>reply</c>, <c>reply_all</c> or <c>forward</c>.</param>
/// <param name="Id">The message to answer or forward. Null for <c>new</c>.</param>
internal sealed record ComposeRequest(uint Account, string Kind, long? Id = null)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "compose";
}

/// <summary>
/// Holds a message for the Undo Send Timer, then sends it. The reply is <see cref="SendReply"/>. A send that fails later
/// gives the event <c>send_failed</c>.
/// </summary>
/// <param name="Account">The account that sends the message. Its address is the sender.</param>
/// <param name="To">The main recipients.</param>
/// <param name="Cc">The copy recipients.</param>
/// <param name="Bcc">The hidden recipients.</param>
/// <param name="Subject">The subject.</param>
/// <param name="Body">The plain text body.</param>
/// <param name="Quote">The text of the quote box. The core adds it after the body and the signature.</param>
/// <param name="QuoteShown">Always false: the quote stays apart from the body, shown or not.</param>
/// <param name="ReplyToId">The message that this message answers, or null.</param>
/// <param name="ForwardId">The message that this message forwards, or null.</param>
/// <param name="DraftId">The Gmail draft of this message, or null. The core deletes it after SMTP accepted the message.</param>
/// <param name="InReplyTo">The In-Reply-To id of a reopened draft, used when the answered message is not stored.</param>
/// <param name="References">The References ids of a reopened draft.</param>
/// <param name="Signature">The chosen signature: a sendAs address, <c>local</c>, or null for none. The core adds its stored copy.</param>
/// <param name="ForwardAttachments">The indexes of the files of the forwarded message that go with it, or null.</param>
/// <param name="Html">The HTML of the rich body, or null for HTML from <paramref name="Body"/>. The core keeps only the allowed tags.</param>
internal sealed record SendRequest(
    uint Account,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    string Body,
    string Quote,
    bool QuoteShown,
    long? ReplyToId = null,
    long? ForwardId = null,
    string? DraftId = null,
    string? InReplyTo = null,
    IReadOnlyList<string>? References = null,
    string? Signature = null,
    IReadOnlyList<int>? ForwardAttachments = null,
    string? Html = null)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "send";
}

/// <summary>
/// Saves the compose fields as a Gmail draft, in place of the draft <paramref name="DraftId"/>. The reply is
/// <see cref="DraftSaved"/>. The core deletes the old draft only after the new one exists.
/// </summary>
/// <param name="Account">The account whose Drafts folder gets the draft.</param>
/// <param name="DraftId">The draft that this save replaces, or null for the first save.</param>
/// <param name="Kind"><c>new</c>, <c>reply</c>, <c>reply_all</c> or <c>forward</c>.</param>
/// <param name="To">The main recipients. An address that is not valid yet is left out of the draft.</param>
/// <param name="Cc">The copy recipients.</param>
/// <param name="Bcc">The hidden recipients.</param>
/// <param name="Subject">The subject.</param>
/// <param name="Body">The plain text body.</param>
/// <param name="Quote">The text of the quote box. The core adds it after the body and the signature.</param>
/// <param name="QuoteShown">Always false: the quote stays apart from the body, shown or not.</param>
/// <param name="ReplyToId">The message that the draft answers, or null.</param>
/// <param name="ForwardId">The message that the draft forwards, or null.</param>
/// <param name="Unfinished">The address text that is not a valid address yet, per box. Opening the draft gives it back.</param>
/// <param name="InReplyTo">The In-Reply-To id of an opened draft, kept when the answered message is not stored.</param>
/// <param name="References">The References ids of an opened draft.</param>
/// <param name="Signature">The chosen signature: a sendAs address, <c>local</c>, or null for none.</param>
/// <param name="ForwardAttachments">The indexes of the files of the forwarded message that the draft keeps, or null.</param>
/// <param name="Html">The HTML of the rich body, or null for HTML from <paramref name="Body"/>.</param>
internal sealed record DraftSaveRequest(
    uint Account,
    string? DraftId,
    string Kind,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    string Body,
    string Quote,
    bool QuoteShown,
    long? ReplyToId = null,
    long? ForwardId = null,
    UnfinishedAddresses? Unfinished = null,
    string? InReplyTo = null,
    IReadOnlyList<string>? References = null,
    string? Signature = null,
    IReadOnlyList<int>? ForwardAttachments = null,
    string? Html = null)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "draft_save";
}

/// <summary>Address text of a draft that is not a valid address yet, per box.</summary>
/// <param name="To">The text of To.</param>
/// <param name="Cc">The text of Cc.</param>
/// <param name="Bcc">The text of Bcc.</param>
internal sealed record UnfinishedAddresses(IReadOnlyList<string> To, IReadOnlyList<string> Cc, IReadOnlyList<string> Bcc);

/// <summary>The reply of <see cref="DraftSaveRequest"/>.</summary>
/// <param name="DraftId">
/// The Gmail ID of the new draft, as a string. Null when Gmail has the draft but its ID could not be read; the
/// previous draft then stays.
/// </param>
internal sealed record DraftSaved(string? DraftId);

/// <summary>Deletes a Gmail draft, as Discard does. The reply is null.</summary>
/// <param name="Account">The account of the draft.</param>
/// <param name="DraftId">The Gmail ID of the draft.</param>
internal sealed record DraftDeleteRequest(uint Account, string DraftId)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "draft_delete";
}

/// <summary>Gives the fields of a draft of the Drafts view. The reply is <see cref="OpenedDraft"/>.</summary>
/// <param name="Account">The account of the draft.</param>
/// <param name="Id">The ID of the draft row.</param>
internal sealed record DraftOpenRequest(uint Account, long Id)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "draft_open";
}

/// <summary>The reply of <see cref="DraftOpenRequest"/>.</summary>
/// <param name="Kind"><c>reply</c> when the draft answers a stored message, <c>forward</c> when it forwards one, else <c>new</c>.</param>
/// <param name="To">The main recipients.</param>
/// <param name="Cc">The copy recipients.</param>
/// <param name="Bcc">The hidden recipients.</param>
/// <param name="Subject">The subject.</param>
/// <param name="Body">The text without the quote when the quote goes apart, else the whole text.</param>
/// <param name="SourceId">The message that the draft answers or forwards, or null.</param>
/// <param name="DraftId">The Gmail ID of the draft. The next save replaces it.</param>
/// <param name="InReplyTo">The In-Reply-To id of the draft, or null.</param>
/// <param name="References">The References ids of the draft.</param>
/// <param name="Signature">The signature of a draft of Leaf Mail: a sendAs address or <c>local</c>. Null for none.</param>
/// <param name="Quote">The quote that the user did not change, apart from the body, or empty.</param>
/// <param name="Attachments">The files of the forwarded message that the draft keeps, or null.</param>
/// <param name="Html">The rich text of the body, without the signature and the quote, or null.</param>
internal sealed record OpenedDraft(
    string Kind,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    string Body,
    long? SourceId,
    string DraftId,
    string? InReplyTo = null,
    IReadOnlyList<string>? References = null,
    string? Signature = null,
    string Quote = "",
    IReadOnlyList<Attachment>? Attachments = null,
    string? Html = null);

/// <summary>Reads the settings, and sets them when given. The reply is <see cref="Settings"/>.</summary>
/// <param name="Gatekeeper">The new Gatekeeper state, or null to keep it.</param>
/// <param name="ViewMode">The new layout of the island, <c>split</c> or <c>list</c>, or null to keep it.</param>
/// <param name="CommandUse">The new use counts of the command bar, by command name, or null to keep them.</param>
/// <param name="ListWidth">The new width of the list column of the split view, 362 to 464, or null to keep it.</param>
/// <param name="RunInBackground">True to hide the window on close and keep the app running, or null to keep it.</param>
/// <param name="StartWithWindows">True to start the app at sign-in, or null to keep it.</param>
/// <param name="ShowTrayIcon">True to show the tray icon, or null to keep it.</param>
/// <param name="Notifications">True to show notifications for new mail, or null to keep it.</param>
/// <param name="DarkMail">True to show HTML mail with dark colors in the dark theme, or null to keep it.</param>
/// <param name="CopyCodes">True to copy the one-time code of new mail to the clipboard, or null to keep it.</param>
/// <param name="MinimizeOldEmails">True to show the older messages of a conversation as one line each, or null to keep it.</param>
/// <param name="UndoSendSecs">The new Undo Send Timer in seconds (5, 10, 15, 30 or 60), or null to keep it.</param>
/// <param name="DefaultFrom">The new "Send emails by default from": <c>last_used</c> or the address of an account, or null
/// to keep it.</param>
internal sealed record SettingsRequest(bool? Gatekeeper = null, string? ViewMode = null, IReadOnlyDictionary<string, uint>? CommandUse = null, uint? ListWidth = null, bool? RunInBackground = null, bool? StartWithWindows = null, bool? ShowTrayIcon = null, bool? Notifications = null, bool? DarkMail = null, bool? CopyCodes = null, bool? MinimizeOldEmails = null, uint? UndoSendSecs = null, string? DefaultFrom = null)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "settings";
}

/// <summary>Writes an attachment to a file. The reply is null.</summary>
/// <param name="Account">The account of the message.</param>
/// <param name="Id">The message ID.</param>
/// <param name="Index">The attachment index from <see cref="Attachment.Index"/>.</param>
/// <param name="Path">The full path of the file to write.</param>
internal sealed record SaveAttachmentRequest(uint Account, long Id, int Index, string Path)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "save_attachment";
}

/// <summary>Writes messages of a conversation to a PDF file, in light colors. The reply is null.</summary>
/// <param name="Account">The account of the messages.</param>
/// <param name="Title">The title of the PDF: the subject of the conversation.</param>
/// <param name="Messages">The messages, oldest first.</param>
/// <param name="Path">The full path of the file to write.</param>
internal sealed record SavePdfRequest(uint Account, string Title, IReadOnlyList<PdfMessage> Messages, string Path)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "save_pdf";
}

/// <summary>Prints messages of a conversation, in light colors. The reply is null, also when the printer asks for a file
/// and the user cancels that.</summary>
/// <param name="Account">The account of the messages.</param>
/// <param name="Title">The name of the print job: the subject of the conversation.</param>
/// <param name="Messages">The messages, oldest first.</param>
/// <param name="Printer">The device context of the printer. It stays open.</param>
/// <param name="Pages">The pages to print, or none for all of them.</param>
/// <param name="Output">The file that a test run prints to, or null for the printer.</param>
internal sealed record PrintRequest(uint Account, string Title, IReadOnlyList<PdfMessage> Messages, long Printer, IReadOnlyList<PageRange> Pages, string? Output)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "print";
}

/// <summary>Pages of <see cref="PrintRequest"/>, such as 2 to 4. The first page is 1.</summary>
/// <param name="From">The first page.</param>
/// <param name="To">The last page, which prints too.</param>
internal readonly record struct PageRange(uint From, uint To);

/// <summary>One message of <see cref="SavePdfRequest"/> or <see cref="PrintRequest"/>.</summary>
/// <param name="Id">The message ID.</param>
/// <param name="Header">The header lines, such as "From: Ann &lt;ann@example.com&gt;".</param>
/// <param name="ShowImages">True to show the remote images, as the reader shows them for the message.</param>
internal sealed record PdfMessage(long Id, IReadOnlyList<string> Header, bool ShowImages);

/// <summary>Lays out a message for tiles. The reply is <see cref="RenderDoc"/>.</summary>
/// <param name="Account">The account of the message.</param>
/// <param name="Id">The message ID.</param>
/// <param name="Width">The viewport width in DIPs. 1 CSS px is 1 DIP, and the content is never scaled to fit.</param>
/// <param name="Scale">The device pixels for each DIP.</param>
/// <param name="ShowImages">True to load remote images. Offline, the core never loads them.</param>
/// <param name="Dark">True to show dark colors. Mail that is already dark keeps its colors.</param>
/// <param name="Signature">A stored signature to lay out in place of the message, or null.</param>
/// <param name="ShowQuote">False to hide the quoted history of the message. The reply tells whether it has one.</param>
/// <param name="DirectWrite">True when the Direct2D presenter draws the document: text then measures with
/// DirectWrite, and the tiles draw no text.</param>
internal sealed record RenderOpenRequest(uint Account, long Id, float Width, float Scale, bool ShowImages, bool Dark, SignatureDoc? Signature = null, bool ShowQuote = true, bool DirectWrite = false)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "render_open";
}

/// <summary>Names a stored signature for <see cref="RenderOpenRequest"/>.</summary>
/// <param name="Account">The account.</param>
/// <param name="SendAs">The sendAs address, or <c>local</c>.</param>
internal sealed record SignatureDoc(uint Account, string SendAs);

/// <summary>Gives the signatures of an account. The reply is <see cref="SignaturesReply"/>.</summary>
/// <param name="Account">The account.</param>
internal sealed record SignaturesRequest(uint Account)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "signatures";
}

/// <summary>Gets the Gmail signatures of a Google account again. The reply is null.</summary>
/// <param name="Account">The account.</param>
internal sealed record SignaturesRefreshRequest(uint Account)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "signatures_refresh";
}

/// <summary>Saves the plain-text signature of an app-password account. The reply is null.</summary>
/// <param name="Account">The account.</param>
/// <param name="Text">The signature, or an empty string for none.</param>
internal sealed record SetSignatureTextRequest(uint Account, string Text)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "set_signature_text";
}

/// <summary>The reply of <see cref="SignaturesRequest"/>.</summary>
/// <param name="Source"><c>gmail</c> for a Google account, <c>local</c> for an app-password account.</param>
/// <param name="State"><c>ok</c>, <c>needs_scope</c> (Google must grant one more permission) or <c>error</c>.</param>
/// <param name="Items">The signatures.</param>
/// <param name="Error">The error text of the last failed Gmail fetch, or null.</param>
internal sealed record SignaturesReply(string Source, string State, IReadOnlyList<SignatureItem> Items, string? Error = null);

/// <summary>One signature of <see cref="SignaturesReply"/>.</summary>
/// <param name="SendAs">The sendAs address, or <c>local</c>.</param>
/// <param name="Name">The display name of the sendAs address.</param>
/// <param name="Default">True for the default signature of the account.</param>
/// <param name="Text">The plain text of the signature.</param>
/// <param name="Html">The sanitized HTML of a Gmail signature, with its images and links, or null for a plain-text one.</param>
internal sealed record SignatureItem(string SendAs, string Name, bool Default, string Text, string? Html = null);

/// <summary>Shows an open document with dark or original colors, with no new layout. The reply is <see cref="RenderColors"/>.</summary>
/// <param name="Doc">The document.</param>
/// <param name="Dark">True for dark colors.</param>
internal sealed record RenderSetDarkRequest(ulong Doc, bool Dark)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "render_set_dark";
}

/// <summary>Lays out an open document again. The reply is <see cref="RenderHeight"/>.</summary>
/// <param name="Doc">The document.</param>
/// <param name="Width">The viewport width in DIPs.</param>
/// <param name="Scale">The device pixels for each DIP.</param>
internal sealed record RenderResizeRequest(ulong Doc, float Width, float Scale)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "render_resize";
}

/// <summary>Gives the link and the text at a point of a document. The reply is <see cref="RenderHit"/> or null.</summary>
/// <param name="Doc">The document.</param>
/// <param name="X">X in device pixels.</param>
/// <param name="Y">Y in device pixels, from the top of the document.</param>
internal sealed record RenderHitRequest(ulong Doc, float X, float Y)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "render_hit";
}

/// <summary>Gives the image at a point of a document as PNG. The reply is <see cref="RenderImage"/> or null.</summary>
/// <param name="Doc">The document.</param>
/// <param name="X">X in device pixels.</param>
/// <param name="Y">Y in device pixels, from the top of the document.</param>
internal sealed record RenderImageRequest(ulong Doc, float X, float Y)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "render_image";
}

/// <summary>
/// Turns on playing of the animated GIFs of a document and lists them. The tiles then leave them out. The reply
/// is <see cref="RenderAnimated"/>.
/// </summary>
/// <param name="Doc">The document.</param>
internal sealed record RenderAnimatedRequest(ulong Doc)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "render_animated";
}

/// <summary>Gives the bytes of an animated GIF of <see cref="RenderAnimated"/>. The reply is <see cref="RenderAnimationBytes"/> or null.</summary>
/// <param name="Doc">The document.</param>
/// <param name="Key">The key of the image.</param>
internal sealed record RenderAnimationBytesRequest(ulong Doc, string Key)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "render_animation_bytes";
}

/// <summary>Changes the text selection of a document at a point. The reply is <see cref="RenderSelection"/>.</summary>
/// <param name="Doc">The document.</param>
/// <param name="Mode"><c>start</c>, <c>extend</c>, <c>word</c>, <c>all</c> or <c>clear</c>.</param>
/// <param name="X">X in device pixels.</param>
/// <param name="Y">Y in device pixels, from the top of the document.</param>
internal sealed record RenderSelectRequest(ulong Doc, string Mode, float X, float Y)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "render_select";
}

/// <summary>Gives the selected text of a document. The reply is <see cref="RenderText"/>.</summary>
/// <param name="Doc">The document.</param>
internal sealed record RenderSelectionTextRequest(ulong Doc)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "render_selection_text";
}

/// <summary>Closes a document. The reply is null. An unknown document is not an error.</summary>
/// <param name="Doc">The document.</param>
internal sealed record RenderCloseRequest(ulong Doc)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "render_close";
}

/// <summary>Writes the fixture mailboxes of two accounts. Only a Debug core has this op. The reply is null.</summary>
/// <param name="Extra">Extra inbox threads and extra archived threads for the first account.</param>
/// <param name="Labels">Extra user labels for the first account.</param>
/// <param name="Now">The current time of the demo mail in Unix seconds, or null for the clock.</param>
/// <param name="Notifications">Extra Notifications threads for the first account.</param>
/// <param name="Reader">True to add the reader threads: a long subject and two light HTML messages.</param>
/// <param name="Rollup">True to add the roll-up threads: threads of one to four messages, some unread.</param>
/// <param name="V7">True to add the v7 mail, such as the XHTML mail "Your mail for today".</param>
/// <param name="V8">True to add the v8 mail, such as the wide receipt and the reactions.</param>
internal sealed record DebugSeedRequest(uint Extra = 0, uint Labels = 0, long? Now = null, uint Notifications = 0, bool Reader = false, bool Rollup = false, bool V7 = false, bool V8 = false)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "debug_seed";
}

/// <summary>
/// Gives an account a sync <c>auth</c> error, as a refused login does. Only a Debug core has this op. The reply is null.
/// </summary>
/// <param name="Account">The account number.</param>
internal sealed record DebugAuthErrorRequest(uint Account)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "debug_auth_error";
}

/// <summary>
/// Makes the core send an event of an account, such as <c>sync_status</c> with <c>idle</c>. Only a Debug core has this
/// op. The reply is null.
/// </summary>
/// <param name="Account">The account number.</param>
/// <param name="Event">The event name.</param>
/// <param name="State">The state of the event, or null.</param>
internal sealed record DebugEventRequest(uint Account, string Event, string? State = null)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "debug_event";
}

/// <summary>
/// Adds new mail as a sync does, with its <c>new_mail</c> event: a message in Carol's demo thread, or that many new
/// threads. Only a Debug core has this op. The reply is null.
/// </summary>
/// <param name="Now">The time of the new mail in Unix seconds, or null for the clock.</param>
/// <param name="Count">The number of new messages, or null for 1.</param>
/// <param name="Code">True for one new message with the one-time code 482913 in place of the others.</param>
/// <param name="NewSenders">True to leave the senders of new threads new, so they go to the Gatekeeper strip.</param>
/// <param name="Kind">
/// One new message of a shape in place of the others: <c>preheader</c>, <c>image</c>, <c>attachment</c> or
/// <c>nosubject</c>, for the notification tests. Null for none.
/// </param>
/// <param name="Launch">True to send the event as the first sync after the start does.</param>
internal sealed record DebugNewMailRequest(long? Now = null, uint? Count = null, bool Code = false, bool NewSenders = false, string? Kind = null, bool Launch = false)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "debug_new_mail";
}

#if EnableTestHooks
/// <summary>
/// Marks a thread read as a sync does after the user read it in another client, with the <c>mail_cleared</c> event of
/// that sync. Only a Debug core has this op. The reply is null.
/// </summary>
/// <param name="Account">The account number.</param>
/// <param name="ThreadId">The Gmail thread ID.</param>
internal sealed record DebugReadElsewhereRequest(uint Account, long ThreadId)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "debug_read_elsewhere";
}
#endif

/// <summary>
/// Makes an offline send succeed without SMTP, so a UI test can send. Only a Debug core has this op. The reply is null.
/// </summary>
/// <param name="Ok">True for a send that succeeds.</param>
internal sealed record DebugSendOkRequest(bool Ok)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "debug_send_ok";
}

/// <summary>
/// Saves the app-wide Google OAuth client. Two empty values delete it. The reply is
/// <see cref="OauthConfigReply"/>.
/// </summary>
/// <param name="ClientId">The client ID.</param>
/// <param name="ClientSecret">The client secret.</param>
internal sealed record OauthConfigRequest(string ClientId, string ClientSecret)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "oauth_config";

    /// <summary>Gives the op name only, so a log never holds the secret.</summary>
    /// <returns>The op name.</returns>
    public override string ToString() => Op;
}

/// <summary>Tells if the Google OAuth client is saved. The reply is <see cref="OauthConfigReply"/>.</summary>
internal sealed record OauthConfigGetRequest
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "oauth_config_get";
}

/// <summary>
/// Starts the Google sign-in for mail and contacts. The reply is <see cref="GoogleSignInReply"/>. The event
/// <c>google_sign_in</c> tells the result.
/// </summary>
/// <param name="Account">The account to sign in again or to switch to Google sign-in, or null for a new account.</param>
internal sealed record GoogleSignInRequest(uint? Account)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "google_sign_in";
}

/// <summary>
/// Gives the cached photo of an address. The reply is <see cref="PhotoReply"/>. When the reply is pending, the event
/// <c>photo</c> comes when the lookup ends.
/// </summary>
/// <param name="Account">The account that shows the address.</param>
/// <param name="Email">The address.</param>
internal sealed record PhotoRequest(uint Account, string Email)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "photo";
}

/// <summary>Gives up to 10 contacts and senders that match. The reply is a list of <see cref="ContactMatch"/>.</summary>
/// <param name="Account">The account, or null for all accounts.</param>
/// <param name="Query">The start or a part of a name or an address.</param>
internal sealed record ContactsSearchRequest(uint? Account, string Query)
{
    /// <summary>Gets the op name.</summary>
    public string Op { get; } = "contacts_search";
}

// =========================================================================
// REPLIES
// =========================================================================

/// <summary>A signed-in account.</summary>
/// <param name="Number">The account number. Requests that target mail carry it.</param>
/// <param name="Email">The Gmail address.</param>
/// <param name="Status">The sync state: <c>idle</c>, <c>syncing</c> or <c>error</c>. Null in a sign-in reply.</param>
/// <param name="Error">The error of the last sync when the state is <c>error</c>.</param>
/// <param name="Broken">
/// True when the store of the account did not open. <see cref="Error"/> then says why, and only sign out works on it.
/// </param>
/// <param name="Color">The palette index of the account color, 0 to 9.</param>
/// <param name="Photo">The path of the cached Google profile photo, or null.</param>
/// <param name="Contacts">The Google contacts state: <c>off</c>, <c>connected</c> or <c>reconnect</c>.</param>
/// <param name="Auth">How the account signs in: <c>password</c> (an app password) or <c>oauth</c> (Google sign-in).</param>
/// <param name="State"><c>ok</c>, or <c>reconnect</c> when a Google sign-in stopped working and the mail of the account stops.</param>
internal sealed record Account([property: JsonPropertyName("account")] uint Number, string Email, string? Status = null, CoreError? Error = null, bool Broken = false, uint Color = 0, string? Photo = null, string Contacts = "off", string Auth = "password", string State = "ok")
{
    /// <summary>Gets whether the account signs in with Google.</summary>
    internal bool IsGoogle => Auth == "oauth";

    /// <summary>Gets whether the Google sign-in of the account stopped working, so the user must sign in again.</summary>
    internal bool NeedsReconnect => State == "reconnect";
}

/// <summary>The reply of <see cref="OauthConfigRequest"/> and <see cref="OauthConfigGetRequest"/>.</summary>
/// <param name="Configured">True when the client ID and the secret are saved.</param>
/// <param name="ClientId">The saved client ID, or an empty string.</param>
internal sealed record OauthConfigReply(bool Configured, string ClientId = "");

/// <summary>The reply of <see cref="GoogleSignInRequest"/>.</summary>
/// <param name="Url">The Google sign-in page for the browser.</param>
internal sealed record GoogleSignInReply(string Url);

/// <summary>The reply of <see cref="PhotoRequest"/>.</summary>
/// <param name="Path">The cached file, or null when there is no photo.</param>
/// <param name="Type"><c>bitmap</c> or <c>svg</c>.</param>
/// <param name="Pending">True when a lookup started. The event <c>photo</c> then gives the result.</param>
internal sealed record PhotoReply(string? Path = null, string? Type = null, bool Pending = false);

/// <summary>One match of <see cref="ContactsSearchRequest"/>.</summary>
/// <param name="Name">The name, or an empty string.</param>
/// <param name="Email">The address.</param>
internal sealed record ContactMatch(string Name, string Email);

/// <summary>The reply of an action that can be undone for a few seconds.</summary>
/// <param name="Undo">The token for <see cref="UndoRequest"/>.</param>
internal sealed record UndoReply(ulong Undo);

/// <summary>The reply of <see cref="SendRequest"/>: the message waits for the Undo Send Timer.</summary>
/// <param name="Undo">The token for <see cref="UndoRequest"/>. Undo takes the message back before it goes.</param>
/// <param name="HoldMs">The time until the message goes, in milliseconds.</param>
internal sealed record SendReply(ulong Undo, ulong HoldMs);

/// <summary>The reply of <see cref="AccountsRequest"/>.</summary>
/// <param name="Accounts">The accounts, by number.</param>
internal sealed record AccountsReply(IReadOnlyList<Account> Accounts);

/// <summary>One list row. A row stands for its thread.</summary>
/// <param name="Id">The ID of the newest matching message of the thread.</param>
/// <param name="ThreadId">The Gmail thread ID.</param>
/// <param name="FromName">The sender name.</param>
/// <param name="FromAddress">The sender address.</param>
/// <param name="Subject">The subject of the newest message.</param>
/// <param name="Snippet">The start of the text.</param>
/// <param name="Date">The date in Unix seconds.</param>
/// <param name="Unread">True when a message of the thread is unread.</param>
/// <param name="Pinned">True when the thread is starred.</param>
/// <param name="Priority">True when the thread or its sender is priority.</param>
/// <param name="Category"><c>personal</c>, <c>notification</c>, <c>newsletter</c> or <c>invitation</c>.</param>
/// <param name="Section">
/// The Smart Inbox section: <c>pinned</c>, <c>priority</c>, <c>people</c>, <c>notifications</c> or
/// <c>newsletters</c>. Null outside the Smart Inbox.
/// </param>
/// <param name="SnoozedUntil">The end of the snooze in Unix seconds, or null.</param>
/// <param name="HasAttachments">True when a message has attachments.</param>
/// <param name="ThreadCount">The number of messages in the thread.</param>
/// <param name="InInbox">True when a message of the thread is in the inbox.</param>
/// <param name="Account">The account of the thread.</param>
/// <param name="To">The names of the recipients, or their addresses. Only rows of the Drafts view have them.</param>
/// <param name="DraftId">The Gmail ID of the draft. Only rows of the Drafts view have it.</param>
/// <param name="ToAddress">The address of the first recipient, for the avatar. Only rows of the Drafts view have it.</param>
/// <param name="FromMe">True when the newest message of the thread is one the user sent: the row shows its snippet and date, and "Me" as the sender.</param>
/// <param name="Senders">The people of the thread other than the user, newest first, which name the row (Spark order 2).</param>
internal sealed record Summary(
    long Id,
    long ThreadId,
    string FromName,
    string FromAddress,
    string Subject,
    string Snippet,
    long Date,
    bool Unread,
    bool Pinned,
    bool Priority,
    string Category,
    string? Section,
    long? SnoozedUntil,
    bool HasAttachments,
    uint ThreadCount,
    bool InInbox,
    uint Account,
    IReadOnlyList<string>? To = null,
    string? DraftId = null,
    string? ToAddress = null,
    bool FromMe = false,
    IReadOnlyList<string>? Senders = null);

/// <summary>The reply of <see cref="ListRequest"/> and <see cref="SearchRequest"/>.</summary>
/// <param name="Items">The rows.</param>
/// <param name="NewSenders">The number of threads that wait in New Senders.</param>
internal sealed record ListReply(IReadOnlyList<Summary> Items, uint NewSenders);

/// <summary>The reply of <see cref="LabelsRequest"/>.</summary>
/// <param name="Labels">The user labels, sorted by name.</param>
internal sealed record LabelsReply(IReadOnlyList<Label> Labels);

/// <summary>One Gmail user label.</summary>
/// <param name="Name">The name. A nested label has its full path, such as <c>Work/Clients</c>.</param>
/// <param name="Count">The number of threads with the label, without Trash.</param>
internal sealed record Label(string Name, uint Count);

/// <summary>The reply of <see cref="ThreadRequest"/>.</summary>
/// <param name="Messages">The messages, oldest first.</param>
/// <param name="Drafts">The Gmail drafts of the thread, oldest first, which show under the messages, or null.</param>
internal sealed record ThreadReply(IReadOnlyList<ThreadMessage> Messages, IReadOnlyList<ThreadDraft>? Drafts = null);

/// <summary>One Gmail draft of a thread.</summary>
/// <param name="Account">The account of the draft.</param>
/// <param name="Id">The ID of the draft row, for <see cref="DraftOpenRequest"/>.</param>
/// <param name="DraftId">The Gmail ID of the draft, for <see cref="DraftDeleteRequest"/> and <see cref="SendRequest"/>.</param>
/// <param name="To">The names of the recipients, or their addresses.</param>
/// <param name="Date">The save time in Unix seconds.</param>
/// <param name="Queued">True while a send of the draft waits in the core.</param>
/// <param name="Snippet">A short text preview of the body, shown when the body can't render.</param>
/// <param name="Text">The new text of a plain-text draft, without its quoted history, or null for an HTML draft.</param>
internal sealed record ThreadDraft(uint Account, long Id, string DraftId, IReadOnlyList<string> To, long Date, bool Queued = false, string Snippet = "", string? Text = null);

/// <summary>One message of a thread.</summary>
/// <param name="Id">The message ID.</param>
/// <param name="FromName">The sender name.</param>
/// <param name="FromAddress">The sender address.</param>
/// <param name="To">The main recipients.</param>
/// <param name="Cc">The copy recipients.</param>
/// <param name="Date">The date in Unix seconds.</param>
/// <param name="Subject">The subject.</param>
/// <param name="Unread">The state before the call. The call then marks the message read.</param>
/// <param name="Snippet">The start of the text.</param>
/// <param name="Attachments">The attachments.</param>
/// <param name="Account">The account of the message.</param>
/// <param name="Text">The text of plain-text mail, or null for HTML mail, which the canvas draws.</param>
/// <param name="Images">
/// <c>allow</c> to load remote images at once, or <c>block</c> to keep them hidden until Show images.
/// </param>
/// <param name="Quote">The trailing quoted history of plain-text mail, apart from <paramref name="Text"/>, or null.</param>
/// <param name="Reactions">The Gmail reactions to the message, folded into it from the thread, or null.</param>
/// <param name="CanReact">True when Gmail takes a reaction to the message.</param>
internal sealed record ThreadMessage(
    long Id,
    string FromName,
    string FromAddress,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    long Date,
    string Subject,
    bool Unread,
    string Snippet,
    IReadOnlyList<Attachment> Attachments,
    uint Account,
    string? Text,
    string Images = "block",
    string? Quote = null,
    IReadOnlyList<Reaction>? Reactions = null,
    bool CanReact = false);

/// <summary>One Gmail reaction to a message.</summary>
/// <param name="Emoji">The emoji.</param>
/// <param name="FromName">The name of the person who reacted, or empty.</param>
/// <param name="FromAddress">The address of the person who reacted.</param>
/// <param name="Mine">True when the account itself reacted.</param>
internal sealed record Reaction(string Emoji, string FromName, string FromAddress, bool Mine);

/// <summary>One attachment of a message.</summary>
/// <param name="Index">The index for <see cref="SaveAttachmentRequest"/>.</param>
/// <param name="Name">The file name.</param>
/// <param name="Size">The size in bytes.</param>
/// <param name="Mime">The MIME type.</param>
internal sealed record Attachment(int Index, string Name, long Size, string Mime);

/// <summary>The prefilled fields of a new message.</summary>
/// <param name="To">The main recipients.</param>
/// <param name="Cc">The copy recipients.</param>
/// <param name="Subject">The subject.</param>
/// <param name="Body">The body. Empty for a reply and a forward.</param>
/// <param name="Quote">The quote of a reply ("On ..., ... wrote:" and the "> " lines) or the forwarded message, apart from the body. Empty for new mail.</param>
/// <param name="Attachments">The files of the original that a forward carries, or null.</param>
internal sealed record Draft(IReadOnlyList<string> To, IReadOnlyList<string> Cc, string Subject, string Body, string Quote = "", IReadOnlyList<Attachment>? Attachments = null);

/// <summary>The settings of the core.</summary>
/// <param name="Gatekeeper">True when mail from new senders waits in New Senders.</param>
/// <param name="ViewMode">The layout of the island: <c>split</c> (the default) or <c>list</c>.</param>
/// <param name="CommandUse">How often each command of the command bar ran, by command name.</param>
/// <param name="ListWidth">The width of the list column of the split view in effective pixels.</param>
/// <param name="RunInBackground">True when close hides the window and the app keeps running. On by default.</param>
/// <param name="StartWithWindows">True when the app starts at sign-in. Off by default.</param>
/// <param name="ShowTrayIcon">True when the tray icon shows. On by default.</param>
/// <param name="Notifications">True when new mail shows notifications. On by default.</param>
/// <param name="DarkMail">True when HTML mail shows with dark colors in the dark theme. On by default.</param>
/// <param name="CopyCodes">True when the one-time code of new mail goes to the clipboard. On by default.</param>
/// <param name="MinimizeOldEmails">True when a conversation opens with the messages before the first unread one
/// collapsed. On by default.</param>
/// <param name="UndoSendSecs">The Undo Send Timer: the seconds that a send waits, so Undo can take it back. 5 by default.</param>
/// <param name="DefaultFrom">"Send emails by default from": <c>last_used</c> (the default) or the address of an account.</param>
/// <param name="LastFrom">The address of the account of the last send from Leaf Mail, or empty when none.</param>
/// <param name="ReactionCounts">How often each emoji was sent as a reaction, for the most used first in the picker.</param>
internal sealed record Settings(bool Gatekeeper, string ViewMode = "split", IReadOnlyDictionary<string, uint>? CommandUse = null, uint ListWidth = 362, bool RunInBackground = true, bool StartWithWindows = false, bool ShowTrayIcon = true, bool Notifications = true, bool DarkMail = true, bool CopyCodes = true, bool MinimizeOldEmails = true, uint UndoSendSecs = 5, string DefaultFrom = "last_used", string LastFrom = "", IReadOnlyDictionary<string, uint>? ReactionCounts = null);

/// <summary>An open document for tiles.</summary>
/// <param name="Doc">The document.</param>
/// <param name="Height">The height in device pixels.</param>
/// <param name="Width">
/// The content width in DIPs: the width of the request, or more when the content is wider. A tile row has
/// <c>ceil(Width * scale)</c> pixels.
/// </param>
/// <param name="HasRemoteImages">True when the message has remote images that did not load.</param>
/// <param name="Paper">The paper under the mail as <c>#rrggbb</c>.</param>
/// <param name="Dark">True when the tiles show dark colors. False for mail that is already dark.</param>
/// <param name="AlreadyDark">True when the mail is dark by itself, also when dark colors were not asked for.</param>
/// <param name="HasQuote">True when the message has quoted history that trails it, shown or hidden.</param>
/// <param name="QuoteTop">The top of the 32 DIP gap before shown history in device pixels, or null.</param>
/// <param name="Cut">True when the message was too long to lay out and its text was cut, so not all of it shows.</param>
internal sealed record RenderDoc(ulong Doc, uint Height, float Width, bool HasRemoteImages, string Paper = "#ffffff", bool Dark = false, bool AlreadyDark = false, bool HasQuote = false, uint? QuoteTop = null, bool Cut = false);

/// <summary>The colors of a document after <see cref="RenderSetDarkRequest"/>.</summary>
/// <param name="Paper">The paper under the mail as <c>#rrggbb</c>.</param>
/// <param name="Dark">True when the tiles show dark colors.</param>
internal sealed record RenderColors(string Paper, bool Dark);

/// <summary>The new size of a document after <see cref="RenderResizeRequest"/>.</summary>
/// <param name="Height">The height in device pixels.</param>
/// <param name="Width">The content width in DIPs. See <see cref="RenderDoc"/>.</param>
/// <param name="QuoteTop">The top of the gap before shown history in device pixels, or null.</param>
internal sealed record RenderHeight(uint Height, float Width, uint? QuoteTop = null);

/// <summary>The layout of a new Direct2D scene, from <see cref="CoreClient.D2dUpdate"/>.</summary>
/// <param name="Width">The viewport width in DIPs of the layout. It can be older than the one asked for.</param>
/// <param name="Scale">The device pixels for each DIP of the layout.</param>
/// <param name="ContentWidth">The content width in DIPs. See <see cref="RenderDoc"/>.</param>
/// <param name="Height">The height in device pixels.</param>
/// <param name="QuoteTop">The top of the gap before shown history in device pixels, or null.</param>
internal readonly record struct D2dLayout(float Width, float Scale, float ContentWidth, uint Height, uint? QuoteTop);

/// <summary>The link and the text at a point of a document.</summary>
/// <param name="Href">The link target, or null when the point is not on a link.</param>
/// <param name="Text">True when the point is over text.</param>
internal sealed record RenderHit(string? Href, bool Text);

/// <summary>The image at a point of a document.</summary>
/// <param name="Png">The image as PNG, in base64 on the wire. The serializer decodes it straight into bytes.</param>
internal sealed record RenderImage(byte[] Png);

/// <summary>The animated GIFs of a document, for the app to play over the tiles.</summary>
/// <param name="Images">The images, in paint order.</param>
internal sealed record RenderAnimated(IReadOnlyList<AnimatedImage> Images);

/// <summary>One animated GIF of <see cref="RenderAnimated"/>.</summary>
/// <param name="Key">Names its bytes for <see cref="RenderAnimationBytesRequest"/>.</param>
/// <param name="Rect">The box that the image fills: x, y, width and height in device pixels from the top of the document.</param>
/// <param name="Visible">The part of <paramref name="Rect"/> that shows under its clips, in the same units.</param>
internal sealed record AnimatedImage(string Key, float[] Rect, float[] Visible);

/// <summary>The encoded bytes of an animated GIF.</summary>
/// <param name="Data">The bytes, in base64 on the wire. The serializer decodes it straight into bytes.</param>
internal sealed record RenderAnimationBytes(byte[] Data);

/// <summary>The text selection of a document after <see cref="RenderSelectRequest"/>.</summary>
/// <param name="Rects">The line boxes of the selection as x, y, width and height, in device pixels of the document.</param>
/// <param name="HasSelection">True when some text is selected.</param>
internal sealed record RenderSelection(List<float[]> Rects, bool HasSelection);

/// <summary>The selected text of a document after <see cref="RenderSelectionTextRequest"/>.</summary>
/// <param name="Text">The text, with <c>\r\n</c> between blocks.</param>
internal sealed record RenderText(string Text);

/// <summary>An error of the core.</summary>
/// <param name="Kind">
/// <c>auth</c>, <c>network</c>, <c>protocol</c>, <c>not_found</c>, <c>invalid</c>, <c>storage</c> or <c>gone</c>.
/// </param>
/// <param name="Message">The text for the user.</param>
internal sealed record CoreError(string Kind, string Message);

/// <summary>An event of the core.</summary>
/// <param name="Event">
/// <c>changed</c> after data changed, <c>sync_status</c>, <c>contacts_status</c>, <c>photo</c> or
/// <c>google_sign_in</c>.
/// </param>
/// <param name="State">
/// For <c>sync_status</c>: <c>idle</c>, <c>syncing</c> or <c>error</c>. For <c>contacts_status</c>: <c>connected</c>,
/// <c>error</c> or <c>reconnect</c>. For <c>google_sign_in</c>: <c>connected</c> or <c>error</c>.
/// </param>
/// <param name="Error">For a state of <c>error</c>: the error.</param>
/// <param name="Account">The account of the event.</param>
/// <param name="Email">For <c>photo</c>: the address, in lower case. For <c>google_sign_in</c>: the address of the account.</param>
/// <param name="Path">For <c>photo</c>: the cached file, or null when there is no photo.</param>
/// <param name="Type">For <c>photo</c>: <c>bitmap</c> or <c>svg</c>.</param>
/// <param name="Threads">For <c>new_mail</c>: the threads with new mail in the Smart Inbox, one event for each sync.</param>
/// <param name="ThreadIds">
/// For <c>mail_cleared</c>: the threads that have no unread mail in the inbox now (read, done, deleted, spam or snoozed,
/// here or in another client), so their notifications go.
/// </param>
/// <param name="Subject">For <c>send_failed</c>: the subject of the message.</param>
/// <param name="Kind">
/// For <c>send_failed</c>: <c>network</c> when the message stays queued until Gmail answers, or <c>refused</c> when Gmail
/// refused it and it went to Drafts.
/// </param>
/// <param name="Doc">For <c>render_changed</c>: the document whose size changed after its remote images arrived.</param>
/// <param name="Width">For <c>render_changed</c>: the new width of a tile row in device pixels.</param>
/// <param name="Height">For <c>render_changed</c>: the new height in device pixels.</param>
/// <param name="QuoteTop">For <c>render_changed</c>: the new top of the gap before shown history in device pixels.</param>
/// <param name="Launch">
/// For <c>new_mail</c>: true when the mail arrived while Leaf Mail was closed and the first sync after the start got it.
/// </param>
internal sealed record CoreEvent(string Event, string? State, CoreError? Error, uint? Account = null, string? Email = null, string? Path = null, string? Type = null, IReadOnlyList<NewMail>? Threads = null, IReadOnlyList<long>? ThreadIds = null, string? Subject = null, string? Kind = null, ulong? Doc = null, uint? Width = null, uint? Height = null, uint? QuoteTop = null, bool Launch = false);

/// <summary>A thread with new mail, from the <c>new_mail</c> event.</summary>
/// <param name="Id">The ID of the newest new message of the thread.</param>
/// <param name="ThreadId">The Gmail thread ID.</param>
/// <param name="From">The sender name, or the address when the name is empty.</param>
/// <param name="FromAddress">The sender address.</param>
/// <param name="Subject">The subject.</param>
/// <param name="Snippet">The start of the text.</param>
/// <param name="CodeText">
/// The text to search for a one-time code: the subject, then the new text of the message without quoted text, at most
/// 2,000 characters. Never log it.
/// </param>
/// <param name="Date">The send time of the newest new message, in Unix seconds.</param>
/// <param name="Attachments">
/// The attachments of the newest new message: <c>none</c>, <c>images</c> when every one is an image, or <c>files</c>.
/// </param>
internal sealed record NewMail(long Id, long ThreadId, string From, string FromAddress, string Subject, string Snippet, string? CodeText = null, long Date = 0, string Attachments = "none");

/// <summary>The config of <see cref="NativeMethods.Open"/>.</summary>
/// <param name="DataDir">The data folder. It holds <c>accounts/&lt;n&gt;/mail.db</c> for each account.</param>
/// <param name="Offline">True to never use the network. Test runs use it.</param>
/// <param name="Credentials"><c>windows</c> for Credential Manager, or <c>memory</c> for test runs.</param>
/// <param name="Google">The Google and photo services, or null for the real ones. Test runs give a local fake.</param>
/// <param name="ContactsSyncSecs">The time between two contacts syncs in seconds, or null for one day.</param>
/// <param name="CredentialsNamespace">
/// Added to every Credential Manager service name as <c>.&lt;namespace&gt;</c>, or null for the Release names. Debug builds
/// give <c>Debug</c>, so they never touch the secrets of the Release app.
/// </param>
/// <param name="AppScheme">The URL scheme that the page after the Google sign-in opens, or null for no link.</param>
internal sealed record CoreConfig(string DataDir, bool Offline, string Credentials, GoogleEndpoints? Google = null, uint? ContactsSyncSecs = null, string? CredentialsNamespace = null, string? AppScheme = null)
{
#if EnableTestHooks
    /// <summary>Gets the time that a send waits in test runs, in milliseconds, in place of the Undo Send Timer.</summary>
    public ulong? SendHoldMs { get; init; }

    /// <summary>Gets the time that the conversation and mail body replies wait in test runs, in milliseconds.</summary>
    public ulong? OpenDelayMs { get; init; }
#endif
}

/// <summary>The addresses of Google sign-in, the People API and the photo services.</summary>
/// <param name="Auth">The sign-in page.</param>
/// <param name="Token">The token endpoint.</param>
/// <param name="Userinfo">The profile endpoint.</param>
/// <param name="People">The People API base.</param>
/// <param name="Dns">The DNS over HTTPS JSON API.</param>
/// <param name="Gravatar">The Gravatar image base.</param>
/// <param name="Icons">The site icon base.</param>
/// <param name="Revoke">The token revocation endpoint.</param>
/// <param name="Gmail">The Gmail API base.</param>
internal sealed record GoogleEndpoints(string Auth, string Token, string Userinfo, string People, string Dns, string Gravatar, string Icons, string Revoke, string Gmail)
{
    /// <summary>
    /// Gives the addresses of a fake server, with one path for each service.
    /// </summary>
    /// <param name="baseUrl">The fake server, such as <c>http://127.0.0.1:5000</c>.</param>
    /// <returns>The addresses.</returns>
    public static GoogleEndpoints At(string baseUrl) => new(
        baseUrl + "/auth", baseUrl + "/token", baseUrl + "/userinfo", baseUrl + "/people", baseUrl + "/dns", baseUrl + "/gravatar", baseUrl + "/icons", baseUrl + "/revoke", baseUrl + "/gmail/v1");
}

/// <summary>
/// Holds the source-generated JSON code of every core message, so Native AOT needs no reflection.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CoreConfig))]
[JsonSerializable(typeof(AccountsRequest))]
[JsonSerializable(typeof(SignInRequest))]
[JsonSerializable(typeof(SignOutRequest))]
[JsonSerializable(typeof(SyncNowRequest))]
[JsonSerializable(typeof(ListRequest))]
[JsonSerializable(typeof(SearchRequest))]
[JsonSerializable(typeof(LabelListRequest))]
[JsonSerializable(typeof(LabelsRequest))]
[JsonSerializable(typeof(ThreadRequest))]
[JsonSerializable(typeof(ActionRequest))]
[JsonSerializable(typeof(SenderRequest))]
[JsonSerializable(typeof(BlockedSendersRequest))]
[JsonSerializable(typeof(List<BlockedSenderItem>))]
[JsonSerializable(typeof(SenderCardRequest))]
[JsonSerializable(typeof(SenderCard))]
[JsonSerializable(typeof(SweepRequest))]
[JsonSerializable(typeof(MoveRequest))]
[JsonSerializable(typeof(UndoRequest))]
[JsonSerializable(typeof(ReactRequest))]
[JsonSerializable(typeof(Reaction))]
[JsonSerializable(typeof(SetAccountColorRequest))]
[JsonSerializable(typeof(UndoReply))]
[JsonSerializable(typeof(SendReply))]
[JsonSerializable(typeof(ComposeRequest))]
[JsonSerializable(typeof(SendRequest))]
[JsonSerializable(typeof(DraftSaveRequest))]
[JsonSerializable(typeof(DraftSaved))]
[JsonSerializable(typeof(UnfinishedAddresses))]
[JsonSerializable(typeof(DraftDeleteRequest))]
[JsonSerializable(typeof(DraftOpenRequest))]
[JsonSerializable(typeof(OpenedDraft))]
[JsonSerializable(typeof(DebugSendOkRequest))]
[JsonSerializable(typeof(SettingsRequest))]
[JsonSerializable(typeof(SaveAttachmentRequest))]
[JsonSerializable(typeof(SavePdfRequest))]
[JsonSerializable(typeof(PrintRequest))]
[JsonSerializable(typeof(RenderOpenRequest))]
[JsonSerializable(typeof(RenderResizeRequest))]
[JsonSerializable(typeof(RenderSetDarkRequest))]
[JsonSerializable(typeof(RenderHitRequest))]
[JsonSerializable(typeof(RenderImageRequest))]
[JsonSerializable(typeof(RenderSelectRequest))]
[JsonSerializable(typeof(RenderSelectionTextRequest))]
[JsonSerializable(typeof(RenderCloseRequest))]
[JsonSerializable(typeof(DebugSeedRequest))]
[JsonSerializable(typeof(DebugAuthErrorRequest))]
[JsonSerializable(typeof(DebugEventRequest))]
[JsonSerializable(typeof(DebugNewMailRequest))]
#if EnableTestHooks
[JsonSerializable(typeof(DebugReadElsewhereRequest))]
#endif
[JsonSerializable(typeof(OauthConfigRequest))]
[JsonSerializable(typeof(OauthConfigGetRequest))]
[JsonSerializable(typeof(GoogleSignInRequest))]
[JsonSerializable(typeof(PhotoRequest))]
[JsonSerializable(typeof(ContactsSearchRequest))]
[JsonSerializable(typeof(OauthConfigReply))]
[JsonSerializable(typeof(GoogleSignInReply))]
[JsonSerializable(typeof(PhotoReply))]
[JsonSerializable(typeof(List<ContactMatch>))]
[JsonSerializable(typeof(Account))]
[JsonSerializable(typeof(AccountsReply))]
[JsonSerializable(typeof(ListReply))]
[JsonSerializable(typeof(LabelsReply))]
[JsonSerializable(typeof(ThreadReply))]
[JsonSerializable(typeof(Draft))]
[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(RenderDoc))]
[JsonSerializable(typeof(SignaturesRequest))]
[JsonSerializable(typeof(SignaturesRefreshRequest))]
[JsonSerializable(typeof(SetSignatureTextRequest))]
[JsonSerializable(typeof(SignaturesReply))]
[JsonSerializable(typeof(RenderHeight))]
[JsonSerializable(typeof(RenderColors))]
[JsonSerializable(typeof(RenderHit))]
[JsonSerializable(typeof(RenderImage))]
[JsonSerializable(typeof(RenderAnimatedRequest))]
[JsonSerializable(typeof(RenderAnimationBytesRequest))]
[JsonSerializable(typeof(RenderAnimated))]
[JsonSerializable(typeof(RenderAnimationBytes))]
[JsonSerializable(typeof(RenderSelection))]
[JsonSerializable(typeof(RenderText))]
[JsonSerializable(typeof(CoreError))]
[JsonSerializable(typeof(CoreEvent))]
internal sealed partial class CoreJson : JsonSerializerContext;
