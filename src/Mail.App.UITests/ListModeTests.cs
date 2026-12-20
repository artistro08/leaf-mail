using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// List mode: the list fills the island, and a conversation opens as its own page.
/// </summary>
/// <remarks>
/// Row IDs come from the seeded mailbox. See <see cref="InboxTests"/>. Carol (Row_1_6) is the oldest row of the
/// timeline, under Dave (Row_1_7).
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class ListModeTests
{
    private static readonly string[] ThreadActions =
        ["TopBar.Reply", "TopBar.ReplyAll", "TopBar.Forward", "TopBar.Done", "TopBar.Pin", "TopBar.Snooze", "TopBar.Trash", "TopBar.More"];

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
    /// Toggle view of the command bar switches to list mode. Settings then shows List, also after its reload.
    /// </summary>
    [TestMethod]
    public void CommandBarToggleThenSettingsShowsList()
    {
        App.EnsureForeground();
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_K);
        App.Find("CommandBar.Input").AsTextBox().Text = "toggle view";
        App.Find("Command_ToggleView");
        App.Type(VirtualKeyShort.RETURN);
        App.WaitForGone("Main.ReaderColumn");

        App.Navigate("NavSettings");
        AutomationElement box = App.Find("Settings.ViewMode");
        AppDriver.WaitUntil(() => box.IsEnabled && box.AsComboBox().SelectedItem?.Text == "List", AppDriver.DefaultTimeout,
            () => $"Settings shows '{box.AsComboBox().SelectedItem?.Text}', not List.");
    }

    /// <summary>
    /// List in the Mail view setting hides the reader column, so the list fills the island, and a row opens as a Thread
    /// page. The choice stays after a restart, and Split switches back.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ViewModeSettingSwitchesAndPersists()
    {
        App.Find("Main.ReaderColumn");

        SwitchToListMode();
        Rectangle island = App.Find("Main.Island").BoundingRectangle;
        Rectangle list   = App.Find("SmartInboxList").BoundingRectangle;
        Assert.IsTrue(list.Width > island.Width * 0.8, $"The list does not fill the island. List {list}, island {island}.");
        OpenPage("Row_1_6");
        App.GoBack();
        App.WaitForGone("Page.Thread");

        // Until the row shows, the split view never shows.
        _app = await App.RestartAsync();
        AppDriver.WaitUntil(() =>
        {
            Assert.IsNull(App.TryFind("Main.ReaderColumn"), "The split view showed at the start.");
            return App.TryFind("Row_1_6") is not null;
        }, AppDriver.DefaultTimeout, () => "The list did not show.");
        Assert.IsNull(App.TryFind("Main.ReaderColumn"), "The restart showed the split view.");
        OpenPage("Row_1_6");
        App.GoBack();
        App.WaitForGone("Page.Thread");

        App.Navigate("NavSettings");
        AppDriver.WaitUntil(() => App.TryFind("Settings.ViewMode")?.AsComboBox().SelectedItem?.Text == "List", AppDriver.DefaultTimeout,
            () => "After the restart Settings does not show List.");
        App.GoBack();
        App.SetViewMode("Split");
        App.Find("Main.ReaderColumn");
    }

    /// <summary>
    /// A click on a row opens its conversation as its own page: the list goes, and the top bar shows the subject and the
    /// address of the account. Back shows the list again at the same place, with the row selected and
    /// focused.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ListModeOpensThreadAsPage()
    {
        // Extra mail makes the list scroll, so its place can be checked.
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--seed-extra", "40"]);
        App.Find("Card_priority");
        SwitchToListMode();

        // Carol is the oldest row of the timeline, so she shows at the end of the list.
        AutomationElement list = App.Find("SmartInboxList");
        list.Patterns.Scroll.Pattern.SetScrollPercent(-1, 100);
        App.Find("Row_1_6").Patterns.ScrollItem.Pattern.ScrollIntoView();
        App.WaitForSteadyBounds("Row_1_6");
        Assert.IsTrue(list.Patterns.Scroll.Pattern.VerticalScrollPercent.Value > 0, "The list did not scroll.");
        int rowTop    = App.Find("Row_1_6").BoundingRectangle.Top;
        int rowHeight = App.Find("Row_1_6").BoundingRectangle.Height;

        ClickRow("Row_1_6");
        App.Find("Page.Thread");
        App.WaitForGone("SmartInboxList");
        const string subject = "Trip photos";
        AppDriver.WaitUntil(() => App.TryFind("ReaderSubject")?.Name == subject, AppDriver.DefaultTimeout,
            () => $"The subject is '{App.TryFind("ReaderSubject")?.Name}', not '{subject}'.");
        Assert.AreEqual("me@example.com", App.Find("ReaderAccount").Name);
        App.GoBack();
        App.WaitForGone("Page.Thread");
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == "Smart Inbox", AppDriver.DefaultTimeout,
            () => $"The title is '{App.TryFind("TopBar.Title")?.Name}'.");
        AutomationElement row = App.Find("Row_1_6");
        AppDriver.WaitUntil(() => row.Patterns.SelectionItem.Pattern.IsSelected.Value, AppDriver.DefaultTimeout, () => "The opened row is not selected.");
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "Row_1_6", AppDriver.DefaultTimeout,
            () => $"The focus is on '{App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault}'.");
        AppDriver.WaitUntil(() => Math.Abs(App.Find("Row_1_6").BoundingRectangle.Top - rowTop) <= rowHeight, AppDriver.DefaultTimeout,
            () => $"The row was at {rowTop} and is at {App.Find("Row_1_6").BoundingRectangle.Top}.");
    }

    /// <summary>
    /// Reply on the thread page opens the docked compose pane over the page. Discard of the changed reply asks first,
    /// and Send closes the dock and shows the send toast over the page.
    /// </summary>
    [TestMethod]
    public void ReplyWorksOnThreadPage()
    {
        SwitchToListMode();
        OpenPage("Row_1_6");

        App.Find("ReaderReply").AsButton().Invoke();
        App.Find("ComposeDock");
        AppDriver.WaitUntil(() => App.TryFind("ComposeTo")?.AsTextBox().Text == "carol@example.com", AppDriver.DefaultTimeout,
            () => $"To is '{App.TryFind("ComposeTo")?.AsTextBox().Text}'.");
        App.Find("Page.Thread");

        App.SetBodyText("See you soon.");
        App.Find("DiscardButton").AsButton().Invoke();
        DialogButton("DiscardDialog", "Discard").Invoke();
        App.WaitForGone("ComposeDock");
        App.Find("ReaderReply");

        App.Find("ReaderReply").AsButton().Invoke();
        AppDriver.WaitUntil(() => App.TryFind("ComposeTo")?.AsTextBox().Text == "carol@example.com", AppDriver.DefaultTimeout,
            () => $"To is '{App.TryFind("ComposeTo")?.AsTextBox().Text}'.");
        App.SetBodyText("See you soon.");
        App.Find("SendButton").AsButton().Invoke();
        App.WaitForGone("ComposeDock");
        App.Find("UndoToast");
        App.Find("Page.Thread");
    }

    /// <summary>
    /// With no thread page, the top bar shows no thread actions. On a thread page it shows them, and New message stays
    /// in the title bar. Back hides the thread actions again.
    /// </summary>
    [TestMethod]
    public void TopBarShowsThreadActionsOnThreadPage()
    {
        SwitchToListMode();
        App.Find("TopBar.Compose");
        Assert.IsNull(App.TryFind("TopBar.Reply"), "Reply shows with no thread page.");

        OpenPage("Row_1_6");
        foreach (string id in ThreadActions)
        {
            App.Find(id);
        }

        App.Find("TopBar.Compose");

        App.GoBack();
        App.WaitForGone("TopBar.Reply");
        App.Find("TopBar.Compose");
    }

    /// <summary>
    /// Back from a thread page keeps the dock and its draft, and asks nothing.
    /// </summary>
    [TestMethod]
    public void BackKeepsDock()
    {
        SwitchToListMode();
        OpenPage("Row_1_6");
        App.Find("ReaderReply").AsButton().Invoke();
        App.SetBodyText("Draft");

        // The focus is in the draft, where Alt+Left stays with the text, so the back button of the mouse goes back.
        Rectangle page = App.Find("Page.Thread").BoundingRectangle;
        Mouse.Click(new Point(page.X + (page.Width / 2), page.Y + (page.Height / 3)), MouseButton.XButton1);
        App.WaitForGone("Page.Thread");
        App.Find("Row_1_6");
        Assert.IsNull(App.TryFind("DiscardDialog"), "Back asked about the draft.");
        Assert.AreEqual("Draft", App.BodyText());
    }

    /// <summary>
    /// J on a thread page opens the next thread and keeps the dock and its draft, with no question.
    /// </summary>
    [TestMethod]
    public void StepKeepsDock()
    {
        SwitchToListMode();
        OpenPage("Row_1_7");
        App.Find("ReaderReply").AsButton().Invoke();
        App.SetBodyText("Draft");

        App.Find("TopBar.Done").Focus();
        App.Type(VirtualKeyShort.KEY_J);
        WaitPage("Row_1_6");
        Assert.IsNull(App.TryFind("DiscardDialog"), "J asked about the draft.");
        Assert.AreEqual("Draft", App.BodyText());
        Assert.AreEqual("Re: Quarterly report", App.Find("ComposeSubject").AsTextBox().Text);
    }

    /// <summary>
    /// A thread page of a thread that is gone, such as from an old notification, shows the error in the reader. It
    /// does not take the undo toast, so the Undo of a trash stays while its time lasts. Back leaves the page, and
    /// Forward shows the error again.
    /// </summary>
    [TestMethod]
    public void GoneThreadKeepsUndo()
    {
        SwitchToListMode();
        OpenPage("Row_1_6");
        App.Find("TopBar.Trash").AsButton().Invoke();
        string trashed = App.WaitForText("UndoToast");

        App.LaunchAgain("--toast", "action=open&account=1&thread=999999&id=999999");
        AppDriver.WaitUntil(() => ReaderError() == "This conversation is gone.", AppDriver.DefaultTimeout, () => $"The reader error is '{ReaderError()}'.");
        App.Find("Page.Thread");
        Assert.IsNull(App.TryFind("ReaderSubject"), "The gone thread shows an empty subject header.");
        if (App.TryFind("UndoToast") is { } toast)
        {
            Assert.AreEqual(trashed, toast.Name, "The error took the undo toast.");
            App.Find("UndoButton");
        }

        App.GoBack();
        App.WaitForGone("Page.Thread");
        App.Find("SmartInboxList").Focus();
        App.TypeSimultaneously(VirtualKeyShort.ALT, VirtualKeyShort.RIGHT);
        AppDriver.WaitUntil(() => ReaderError() == "This conversation is gone.", AppDriver.DefaultTimeout, () => $"The reader error is '{ReaderError()}'.");
    }

    /// <summary>
    /// A real mouse click on Delete of the top bar of a thread page moves the thread to the trash. The button is
    /// named "Delete".
    /// </summary>
    [TestMethod]
    public void TopBarDeleteWithRealMouse()
    {
        SwitchToListMode();
        OpenPage("Row_1_6");

        AutomationElement delete = App.Find("TopBar.Trash");
        Assert.AreEqual("Delete", delete.Name);
        Rectangle box = delete.BoundingRectangle;
        App.Click(new Point(box.X + (box.Width / 2), box.Y + (box.Height / 2)));

        Assert.AreEqual("Moved to trash", App.WaitForText("UndoToast"));
        App.GoBack();
        App.WaitForGone("Page.Thread");
        App.WaitForGone("Row_1_6");
    }

    /// <summary>
    /// Delete on a thread page opens the thread of the row under it in place. Back shows the
    /// list without the deleted thread, with that row selected.
    /// </summary>
    [TestMethod]
    public void DeleteOnThreadPageOpensNextThread() => RemoveOnPageOpensNextThread(VirtualKeyShort.DELETE);

    /// <summary>
    /// Done (E) on a thread page opens the next thread in place, as Delete does.
    /// </summary>
    [TestMethod]
    public void DoneOnThreadPageOpensNextThread() => RemoveOnPageOpensNextThread(VirtualKeyShort.KEY_E);

    /// <summary>
    /// Delete on the thread page of the last row opens the row above it. On a bundle page with
    /// one row left, the page goes back to the list. The Notifications page has two rows; a bundle row with one thread
    /// opens that thread, not its page.
    /// </summary>
    [TestMethod]
    public void DeleteLastRowGoesBack()
    {
        SwitchToListMode();
        List<string> rows = ThreadRows();
        string last       = rows[^1];
        OpenPage(last);
        App.Type(VirtualKeyShort.DELETE);
        WaitPage(rows[^2]);
        Assert.AreEqual("Moved to trash", App.WaitForText("UndoToast"));

        App.GoBack();
        App.WaitForGone("Page.Thread");
        // The bundle row is the last row now (bundles sit after the threads of their date group), at the bottom where
        // the undo toast covers it, so the click waits for the toast to go.
        App.WaitForGone("UndoToast");
        ClickRow("Bundle_notifications");
        App.Find("Page.Bundle_notifications");
        List<string> bundle = [.. App.Find("Page.Bundle_notifications").FindAllDescendants()
            .Select(element => element.Properties.AutomationId.ValueOrDefault ?? "")
            .Where(id => id.StartsWith("Row_", StringComparison.Ordinal))];
        Assert.AreEqual(2, bundle.Count, $"The notifications page lists {string.Join(", ", bundle)}.");
        OpenPage(bundle[1]);
        App.Type(VirtualKeyShort.DELETE);
        WaitPage(bundle[0]);
        App.Type(VirtualKeyShort.DELETE);
        App.WaitForGone("Page.Thread");
        App.Find("Page.Bundle_notifications");
        App.WaitForGone(bundle[0]);
    }

    /// <summary>
    /// A thread page from a notification did not come from a list, so Delete goes back to the Smart Inbox, as in
    /// v4.
    /// </summary>
    [TestMethod]
    public void NotificationPageDeleteGoesBack()
    {
        SwitchToListMode();
        App.LaunchAgain("--toast", "action=open&account=1&thread=103&id=6");
        WaitPage("Row_1_6");

        App.Type(VirtualKeyShort.DELETE);
        App.WaitForGone("Page.Thread");
        App.Find("SmartInboxList");
        App.WaitForGone("Row_1_6");
        Assert.AreEqual("Moved to trash", App.WaitForText("UndoToast"));
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == "Smart Inbox", AppDriver.DefaultTimeout,
            () => $"The title is '{App.TryFind("TopBar.Title")?.Name}'.");
    }

    /// <summary>
    /// A notification opens its message also while another message is open, as in Spark: the page of
    /// another thread gives way to the thread of the notification. In list mode and in the split view.
    /// </summary>
    /// <param name="list">True for list mode.</param>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void NotificationOpensOverOpenMessage(bool list)
    {
        if (list)
        {
            SwitchToListMode();
            OpenPage("Row_1_7");
        }
        else
        {
            App.Find("Row_1_7").Patterns.SelectionItem.Pattern.Select();
            App.Find("ReaderMessage_7");
        }

        App.LaunchAgain("--toast", "action=open&account=1&thread=103&id=6");

        WaitPage("Row_1_6");
        Assert.IsNull(App.TryFind("ReaderMessage_7"), "The message that was open still shows.");
    }

    /// <summary>
    /// A notification for the thread whose page shows keeps that page and loads it again. It adds
    /// no page to the history, so one Back goes to the Smart Inbox, and the message of the notification shows.
    /// </summary>
    [TestMethod]
    public void NotificationForOpenThreadKeepsPage()
    {
        SwitchToListMode();
        OpenPage("Row_1_6");

        App.LaunchAgain("--toast", "action=open&account=1&thread=103&id=6");
        AssertPageStays("Row_1_6", TimeSpan.FromSeconds(1));
        App.GoBack();
        App.WaitForGone("Page.Thread");
        App.Find("SmartInboxList");
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == "Smart Inbox", AppDriver.DefaultTimeout,
            () => $"One Back did not reach the Smart Inbox: the title is '{App.TryFind("TopBar.Title")?.Name}'.");
    }

    /// <summary>
    /// On a thread page, Down scrolls the email and does not change the page.
    /// </summary>
    [TestMethod]
    public void ArrowKeysScrollThreadPage()
    {
        App.ResizeWindow(1100, 600);
        SwitchToListMode();
        OpenPage("Row_1_6");
        var scroll = App.Find("ReaderScroller").Patterns.Scroll.Pattern;
        AppDriver.WaitUntil(() => scroll.VerticallyScrollable.Value, AppDriver.DefaultTimeout, () => "The thread does not scroll, so the test shows nothing.");
        scroll.SetScrollPercent(-1, 0);
        AppDriver.WaitUntil(() => scroll.VerticalScrollPercent.Value <= 0.5, AppDriver.DefaultTimeout, () => "The reader did not scroll to its top.");

        for (int i = 0; i < 4; i++)
        {
            App.Type(VirtualKeyShort.DOWN);
        }

        AppDriver.WaitUntil(() => scroll.VerticalScrollPercent.Value > 0.5, AppDriver.DefaultTimeout,
            () => $"Down did not scroll the reader. The focus status is '{App.FocusStatus()}'.");
        WaitPage("Row_1_6");
        Assert.IsNull(App.TryFind("SmartInboxList"), "Down left the thread page.");
    }

    /// <summary>
    /// On a thread page, Down on a focused sidebar item moves the sidebar focus. The reader does not scroll.
    /// </summary>
    [TestMethod]
    public void ArrowKeysOnSidebarStayWithSidebarOnThreadPage()
    {
        App.ResizeWindow(1100, 600);
        SwitchToListMode();
        OpenPage("Row_1_6");
        var scroll = App.Find("ReaderScroller").Patterns.Scroll.Pattern;
        AppDriver.WaitUntil(() => scroll.VerticallyScrollable.Value, AppDriver.DefaultTimeout, () => "The thread does not scroll, so the test shows nothing.");
        scroll.SetScrollPercent(-1, 0);
        AppDriver.WaitUntil(() => scroll.VerticalScrollPercent.Value <= 0.5, AppDriver.DefaultTimeout, () => "The reader did not scroll to its top.");

        App.FindNav("NavPinned").Focus();
        AppDriver.WaitUntil(() => FocusedId() == "NavPinned", AppDriver.DefaultTimeout, () => $"The focus is on '{FocusedId()}'.");
        App.Type(VirtualKeyShort.DOWN);
        AppDriver.WaitUntil(() => FocusedId() == "NavSnoozed", AppDriver.DefaultTimeout, () => $"Down moved the focus to '{FocusedId()}', not NavSnoozed.");
        AppDriver.AssertHolds(() => scroll.VerticalScrollPercent.Value <= 0.5, TimeSpan.FromMilliseconds(400),
            () => $"Down on the sidebar scrolled the reader to {scroll.VerticalScrollPercent.Value} %.");
        WaitPage("Row_1_6");
    }

    /// <summary>
    /// Right on a thread page opens the next email of the list and Left the previous one. On the last row Right
    /// changes nothing.
    /// </summary>
    [TestMethod]
    public void RightOpensNextInSameList()
    {
        SwitchToListMode();
        List<string> rows = ThreadRows();
        OpenPage(rows[0]);
        App.Find("TopBar.Done").Focus();

        App.Type(VirtualKeyShort.RIGHT);
        WaitPage(rows[1]);
        App.Type(VirtualKeyShort.LEFT);
        WaitPage(rows[0]);

        App.GoBack();
        App.WaitForGone("Page.Thread");
        OpenPage(rows[^1]);
        App.Find("TopBar.Done").Focus();
        App.Type(VirtualKeyShort.RIGHT);
        AssertPageStays(rows[^1], TimeSpan.FromMilliseconds(600));
    }

    /// <summary>
    /// With the focus in the nav pane, Right and Left on a thread page stay with the pane and open no other email.
    /// </summary>
    [TestMethod]
    public void ArrowsInNavPaneStayThere()
    {
        SwitchToListMode();
        List<string> rows = ThreadRows();
        OpenPage(rows[1]);
        App.Find("NavSmart").Focus();
        AppDriver.WaitUntil(() => App.Find("NavSmart").Properties.HasKeyboardFocus.Value, AppDriver.DefaultTimeout, () => "The nav item has no focus.");

        App.Type(VirtualKeyShort.RIGHT);
        App.Type(VirtualKeyShort.LEFT);
        AssertPageStays(rows[1], TimeSpan.FromMilliseconds(600));
        Assert.IsNull(App.TryFind("ReaderMessage_" + rows[0][(rows[0].LastIndexOf('_') + 1)..]), "Left opened the previous email.");
        Assert.IsNull(App.TryFind("ReaderMessage_" + rows[2][(rows[2].LastIndexOf('_') + 1)..]), "Right opened the next email.");
    }

    /// <summary>
    /// On a bundle page Right and Left stay in the bundle: from its last row Right changes nothing.
    /// </summary>
    [TestMethod]
    public void ArrowsStayInBundlePage()
    {
        SwitchToListMode();
        ClickRow("Bundle_notifications");
        List<string> rows = PageRows("Page.Bundle_notifications");
        Assert.IsTrue(rows.Count >= 2, $"The notifications page lists {string.Join(", ", rows)}.");
        OpenPage(rows[0]);
        App.Find("TopBar.Done").Focus();
        App.Type(VirtualKeyShort.RIGHT);
        WaitPage(rows[1]);

        App.GoBack();
        App.Find("Page.Bundle_notifications");
        OpenPage(rows[^1]);
        App.Find("TopBar.Done").Focus();
        App.Type(VirtualKeyShort.RIGHT);
        AssertPageStays(rows[^1], TimeSpan.FromMilliseconds(600));
    }

    /// <summary>
    /// On a thread page opened from search results Right and Left stay in the results.
    /// </summary>
    [TestMethod]
    public void ArrowsStayInSearchResults()
    {
        SwitchToListMode();
        AutomationElement box  = App.Find("Main.Search");
        AutomationElement edit = box.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)) ?? box;
        Mouse.Click(edit.GetClickablePoint());
        App.Type("Re:");
        App.Type(VirtualKeyShort.ENTER);
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == "Search", AppDriver.DefaultTimeout, () => "The search did not run.");
        AppDriver.WaitForSteady(() => string.Join(",", ThreadRows()), "The search rows");
        List<string> rows = ThreadRows();
        Assert.IsTrue(rows.Count >= 2, $"The search lists {string.Join(", ", rows)}.");
        OpenPage(rows[0]);
        App.Find("TopBar.Done").Focus();
        App.Type(VirtualKeyShort.RIGHT);
        WaitPage(rows[1]);

        App.GoBack();
        App.WaitForGone("Page.Thread");
        OpenPage(rows[^1]);
        App.Find("TopBar.Done").Focus();
        App.Type(VirtualKeyShort.RIGHT);
        AssertPageStays(rows[^1], TimeSpan.FromMilliseconds(600));
    }

    // The thread rows of a bundle page, from top to bottom.
    private List<string> PageRows(string pageId) =>
        [.. App.Find(pageId).FindAllDescendants()
            .Select(element => element.Properties.AutomationId.ValueOrDefault ?? "")
            .Where(id => id.StartsWith("Row_", StringComparison.Ordinal))];

    /// <summary>
    /// Right on the page of the row just above a bundle row opens the next thread row in one press.
    /// </summary>
    [TestMethod]
    public void ArrowsSkipBundleRows()
    {
        SwitchToListMode();
        List<string> rows = AllRows();
        int bundle = rows.FindIndex(id => id.StartsWith("Bundle_", StringComparison.Ordinal));
        Assert.IsTrue(bundle > 0, "The seed has no bundle row under a thread row.");
        string above = rows[bundle - 1];
        string next  = rows.Skip(bundle + 1).First(id => id.StartsWith("Row_", StringComparison.Ordinal));
        OpenPage(above);
        App.Find("TopBar.Done").Focus();

        App.Type(VirtualKeyShort.RIGHT);
        WaitPage(next);
    }

    // The rows of the list from top to bottom: thread rows and bundle rows.
    private List<string> AllRows() =>
        [.. App.Find("SmartInboxList").FindAllDescendants()
            .Select(element => element.Properties.AutomationId.ValueOrDefault ?? "")
            .Where(id => id.StartsWith("Row_", StringComparison.Ordinal) || (id.StartsWith("Bundle_", StringComparison.Ordinal) && !id.Contains("Chip", StringComparison.Ordinal)))
            .Distinct()];

    private string FocusedId() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault ?? "";

    // Removes the thread of the second row from its page with a key, then checks the page of the third row, Back, the
    // list, and that only one thread left the list.
    private void RemoveOnPageOpensNextThread(VirtualKeyShort key)
    {
        SwitchToListMode();
        List<string> rows = ThreadRows();
        string next       = App.Find(rows[2]).Name;
        OpenPage(rows[1]);

        App.Type(key);
        WaitPage(rows[2]);
        string subject = App.WaitForText("ReaderSubject");
        StringAssert.Contains(next, subject, $"The page shows '{subject}', not the row '{next}'.");
        Assert.AreEqual(key == VirtualKeyShort.DELETE ? "Moved to trash" : "Marked as done", App.WaitForText("UndoToast"));

        App.GoBack();
        App.WaitForGone("Page.Thread");
        App.WaitForGone(rows[1]);
        AppDriver.WaitUntil(() => App.TryFind(rows[2])?.Patterns.SelectionItem.Pattern.IsSelected.Value == true, AppDriver.DefaultTimeout,
            () => $"{rows[2]} is not selected.");
        CollectionAssert.AreEqual(rows.Where(id => id != rows[1]).ToList(), ThreadRows(), "Another thread left the list too.");
    }

    // The thread rows of the list from top to bottom, without bundle rows.
    private List<string> ThreadRows() =>
        [.. App.Find("SmartInboxList").FindAllDescendants()
            .Select(element => element.Properties.AutomationId.ValueOrDefault ?? "")
            .Where(id => id.StartsWith("Row_", StringComparison.Ordinal))];

    // The text of the error bar of the reader, or null.
    private string? ReaderError() =>
        App.TryFind("ReaderError")?.FindFirstDescendant(cf => cf.ByAutomationId("Message"))?.Name;

    /// <summary>
    /// In the split view the subject of the reader starts on the edge of the message cards, as the list title starts on
    /// the edge of the rows, and the avatars and the text of the messages start 8 into the cards.
    /// </summary>
    [TestMethod]
    public void SplitReaderLinesUpWithSubject()
    {
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.Find("MailText_6");
        App.WaitForSteadyBounds("MailText_6");
        (double scale, int subject, int card, int avatar, int text) = DpiAware(() => (App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0,
            App.Find("ReaderSubject").BoundingRectangle.Left, App.Find("MessageCard_6").BoundingRectangle.Left,
            App.Find("MessageAvatar_6").BoundingRectangle.Left, App.Find("MailText_6").BoundingRectangle.Left));
        Assert.AreEqual(card, subject, 1.5, $"Split: the subject starts at {subject}, the card at {card}.");
        Assert.AreEqual(card + (20 * scale), avatar, 1.5, $"Split: the avatar starts at {avatar}, the card at {card}.");
        Assert.AreEqual(avatar, text, 1, $"Split: the mail text starts at {text}, the avatar at {avatar}.");
    }

    /// <summary>
    /// A thread page shows the subject at the top of the reader, and its messages line up with it: the avatars and the
    /// text of the messages start on the edge of the subject. In the light and the dark theme.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ThreadPageLinesUpWithSubject()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            App.Find("Row_1_6");
            SwitchToListMode();
            OpenPage("Row_1_6");

            // The avatars and the text of the messages start 20 into the cards, on the one left edge, and the
            // subject starts 8 after Back. In physical pixels, so no bound is rounded alone.
            App.WaitForSteadyBounds("MailText_6");
            (double scale, int subject, int message, int avatar, int text, string collapsed, int back) = DpiAware(() =>
            {
                AutomationElement page = App.Find("Page.Thread");
                string others = string.Join(", ", page.FindAllDescendants()
                    .Where(element => (element.Properties.AutomationId.ValueOrDefault ?? "").StartsWith("MessageAvatar_", StringComparison.Ordinal))
                    .Select(element => $"{element.Properties.AutomationId.Value}={element.BoundingRectangle.Left}"));
                return (App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0, App.Find("ReaderSubject").BoundingRectangle.Left,
                    App.Find("ReaderMessage_6").BoundingRectangle.Left, App.Find("MessageAvatar_6").BoundingRectangle.Left,
                    App.Find("MailText_6").BoundingRectangle.Left, others, App.Find("ReaderBack").BoundingRectangle.Right);
            });
            Assert.AreEqual(message + (20 * scale), avatar, 1.5, $"{theme}: the avatar starts at {avatar}, the message at {message}.");
            Assert.AreEqual(avatar, text, 1, $"{theme}: the mail text starts at {text}, the avatar at {avatar}.");
            Assert.AreEqual(back + (8 * scale), subject, 1.5, $"{theme}: the subject starts at {subject}, Back ends at {back}.");
            foreach (string other in collapsed.Split(", ", StringSplitOptions.RemoveEmptyEntries))
            {
                Assert.AreEqual(avatar, int.Parse(other[(other.IndexOf('=') + 1)..], System.Globalization.CultureInfo.InvariantCulture), 1, $"{theme}: {other} is off the edge of the avatar at {avatar}.");
            }
        }
    }

    /// <summary>
    /// A Thread page has Back left of the subject, in the page margin left of the message cards, and a real-mouse
    /// click on it shows the list with the row still selected. The split view has no Back in the reader.
    /// </summary>
    [TestMethod]
    public void ReaderBackLeavesThreadPage()
    {
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        SwitchToListMode();
        List<string> rows = ThreadRows();
        OpenPage(rows[1]);

        AutomationElement back = App.Find("ReaderBack");
        Assert.AreEqual("Back", back.Name);
        Rectangle box     = back.BoundingRectangle;
        Rectangle subject = App.Find("ReaderSubject").BoundingRectangle;
        int card          = App.Find("Page.Thread").FindAllDescendants()
            .Where(element => (element.Properties.AutomationId.ValueOrDefault ?? "").StartsWith("MessageCard_", StringComparison.Ordinal))
            .Min(element => element.BoundingRectangle.Left);
        // v9: Back starts on the left edge of the cards (PageEdge.BackLeft = Box).
        Assert.AreEqual(card, box.Left, 1.5, $"Back starts at {box.Left}, the cards at {card}.");
        Assert.AreEqual(box.Right + (8 * scale), subject.Left, 1, $"The subject starts at {subject.Left}, Back ends at {box.Right}.");

        App.Click(new Point(box.X + (box.Width / 2), box.Y + (box.Height / 2)));
        App.WaitForGone("Page.Thread");
        AppDriver.WaitUntil(() => App.TryFind(rows[1])?.Patterns.SelectionItem.Pattern.IsSelected.Value == true, AppDriver.DefaultTimeout,
            () => $"{rows[1]} is not selected after Back.");

        App.SetViewMode("Split");
        App.Find("Main.ReaderColumn");
        App.Find(rows[2]).Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        AppDriver.AssertHolds(() => App.TryFind("ReaderBack") is not { } split || split.IsOffscreen || split.BoundingRectangle.IsEmpty, TimeSpan.FromMilliseconds(300),
            () => "The split view shows Back in the reader.");
    }

    /// <summary>
    /// A thread page shows no page title: its top row is the subject. The account shows at the top of the reader.
    /// </summary>
    [TestMethod]
    public void ThreadPageShowsNoPageTitle()
    {
        SwitchToListMode();
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == "Smart Inbox", AppDriver.DefaultTimeout,
            () => $"The title is '{App.TryFind("TopBar.Title")?.Name}'.");
        OpenPage("Row_1_6");

        AppDriver.WaitUntil(() => App.TryFind("ReaderSubject")?.Name == "Trip photos", AppDriver.DefaultTimeout,
            () => $"The subject is '{App.TryFind("ReaderSubject")?.Name}'.");
        Assert.IsTrue(App.TryFind("TopBar.Title") is not { } title || title.Properties.IsOffscreen.ValueOrDefault || title.BoundingRectangle.IsEmpty,
            "The thread page shows a page title.");
        Assert.AreEqual("me@example.com", App.Find("ReaderAccount").Name);
    }

    /// <summary>
    /// In list mode, compose opens in the dock over the list, and the list stays. Discard closes the dock.
    /// </summary>
    [TestMethod]
    public void ComposeDocksOverListInListMode()
    {
        SwitchToListMode();
        App.Find("TopBar.Compose").AsButton().Invoke();

        App.Find("ComposeTo");
        Rectangle island = App.Find("Main.Island").BoundingRectangle;
        Rectangle dock   = App.Find("ComposeDock").BoundingRectangle;
        App.Find("SmartInboxList");
        int gap = island.Right - dock.Right;
        Assert.IsTrue(gap is > 8 and < 40 && dock.Left > island.Left, $"The dock is not at the right of the island. Dock {dock}, island {island}.");

        App.Find("DiscardButton").AsButton().Invoke();
        App.WaitForGone("ComposeDock");
        App.Find("Row_1_6");
        App.Find("TopBar.Compose");
    }

    /// <summary>
    /// New mail in the open thread during a sync does not take the focus from the docked draft: E types a letter and
    /// does not mark the thread as done. The page stays.
    /// </summary>
    [TestMethod]
    public void NewMailInOpenThreadKeepsTypingFocus()
    {
        SwitchToListMode();
        OpenPage("Row_1_6");
        App.Find("ReaderReply").AsButton().Invoke();
        AutomationElement body = App.Find("ComposeBody");
        body.Focus();
        App.Type("Hi");
        AppDriver.WaitUntil(() => AppDriver.BodyText(body).StartsWith("Hi", StringComparison.Ordinal), AppDriver.DefaultTimeout, () => $"The body is '{AppDriver.BodyText(body)}'.");

        // Test command: new mail from Carol, as a sync brings it. The page is not the Smart Inbox, so the mail shows a
        // notification. The test waits for that notification and for the load of the list, not for a fixed time.
        int loads = App.Loads();
        App.LaunchAgain("--new-mail", "1");
        AppDriver.WaitUntil(() => App.Notifications().Any(shown => shown.GetProperty("title").GetString() == "Carol White"), AppDriver.DefaultTimeout,
            () => "No new mail came in.");
        App.WaitForLoads(loads + 1);

        App.Type("e");
        AppDriver.WaitUntil(() => App.BodyText().StartsWith("Hie", StringComparison.Ordinal) || App.TryFind("UndoToast") is not null,
            AppDriver.DefaultTimeout, () => "The key went nowhere.");
        string text = App.BodyText();
        StringAssert.StartsWith(text, "Hie", $"The box lost the focus. The body is '{text}'.");
        Assert.IsNotNull(App.TryFind("Page.Thread"), "The page closed.");
        Assert.IsNull(App.TryFind("UndoToast"), "A shortcut ran an action.");
    }

    /// <summary>
    /// A link in a mail on a thread page opens. The test hook writes the link to opened-link.txt.
    /// </summary>
    [TestMethod]
    public void LinkOnThreadPageOpens()
    {
        SwitchToListMode();
        double scale = Scale();
        OpenPage("Row_1_3");
        AutomationElement canvas = App.Find("MailCanvas_3");
        AppDriver.WaitUntil(() => canvas.BoundingRectangle.Height > 100 && (canvas.Properties.ItemStatus.ValueOrDefault ?? "").Contains(";colors:", StringComparison.Ordinal),
            AppDriver.DefaultTimeout, () => "The mail is not drawn.");
        AppDriver.WaitForSteadyPixels(() => canvas.BoundingRectangle);

        // The first link of Bob's mail is a 40 DIP high block at the top of the mail.
        Rectangle box = App.Find("MailCanvas_3").BoundingRectangle;
        App.Click(new Point(box.Left + (int)(40 * scale), box.Top + (int)(20 * scale)));

        string file = Path.Combine(App.DataDir, "opened-link.txt");
        AppDriver.WaitUntil(() => File.Exists(file), AppDriver.DefaultTimeout, () => "No link opened.");
        Assert.AreEqual("https://example.com/", File.ReadAllText(file));
    }

    /// <summary>
    /// List picked in Settings while the split reader shows a conversation: Back from Settings shows the list in list
    /// mode, with no Thread page and no Back left. A row then opens as a Thread page, and Split shows the reader again.
    /// </summary>
    [TestMethod]
    public void ViewModeChangeInSettingsLeavesNoThreadPage()
    {
        App.Find("Row_1_7").Patterns.SelectionItem.Pattern.Select();
        App.Find("ReaderReply");

        SwitchToListMode();
        Assert.IsNull(App.TryFind("Page.Thread"), "A thread page shows after the change in Settings.");
        OpenPage("Row_1_6");
        App.Type(VirtualKeyShort.ESCAPE);
        App.WaitForGone("Page.Thread");

        App.SetViewMode("Split");
        App.Find("Main.ReaderColumn");
        App.Find("Row_1_7").Patterns.SelectionItem.Pattern.Select();
        App.Find("ReaderReply");
    }

    /// <summary>
    /// The rows of list mode fill the island, also in a wide window. The outer margin is the box edge of the page
    /// (16 DIP) on both sides, at every width, so Back stays at one spot.
    /// </summary>
    [TestMethod]
    public void RowsFillIslandWithEqualMargins()
    {
        SwitchToListMode();
        double scale = Scale();
        (double Share, double Left, double Right) normal = Measure();

        App.ResizeWindow((int)(2000 * scale), (int)(1000 * scale));
        (double Share, double Left, double Right) wide = AppDriver.WaitForSteady(Measure, "The row and the island");
        Assert.IsTrue(normal.Share > 0, "Bob has no bounds.");

        Assert.IsTrue(normal.Share > 0.85, $"At the start the row takes {normal.Share:P0} of the island.");
        Assert.IsTrue(wide.Share > 0.85, $"In a wide window the row takes {wide.Share:P0} of the island.");
        foreach ((double _, double left, double right) in (ReadOnlySpan<(double, double, double)>)[normal, wide])
        {
            Assert.AreEqual(16, left, 1.5, $"The left margin is {left:0} DIP.");
            Assert.AreEqual(left, right, 1.5, $"The margins are {left:0} and {right:0} DIP.");
        }

        (double, double, double) Measure()
        {
            // The list pane spans the island inside its border; its bounds round on their own.
            Rectangle island = App.Find("Main.Island").BoundingRectangle;
            Rectangle pane   = App.Find("SmartInboxList").BoundingRectangle;
            Rectangle row    = App.Find("Row_1_3").BoundingRectangle;
            return ((double)row.Width / island.Width, (row.Left - pane.Left) / scale, (pane.Right - row.Right) / scale);
        }
    }

    /// <summary>
    /// The Gatekeeper strip is the head of the list, so it scrolls away with the rows.
    /// </summary>
    [TestMethod]
    public void GatekeeperStripScrollsWithList()
    {
        App.Find("Gatekeeper.Strip");
        Assert.IsNotNull(App.Find("SmartInboxList").FindFirstDescendant(cf => cf.ByAutomationId("Gatekeeper.Strip")), "The strip is not in the list.");
    }

    // The display scale: New message is 40 DIP wide.
    private double Scale() => App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;

    /// <summary>
    /// An HTML body that is not stored fails after the ring showed: the ring hides and the existing offline error
    /// shows.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task SpinnerHidesOnError()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--open-delay", "1500");
        SwitchToListMode();
        List<string> before = ThreadRows();
        App.LaunchAgain("--new-mail-kind", "nobody");
        string row = "";
        AppDriver.WaitUntil(() => (row = ThreadRows().Except(before).FirstOrDefault() ?? "") != "", AppDriver.DefaultTimeout,
            () => "The mail without a body did not come.");
        string id = row[(row.LastIndexOf('_') + 1)..];

        ClickRow(row);
        App.Find("MailLoading_" + id);
        App.WaitForGone("MailLoading_" + id);
        AppDriver.WaitUntil(() => ReaderError() == "The message is not downloaded yet.", AppDriver.DefaultTimeout, () => $"The reader error is '{ReaderError()}'.");
    }

    /// <summary>
    /// On a list-mode thread page, the subject starts on the top of Back and of the thread actions, 9 under the top
    /// of the island. Back and the actions stay where v6 had them.
    /// </summary>
    [TestMethod]
    public void ListModeSubjectOnBackTop()
    {
        SwitchToListMode();
        OpenPage("Row_1_6");
        double scale      = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.WaitForSteadyBounds("ReaderSubject");
        Rectangle island  = App.Find("Main.Island").BoundingRectangle;
        Rectangle subject = App.Find("ReaderSubject").BoundingRectangle;
        Rectangle back    = App.Find("ReaderBack").BoundingRectangle;
        Rectangle done    = App.Find("TopBar.Done").BoundingRectangle;
        // The first line of the subject, Back and the actions share one center line, at the Smart Inbox title.
        double firstLine = subject.Top + (10 * scale);
        // Back is 4 lower, so the top of its arrow ink is on the cap top of the subject.
        Assert.AreEqual(firstLine + (4 * scale), back.Top + (back.Height / 2.0), 1.5, $"Back {back} is not 4 under the first line of the subject {subject}.");
        Assert.AreEqual(firstLine, done.Top + (done.Height / 2.0), 1.5, $"Done {done} is not on the first line of the subject {subject}.");
        Rectangle last = ((string[])["TopBar.Done", "TopBar.Pin", "TopBar.Snooze", "TopBar.Trash", "TopBar.Spam", "TopBar.DarkToggle", "TopBar.More"])
            .Select(id => App.TryFind(id)).Where(element => element is { IsOffscreen: false }).Select(element => element!.BoundingRectangle).MaxBy(bounds => bounds.Right);
        // v9: the last action ends on the right edge of the cards, PageEdge.Box from the island, after its 1 px border.
        Assert.AreEqual(island.Right - (17 * scale), last.Right, 1.5, $"The last action {last} does not end 16 from the island {island}.");
        App.Screenshot("task-3-page-header.png");
    }

    /// <summary>
    /// On a list-mode thread page in a window of about 1000 by 810 px, and at the min width, every action of the
    /// top bar is whole: full width, each edge takes the click, and no two overlap. The actions sat in the reader column
    /// of the split view, behind the hidden list, so they were cut from the left.
    /// </summary>
    [TestMethod]
    public void ThreadActionsStayWhole()
    {
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        SwitchToListMode();
        OpenPage("Row_1_6");
        List<string>? wide = null;
        foreach ((int width, string size) in (ValueTuple<int, string>[])[(1000, "1000 px"), (1, "min width")])
        {
            App.ResizeWindow(width, 810);
            AppDriver.WaitForSteadyPixels(() => App.MainWindow.BoundingRectangle);

            List<Rectangle> boxes = [];
            List<string> shown    = [];
            foreach (string id in ThreadActions.Append("TopBar.Spam"))
            {
                if (App.TryFind(id) is not { } button || button.Properties.IsOffscreen.ValueOrDefault)
                {
                    continue;
                }

                Rectangle box = button.BoundingRectangle;
                int middle    = box.Y + (box.Height / 2);
                Assert.IsTrue(box.Width >= (32 * scale) - 2, $"{size}: {id} {box} is narrower than a button.");
                Assert.IsTrue(App.Hits(new Point(box.Left + 3, middle), id) && App.Hits(new Point(box.Right - 3, middle), id),
                    $"{size}: {id} {box} is cut or covered.");
                Assert.IsFalse(boxes.Any(other => other.IntersectsWith(box)), $"{size}: {id} {box} overlaps another action.");
                boxes.Add(box);
                shown.Add(id);
            }

            // Carol's thread has one other person, so Reply All may hide; every other action shows, at both widths.
            string[] missing = [.. ThreadActions.Where(id => id != "TopBar.ReplyAll" && !shown.Contains(id))];
            Assert.AreEqual(0, missing.Length, $"{size}: {string.Join(", ", missing)} do not show.");
            wide ??= shown;
            CollectionAssert.AreEqual(wide, shown, $"{size}: the actions are {string.Join(", ", shown)}, not {string.Join(", ", wide)}.");
        }
    }

    // Switches to list mode in Settings.
    private void SwitchToListMode()
    {
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
    }

    // Clicks a row and waits for its thread page with its newest message.
    private void OpenPage(string rowId)
    {
        ClickRow(rowId);
        WaitPage(rowId);
    }

    // Waits for the thread page of a row: the page shows the newest message of the row.
    private void WaitPage(string rowId)
    {
        string message = "ReaderMessage_" + rowId[(rowId.LastIndexOf('_') + 1)..];
        AppDriver.WaitUntil(() => App.TryFind("Page.Thread") is not null && App.TryFind(message) is not null, AppDriver.DefaultTimeout,
            () => $"No thread page of {rowId}.");
    }

    // Checks that the thread page of a row shows the whole time a span passes, as a key that must not move it gets.
    private void AssertPageStays(string rowId, TimeSpan span)
    {
        string message = "ReaderMessage_" + rowId[(rowId.LastIndexOf('_') + 1)..];
        AppDriver.AssertHolds(() => App.TryFind("Page.Thread") is not null && App.TryFind(message) is not null, span, () => $"The thread page of {rowId} did not stay.");
    }

    // Clicks the middle of a row with the real mouse, as a person does.
    private void ClickRow(string rowId)
    {
        App.Find(rowId).Patterns.ScrollItem.Pattern.ScrollIntoView();
        Rectangle bounds = Rectangle.Empty;
        AppDriver.WaitUntil(() => !(bounds = App.Find(rowId).BoundingRectangle).IsEmpty, AppDriver.DefaultTimeout, () => $"{rowId} has no bounds.");
        bounds = App.WaitForSteadyBounds(rowId);
        App.Click(new Point(bounds.X + (bounds.Width / 2), bounds.Y + (bounds.Height / 2)));
    }

    // Finds a button of a dialog by its text.
    private Button DialogButton(string dialogId, string name)
    {
        AutomationElement dialog = App.Find(dialogId);
        AutomationElement? button = null;
        AppDriver.WaitUntil(() => (button = dialog.FindFirstDescendant(cf => cf.ByName(name).And(cf.ByControlType(FlaUI.Core.Definitions.ControlType.Button)))) is not null,
            AppDriver.DefaultTimeout, () => $"The dialog has no '{name}' button.");
        return button!.AsButton();
    }

    private static T DpiAware<T>(Func<T> check)
    {
        nint old = SetThreadDpiAwarenessContext(-4);
        try
        {
            return check();
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(old);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);
}
