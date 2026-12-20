namespace Mail.App.Views;

/// <summary>
/// Describes one mail view of the navigation pane: its core name, its title and its empty state.
/// </summary>
/// <param name="View">
/// The view name of the core: <c>smart</c>, <c>new_senders</c>, <c>pinned</c>, <c>snoozed</c>, <c>drafts</c>, <c>sent</c>,
/// <c>done</c>, <c>trash</c> or <c>spam</c>, or <see cref="NavItems.LabelPrefix"/> and a label name.
/// </param>
/// <param name="AutomationId">The AutomationId of the navigation item, such as <c>NavSmart</c>.</param>
/// <param name="Title">The title of the item and of the list.</param>
/// <param name="Glyph">The Segoe Fluent Icons glyph of the item.</param>
/// <param name="EmptyTitle">The large text of the empty list.</param>
/// <param name="EmptyText">The small text below it.</param>
internal sealed record NavItem(string View, string AutomationId, string Title, string Glyph, string EmptyTitle, string EmptyText);

/// <summary>
/// Holds the mail views in the order of the navigation pane.
/// </summary>
internal static class NavItems
{
    /// <summary>The view name of the Smart Inbox.</summary>
    public const string Smart = "smart";

    /// <summary>The view name of New Senders. It has no item in the pane: "New senders" of the Gatekeeper opens it.</summary>
    public const string NewSenders = "new_senders";

    /// <summary>The view name of Done.</summary>
    public const string Done = "done";

    /// <summary>The view name of Trash, which is read-only.</summary>
    public const string Trash = "trash";

    /// <summary>The view name of Spam. Its only action is Not spam.</summary>
    public const string Spam = "spam";

    /// <summary>The view name of Sent.</summary>
    public const string Sent = "sent";

    /// <summary>The view name of Drafts. Its rows open in the compose pane, not in the reader.</summary>
    public const string Drafts = "drafts";

    /// <summary>The start of the view name of a label view. The label name follows it.</summary>
    public const string LabelPrefix = "label:";

    /// <summary>
    /// The start of the tag of an account item. The account number follows it, or <c>all</c> for All accounts.
    /// </summary>
    public const string AccountPrefix = "account:";

    /// <summary>
    /// Gets the views of the pane from top to bottom.
    /// </summary>
    public static NavItem[] All { get; } =
    [
        new(Smart,      "NavSmart",      "Smart Inbox", "\uE715", "You're all done",  "Nothing left in your inbox. Enjoy the quiet."),
        new("pinned",   "NavPinned",     "Pinned",      "\uE718", "Nothing pinned",   "Pin a conversation to keep it at the top."),
        new("snoozed",  "NavSnoozed",    "Snoozed",     "\uE823", "Nothing snoozed",  "Snoozed mail comes back when you want it."),
        new(Drafts,     "NavDrafts",     "Drafts",      "\uE70B", "No drafts",        "Mail you start writing and don't send waits here."),
        new(Sent,       "NavSent",       "Sent",        "\uE724", "No sent mail",     "Mail that you send shows here."),
        new(Done,       "NavDone",       "Done",        "\uE73E", "Nothing done yet", "Mail that you mark as done shows here."),
        new(Spam,       "NavSpam",       "Spam",        "\uE733", "No spam",          "Mail that Gmail marks as spam shows here."),
        new(Trash,      "NavTrash",      "Trash",       "\uE74D", "Trash is empty",   "Mail that you delete stays here for 30 days."),
    ];

    private static readonly NavItem NewSendersItem = new(NewSenders, "", "New Senders", "\uE8FA", "No new senders", "Mail from people you have not heard from waits here.");

    /// <summary>
    /// Gets the view with the given name. A label view gets the name of its label as its title.
    /// </summary>
    /// <param name="view">The view name of the core, or <see cref="LabelPrefix"/> and a label name.</param>
    /// <returns>The view.</returns>
    public static NavItem For(string view) => LabelOf(view) is { } label
        ? new(view, "NavLabel_" + label, label, "\uE8EC", "No mail with this label", "Mail with this Gmail label shows here.")
        : view == NewSenders ? NewSendersItem
        : All.First(item => item.View == view);

    /// <summary>
    /// Gets the label name of a label view.
    /// </summary>
    /// <param name="view">The view name.</param>
    /// <returns>The label name, or null when the view is not a label view.</returns>
    public static string? LabelOf(string view) => view.StartsWith(LabelPrefix, StringComparison.Ordinal) ? view[LabelPrefix.Length..] : null;

    /// <summary>
    /// Gets the account of the tag of an account item.
    /// </summary>
    /// <param name="tag">The tag of a navigation item.</param>
    /// <param name="account">The account number, or null for All accounts.</param>
    /// <returns>True when the tag is the tag of an account item.</returns>
    public static bool IsAccount(string tag, out uint? account)
    {
        account = null;
        if (!tag.StartsWith(AccountPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        account = uint.TryParse(tag.AsSpan(AccountPrefix.Length), out uint number) ? number : null;
        return true;
    }
}
