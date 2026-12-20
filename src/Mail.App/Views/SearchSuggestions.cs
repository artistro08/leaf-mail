using System.Globalization;
using System.Text.RegularExpressions;

namespace Mail.App.Views;

/// <summary>
/// One row of the suggestions under the search box: a keyword or a contact, and a line that says what it finds.
/// </summary>
/// <param name="Text">The keyword or the contact name, such as "from: Alex".</param>
/// <param name="Detail">The line under it, such as "Emails from Alex". Empty for a contact without a name.</param>
/// <param name="Insert">The whole text of the search box after the pick.</param>
/// <param name="Runs">True when the pick runs the search at once, as Enter does: a full keyword such as "is: Unread".</param>
public sealed partial record SearchSuggestion(string Text, string Detail, string Insert, bool Runs)
{
    /// <summary>Gives the text that a screen reader reads for the row.</summary>
    /// <returns>The text and the detail.</returns>
    public override string ToString() => Detail.Length == 0 ? Text : $"{Text}, {Detail}";
}

/// <summary>
/// Gives the suggestions of the search box for its text: Spark's tips while it is empty, the keys while a key is
/// typed, and the values after <c>in:</c>, <c>is:</c>, <c>has:</c> and <c>since:</c>. The contacts after
/// <c>from:</c>, <c>to:</c> and <c>cc:</c> come from the core; see <see cref="ContactQuery"/>.
/// </summary>
/// <remarks>The core reads the same keywords (<c>core/src/search.rs</c>). The dates use the local time.</remarks>
internal static partial class SearchSuggestions
{
    /// <summary>Gets Spark's tips, which show while the box is empty.</summary>
    internal static IReadOnlyList<SearchSuggestion> Tips { get; } = (SearchSuggestion[])
    [
        new("from: Alex", "Emails from Alex", "from: ", false),
        new("to: Max", "Emails sent to Max", "to: ", false),
        new("“lunch plans”", "Contains “lunch plans”", "\"", false),
        new("subject: asap", "Subject contains “asap”", "subject: ", false),
        new("has: Attachments", "With attachments", "has: Attachments", true),
        new("in: inbox", "In the Inbox", "in: inbox", true),
        new("in: sent", "In Sent folder", "in: sent", true),
        new("is: Unread", "Unread conversations", "is: Unread", true),
        new("cc: John", "Copies sent to John", "cc: ", false),
        new("since: 14 June 2022", "Emails since 14 June 2022", "since: ", false),
    ];

    // The views of in:, with the names in the sidebar.
    private static readonly (string Value, string Name)[] Views =
    [
        ("inbox", "Inbox"), ("sent", "Sent"), ("drafts", "Drafts"), ("snoozed", "Snoozed"), ("done", "Done"),
        ("spam", "Spam"), ("trash", "Trash"), ("pinned", "Pinned"),
    ];

    // The values of is:, in Spark's order of the brief.
    private static readonly (string Value, string Detail)[] States =
    [
        ("Unread", "Unread emails"), ("Read", "Read emails"), ("Pinned", "Pinned emails"),
    ];

    // The presets of since:, with Spark's names.
    private static readonly string[] Presets =
    [
        "Today", "Yesterday", "This Week", "Last Week", "This Month", "Last Month", "This Year", "Last Year",
        "Last Two Days", "Last Two Weeks",
    ];

    // The date forms that the core reads. The core reads years from 1970 only.
    private static readonly string[] DateForms =
    [
        "d MMMM yyyy", "d MMM yyyy", "MMMM d yyyy", "MMM d yyyy", "MMMM d, yyyy", "MMM d, yyyy", "d MMMM, yyyy",
        "d MMM, yyyy", "yyyy-MM-dd", "M/d/yyyy",
    ];

