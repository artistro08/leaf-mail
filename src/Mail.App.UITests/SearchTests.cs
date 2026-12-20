using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// Spark's search keywords in the search box, its tips and suggestions, and the rows of a keyword search.
/// </summary>
/// <remarks>
/// Row IDs come from the seeded mailbox. See <see cref="InboxTests"/>. Alice Park has thread 1 (rows 1 and 2).
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class SearchTests
{
    private AppDriver? _app;

    private AppDriver App => _app!;

    /// <summary>
    /// Starts the app on the seeded mailbox and waits for the list.
    /// </summary>
    [TestInitialize]
    public void StartApp()
    {
        _app = AppDriver.Start(seed: true);
        App.Find("Row_1_6");
    }

    /// <summary>
    /// Quits the app and deletes its data folder, also after a failed test.
    /// </summary>
    /// <returns>A task that completes when the cleanup is done.</returns>
    [TestCleanup]
    public async Task StopApp()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    /// <summary>
    /// A click in the empty box shows Spark's 10 tips, with "“lunch plans”" for Spark's example phrase. Screenshots
    /// in the light and the dark theme.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task TipsShowOnFocus()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            App.Find("Row_1_6");
            Mouse.Click(Edit().GetClickablePoint());

            AppDriver.WaitUntil(() => Count() == 10, AppDriver.DefaultTimeout, () => $"The box shows {Count()} suggestions.");
            AssertSuggestion(0, "from: Alex", "Emails from Alex");
            AssertSuggestion(2, "“lunch plans”", "Contains “lunch plans”");
            AssertSuggestion(9, "since: 14 June 2022", "Emails since 14 June 2022");
            App.Screenshot($"SearchTests-tips-{theme}.png");
        }
    }

    /// <summary>
    /// Picking the tip "from: Alex" puts "from: " in the box. The focus stays in the box and no search runs.
    /// </summary>
    [TestMethod]
    public void PickingTipInsertsKeyword()
    {
        Mouse.Click(Edit().GetClickablePoint());
        Mouse.Click(App.Find("SearchSuggestion_0").GetClickablePoint());

        AppDriver.WaitUntil(() => Text() == "from: ", AppDriver.DefaultTimeout, () => $"The box has '{Text()}'.");
        AppDriver.AssertHolds(() => Title() != "Search", TimeSpan.FromMilliseconds(800), () => "Picking a tip ran the search.");
        Assert.IsTrue(Edit().Properties.HasKeyboardFocus.Value, "The focus left the search box.");

        // The next keys type the value after the keyword.
        App.Type("al");
        AppDriver.WaitUntil(() => Text() == "from: al", AppDriver.DefaultTimeout, () => $"The box has '{Text()}'.");
    }

    /// <summary>
    /// The start of a key shows its full keywords with Spark's text. Picking "is: Unread" runs the search: every row
    /// is unread.
    /// </summary>
    [TestMethod]
    public void KeySuggestions()
    {
        Mouse.Click(Edit().GetClickablePoint());
        App.Type("ha");
        WaitSuggestion(0, "has: Attachments", "Emails with attachments");

        // The keys replace all the text.
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
        App.Type("is");
        WaitSuggestion(0, "is: Unread", "Unread emails");
        AssertSuggestion(1, "is: Read", "Read emails");
        AssertSuggestion(2, "is: Pinned", "Pinned emails");
        App.Screenshot("SearchTests-keys.png");

        Mouse.Click(App.Find("SearchSuggestion_0").GetClickablePoint());
        WaitTitle("Search");
        AppDriver.WaitUntil(() => Text() == "is: Unread", AppDriver.DefaultTimeout, () => $"The box has '{Text()}'.");
        AppDriver.WaitUntil(() => Rows().Count > 0 && Rows().All(name => name.StartsWith("Unread, ", StringComparison.Ordinal)),
            AppDriver.DefaultTimeout, () => $"The rows are {string.Join(" | ", Rows())}.");
    }

    /// <summary>
    /// After "from: " and a letter, the contacts that match show with their address. Picking one puts the address in
    /// the box.
    /// </summary>
    [TestMethod]
    public void ContactSuggestionsAfterFrom()
    {
        Mouse.Click(Edit().GetClickablePoint());
        App.Type("from: al");

        int alice = -1;
        AppDriver.WaitUntil(() => (alice = IndexOf("Alice Park")) >= 0, AppDriver.DefaultTimeout, () => "No suggestion is Alice Park.");
        AssertSuggestion(alice, "Alice Park", "alice@example.com");

        Mouse.Click(App.Find($"SearchSuggestion_{alice}").GetClickablePoint());
        AppDriver.WaitUntil(() => Text() == "from: alice@example.com", AppDriver.DefaultTimeout, () => $"The box has '{Text()}'.");
    }

    /// <summary>
    /// "in:" suggests the views and the user labels.
    /// </summary>
    [TestMethod]
    public void InSuggestsViewsAndLabels()
    {
        Mouse.Click(Edit().GetClickablePoint());
        App.Type("in:");

        int sent = -1;
        AppDriver.WaitUntil(() => (sent = IndexOf("in: sent")) >= 0, AppDriver.DefaultTimeout, () => $"The suggestions are {string.Join(" | ", Suggestions())}.");
        AssertSuggestion(sent, "in: sent", "Emails in Sent");
        Assert.IsTrue(IndexOf("in: Work/Clients") >= 0, $"No label. The suggestions are {string.Join(" | ", Suggestions())}.");
    }

    /// <summary>
    /// A keyword search with Enter lists only the rows of the keyword: Alice Park.
    /// </summary>
    [TestMethod]
    public void KeywordSearchFiltersList()
    {
        Mouse.Click(Edit().GetClickablePoint());
        App.Type("from: alice");
        App.Type(VirtualKeyShort.RETURN);

        WaitTitle("Search");
        App.WaitForGone("Row_1_6");
        AppDriver.WaitUntil(() => Rows().Count > 0 && Rows().All(name => name.Contains("Alice Park", StringComparison.Ordinal)),
            AppDriver.DefaultTimeout, () => $"The rows are {string.Join(" | ", Rows())}.");
    }

    /// <summary>
    /// A plain word still searches the subject, the sender and the snippet, as in v5.
    /// </summary>
    [TestMethod]
    public void PlainSearchStillWorks()
    {
        Mouse.Click(Edit().GetClickablePoint());
        App.Type("Contract");
        App.Type(VirtualKeyShort.RETURN);

        WaitTitle("Search");
        App.Find("Row_1_3");
        App.WaitForGone("Row_1_6");
    }

    /// <summary>
    /// Fix round 1: typed since: dates in Spark's tip form ("14 June 2022") and the US form ("June 14, 2022") give a
    /// row that reads the date the US way, and the pick runs the search. A preset reads its first day the US way.
    /// </summary>
    [TestMethod]
    public void SinceDatesReadTheUsWay()
    {
        foreach (string typed in (string[])["14 June 2022", "June 14, 2022"])
        {
            Mouse.Click(Edit().GetClickablePoint());
            App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
            App.Type($"since: {typed}");
            WaitSuggestion(0, $"since: {typed}", "Emails since June 14, 2022");
        }

        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
        App.Type("since: tod");
        string today = DateTime.Today.ToString("MMMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture);
        WaitSuggestion(0, "since: Today", $"Emails since {today}");

        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
        App.Type("since: 14 June 2022");
        WaitSuggestion(0, "since: 14 June 2022", "Emails since June 14, 2022");
        Mouse.Click(App.Find("SearchSuggestion_0").GetClickablePoint());
        WaitTitle("Search");
        App.Find("Row_1_6");
    }

    /// <summary>
    /// Esc with the suggestions open closes them, keeps the text, and keeps the focus in the box.
    /// </summary>
    [TestMethod]
    public void EscClosesSuggestionsFirst()
    {
        Mouse.Click(Edit().GetClickablePoint());
        App.Type("from: al");
        AppDriver.WaitUntil(() => Count() > 0, AppDriver.DefaultTimeout, () => "No suggestions.");

        App.Type(VirtualKeyShort.ESCAPE);

        AppDriver.WaitUntil(() => Count() == 0, AppDriver.DefaultTimeout, () => $"{Count()} suggestions still show.");
        Assert.AreEqual("from: al", Text());
        Assert.IsTrue(Edit().Properties.HasKeyboardFocus.Value, "The focus left the box.");
    }

    /// <summary>
    /// Esc with text and no suggestions clears the text and keeps the focus in the box. The next Esc leaves the
    /// box for the list.
    /// </summary>
    [TestMethod]
    public void EscClearsThenLeaves()
    {
        Mouse.Click(Edit().GetClickablePoint());
        App.Type("budget");
        App.Type(VirtualKeyShort.ENTER);
        WaitTitle("Search");

        // Enter can move the focus to the results, so the steps start in the box.
        Mouse.Click(Edit().GetClickablePoint());
        if (Count() > 0)
        {
            App.Type(VirtualKeyShort.ESCAPE);
            AppDriver.WaitUntil(() => Count() == 0, AppDriver.DefaultTimeout, () => "The suggestions stay.");
        }

        App.Type(VirtualKeyShort.ESCAPE);
        AppDriver.WaitUntil(() => Text() == "", AppDriver.DefaultTimeout, () => $"The box has '{Text()}'.");
        Assert.IsTrue(Edit().Properties.HasKeyboardFocus.Value, "The first Esc left the box.");

        App.Type(VirtualKeyShort.ESCAPE);
        AppDriver.WaitUntil(() => !Edit().Properties.HasKeyboardFocus.Value, AppDriver.DefaultTimeout, () => "The second Esc kept the focus in the box.");

        // The list before the search shows, with the focus in it.
        AppDriver.WaitUntil(() => Title() != "Search", AppDriver.DefaultTimeout, () => "The search did not leave.");
        WaitFocusIn("SmartInboxList");
    }

    /// <summary>
    /// In list mode a search from a thread page, then Esc to clear and Esc to leave, goes back to the thread page
    /// with the focus in its reader. The clicks are real clicks at the middle of the bounds: UI Automation gives the row
    /// no clickable point.
    /// </summary>
    [TestMethod]
    public void EscBackToThreadPageFocusesReader()
    {
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        App.Find("Row_1_6").Patterns.ScrollItem.Pattern.ScrollIntoView();
        App.WaitForSteadyBounds("Row_1_6");
        ClickCenter(App.Find("Row_1_6"));
        AppDriver.WaitUntil(() => App.TryFind("Page.Thread") is not null && App.TryFind("ReaderMessage_6") is not null, AppDriver.DefaultTimeout,
            () => "No thread page of Row_1_6.");

        ClickCenter(Edit());
        App.Type("budget");
        App.Type(VirtualKeyShort.ENTER);
        WaitTitle("Search");

        // Enter can move the focus to the results, so the steps start in the box.
        ClickCenter(Edit());
        App.Type(VirtualKeyShort.ESCAPE);
        if (Text() != "")
        {
            App.Type(VirtualKeyShort.ESCAPE);
        }

        AppDriver.WaitUntil(() => Text() == "", AppDriver.DefaultTimeout, () => $"The box has '{Text()}'.");
        App.Type(VirtualKeyShort.ESCAPE);
        App.Find("ReaderMessage_6");
        WaitFocusIn("Page.Thread");
    }

    /// <summary>
    /// On a list-mode thread page whose thread is gone, Esc in the empty box puts the focus on Back, as nothing
    /// loads and there is no conversation to take it.
    /// </summary>
    [TestMethod]
    public void EscOnFailedThreadPageFocusesBack()
    {
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        App.LaunchAgain("--toast", "action=open&account=1&thread=999999&id=999999");
        App.Find("Page.Thread");
        App.Find("ReaderError");

        ClickCenter(Edit());
        AppDriver.WaitUntil(() => Edit().Properties.HasKeyboardFocus.Value, AppDriver.DefaultTimeout, () => "The click did not focus the box.");
        if (Count() > 0)
        {
            App.Type(VirtualKeyShort.ESCAPE);
            AppDriver.WaitUntil(() => Count() == 0, AppDriver.DefaultTimeout, () => "The suggestions stay.");
        }

        App.Type(VirtualKeyShort.ESCAPE);
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "ReaderBack", AppDriver.DefaultTimeout,
            () => $"The focus is on '{App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault}', not on Back.");
    }

    // Clicks the middle of the bounds of the element with a real mouse.
    private static void ClickCenter(AutomationElement element)
    {
        System.Drawing.Rectangle bounds = element.BoundingRectangle;
        Mouse.Click(new System.Drawing.Point(bounds.Left + (bounds.Width / 2), bounds.Top + (bounds.Height / 2)));
    }

    // Waits until the keyboard focus is inside the element with the AutomationId.
    private void WaitFocusIn(string containerId)
    {
        AppDriver.WaitUntil(() => App.Automation.FocusedElement() is { } focused && IsInside(focused, App.Find(containerId)), AppDriver.DefaultTimeout,
            () => $"The focus is on '{App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault}', not in {containerId}.");
    }

    // True when the element is the container or inside it.
    private bool IsInside(AutomationElement element, AutomationElement container)
    {
        for (AutomationElement? at = element; at is not null; at = App.Automation.TreeWalkerFactory.GetControlViewWalker().GetParent(at))
        {
            if (at.Equals(container))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Two quick Esc presses after "from: a" drop the contact lookup, so no suggestion list opens again.
    /// </summary>
    [TestMethod]
    public void EscCancelsContactLookup()
    {
        Mouse.Click(Edit().GetClickablePoint());
        App.Type("from: a");
        App.Type(VirtualKeyShort.ESCAPE);
        App.Type(VirtualKeyShort.ESCAPE);
        AppDriver.AssertHolds(() => Count() == 0, TimeSpan.FromSeconds(1), () => $"A suggestion list opened again: text '{Text()}', focus in box {Edit().Properties.HasKeyboardFocus.Value}, first '{App.TryFind("SearchSuggestion_0")?.Name}', title '{Title()}'.");
    }

    private AutomationElement Edit()
    {
        AutomationElement box = App.Find("Main.Search");
        return box.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)) ?? box;
    }

    private string Text() => Edit().Patterns.Value.Pattern.Value.Value;

    private string Title() => App.TryFind("TopBar.Title")?.Name ?? "";

    private void WaitTitle(string title) =>
        AppDriver.WaitUntil(() => Title() == title, AppDriver.DefaultTimeout, () => $"The title is '{Title()}'.");

    // The number of suggestions: the rows SearchSuggestion_0, _1, ... that show.
    private int Count()
    {
        int n = 0;
        while (App.TryFind($"SearchSuggestion_{n}") is not null)
        {
            n++;
        }

        return n;
    }

    // The text and the detail of each suggestion, as "text / detail".
    private List<string> Suggestions() =>
        [.. Enumerable.Range(0, Count()).Select(i => string.Join(" / ", Lines(i)))];

    private int IndexOf(string text) => Suggestions().FindIndex(line => line.StartsWith(text + " / ", StringComparison.Ordinal) || line == text);

    // The texts of a suggestion, or none when it is gone: the list can shrink between the count and the read as the
    // suggestions of the next letter come.
    private List<string> Lines(int index) =>
        [.. App.TryFind($"SearchSuggestion_{index}")?.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(text => text.Name) ?? []];

    private void AssertSuggestion(int index, string text, string detail) =>
        CollectionAssert.AreEqual(new[] { text, detail }, Lines(index), $"Suggestion {index}: {string.Join(" / ", Lines(index))}.");

    private void WaitSuggestion(int index, string text, string detail) =>
        AppDriver.WaitUntil(() => App.TryFind($"SearchSuggestion_{index}") is not null && Lines(index).SequenceEqual([text, detail]),
            AppDriver.DefaultTimeout, () => $"The suggestions are {string.Join(" | ", Suggestions())}.");

    // The names of the rows of the list: "Unread, " for an unread row, then the sender, the subject and the time.
    private List<string> Rows() =>
        [.. App.Find("SmartInboxList").FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem))
            .Where(item => (item.Properties.AutomationId.ValueOrDefault ?? "").StartsWith("Row_", StringComparison.Ordinal))
            .Select(item => item.Properties.Name.ValueOrDefault ?? "")];
}