    /// <summary>
    /// Gives the suggestions for the text of the box.
    /// </summary>
    /// <param name="text">The text of the box.</param>
    /// <param name="labels">The user label names, for <c>in:</c>.</param>
    /// <returns>The suggestions in order. Each <see cref="SearchSuggestion.Insert"/> is the whole new text of the box.</returns>
    internal static IReadOnlyList<SearchSuggestion> For(string text, IReadOnlyList<string> labels)
    {
        if (text.Trim().Length == 0)
        {
            return Tips.Select(tip => tip with { Insert = text + tip.Insert }).ToList();
        }

        // A value after a key: the values that start with what was typed.
        Match value = ValueRegex().Match(text);
        if (value.Success)
        {
            string head  = text[..value.Groups["key"].Index];
            string typed = value.Groups["value"].Value;
            List<SearchSuggestion> values = [.. Values(value.Groups["key"].Value.ToLowerInvariant(), typed, labels)
                .Where(pair => pair.Value.StartsWith(typed, StringComparison.OrdinalIgnoreCase) || pair.Typed)
                .Select(pair => pair.Suggestion with { Insert = head + pair.Suggestion.Insert })];
            // A space in the value can start a new word, which can be a key.
            if (values.Count > 0 || !typed.Any(char.IsWhiteSpace))
            {
                return values;
            }
        }

        // The start of a key: the keys with Spark's suggestions.
        Match word = WordRegex().Match(text);
        if (!word.Success)
        {
            return Array.Empty<SearchSuggestion>();
        }

        string start = word.Groups["word"].Value.ToLowerInvariant();
        string front = text[..word.Groups["word"].Index];
        List<SearchSuggestion> keys = [];
        if ("has".StartsWith(start, StringComparison.Ordinal))
        {
            keys.Add(Full("has: Attachments", "Emails with attachments"));
        }

        if ("is".StartsWith(start, StringComparison.Ordinal))
        {
            keys.AddRange(States.Select(state => Full($"is: {state.Value}", state.Detail)));
        }

        if ("in".StartsWith(start, StringComparison.Ordinal))
        {
            keys.AddRange(Views.Select(view => Full($"in: {view.Value}", $"Emails in {view.Name}")));
        }

        if ("since".StartsWith(start, StringComparison.Ordinal))
        {
            keys.Add(Full("since: Last Week", "Email from last week"));
        }

        return keys.Select(key => key with { Insert = front + key.Insert }).ToList();
    }

    /// <summary>
    /// Finds a contact value at the end of the text: <c>from:</c>, <c>to:</c> or <c>cc:</c> and at least 1 letter.
    /// </summary>
    /// <param name="text">The text of the box.</param>
    /// <param name="head">The text up to the value, with the key, such as <c>"budget from: "</c>.</param>
    /// <param name="value">The typed value, for the contacts search.</param>
    /// <returns>True when the end of the text is a contact value.</returns>
    internal static bool ContactQuery(string text, out string head, out string value)
    {
        Match match = ContactRegex().Match(text);
        head  = match.Success ? $"{text[..match.Groups["key"].Index]}{match.Groups["key"].Value.ToLowerInvariant()}: " : "";
        value = match.Success ? match.Groups["value"].Value : "";
        return match.Success;
    }

    // A keyword with its value: it runs the search when picked.
    private static SearchSuggestion Full(string text, string detail) => new(text, detail, text, true);

    // The values of a key. Typed is true for a row that shows what was typed, such as a date.
    private static IEnumerable<(string Value, bool Typed, SearchSuggestion Suggestion)> Values(string key, string typed, IReadOnlyList<string> labels)
    {
        switch (key)
        {
            case "has":
                yield return ("Attachments", false, Full("has: Attachments", "Emails with attachments"));
                break;
            case "is":
                foreach ((string state, string detail) in States)
                {
                    yield return (state, false, Full($"is: {state}", detail));
                }

                break;
            case "in":
                foreach ((string view, string name) in Views)
                {
                    yield return (view, false, Full($"in: {view}", $"Emails in {name}"));
                }

                foreach (string label in labels)
                {
                    string quoted = label.Any(char.IsWhiteSpace) ? $"\"{label}\"" : label;
                    yield return (label, false, new SearchSuggestion($"in: {label}", $"Emails in {label}", $"in: {quoted}", true));
                }

                break;
            case "since":
                DateTime today = DateTime.Today;
                if (DateTime.TryParseExact(typed.Trim(), DateForms, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date) && date.Year >= 1970)
                {
                    yield return (typed, true, Full($"since: {typed.Trim()}", $"Emails since {Day(date)}"));
                }

                foreach (string preset in Presets)
                {
                    string detail = preset == "Last Week" ? "Email from last week" : $"Emails since {Day(Since(preset, today))}";
                    yield return (preset, false, Full($"since: {preset}", detail));
                }

                break;
        }
    }

    // The first day of a preset. The week starts on Monday, as in the core.
    private static DateTime Since(string preset, DateTime today)
    {
        DateTime monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        DateTime month  = new(today.Year, today.Month, 1);
        return preset switch
        {
            "Yesterday"      => today.AddDays(-1),
            "This Week"      => monday,
            "Last Week"      => monday.AddDays(-7),
            "This Month"     => month,
            "Last Month"     => month.AddMonths(-1),
            "This Year"      => new DateTime(today.Year, 1, 1),
            "Last Year"      => new DateTime(today.Year - 1, 1, 1),
            "Last Two Days"  => today.AddDays(-2),
            "Last Two Weeks" => today.AddDays(-14),
            _                => today,
        };
    }

    // A date the US way: June 14, 2022.
    private static string Day(DateTime date) => date.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"(?:^|\s)(?<key>has|in|is|since):\s?(?<value>[^:]*)$", RegexOptions.IgnoreCase)]
    private static partial Regex ValueRegex();

    [GeneratedRegex(@"(?:^|\s)(?<key>from|to|cc):\s?(?<value>\S+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ContactRegex();

    [GeneratedRegex(@"(?:^|\s)(?<word>[A-Za-z]{2,})$")]
    private static partial Regex WordRegex();
}
