using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The Smart Inbox and the triage actions, driven in the real app on the seeded mailbox.
/// </summary>
/// <remarks>
/// The seed writes the messages in a fixed order, so the row IDs are known. A row ID is the ID of the newest message
/// of the thread in the view: 2 Alice (pinned), 3 Bob (priority), 6 Carol, 7 Dave, 8 Erin (people), 9 Bank
/// (notifications), 10 Weekly News (newsletters), 11 Sam (new sender), 12 Frank (snoozed).
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class InboxTests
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
    /// The Smart Inbox shows the Pinned and Priority blocks, then one timeline of date groups, as Spark does. The
    /// bundles show closed: their rows do not show.
    /// </summary>
    [TestMethod]
    public void SmartInboxShowsBlocksThenOneTimeline()
    {
        App.Find("Section_newsletters");

        List<string> order = ListOrder();
        string[] labels    = ["Section_pinned", "Section_priority", "Section_notifications", "Section_newsletters"];
        CollectionAssert.AreEquivalent(labels, order.Where(id => id.StartsWith("Section_", StringComparison.Ordinal)).ToArray());
        Assert.IsTrue(IsBetween("Row_1_2", "Section_pinned", "Section_priority"), "Alice is not under Pinned.");
        int firstDate = order.FindIndex(id => id.StartsWith("DateGroup_", StringComparison.Ordinal));
        Assert.IsTrue(order.IndexOf("Row_1_3") > order.IndexOf("Section_priority") && order.IndexOf("Row_1_3") < firstDate, "Bob is not in the Priority block.");
        Assert.IsTrue(order.IndexOf("Row_1_6") > firstDate && order.IndexOf("Bundle_notifications") > firstDate, "The timeline does not follow the blocks.");
        Assert.IsNull(App.TryFind("Card_people"), "People still shows as a card.");
        Assert.IsNull(App.TryFind("Row_1_9"), "The Notifications bundle shows its rows while closed.");
        Assert.IsNull(App.TryFind("Row_1_10"), "The Newsletters bundle shows its rows while closed.");
    }

    /// <summary>
    /// A bundle row shows once, under the date header of its newest mail. As in Spark (Spark order 2), in its date
    /// group a bundle comes after the threads, Notifications before Newsletters.
    /// </summary>
    [TestMethod]
    public void BundleRowsSitOnceInTheTimelineNewestFirst()
    {
        // Seed day: Ivy and Weekly News 08:30. Day before: Bank 23:30 (Notifications, with Build failed 14:30), Erin 22:30, Dave 21:30, Carol 20:30.
        App.Find("Section_newsletters");
        List<string> order = ListOrder();

        foreach (string bundle in (string[])["Bundle_notifications", "Bundle_newsletters"])
        {
            Assert.AreEqual(1, order.Count(id => id == bundle), $"{bundle} does not show once.");
        }

        // The seed puts Bank at 23:30 of the day before the seed day, so it is from yesterday.
        Assert.AreEqual("DateGroup_Yesterday", HeaderOf(order, "Bundle_notifications"), "Notifications is not under the date of Bank, its newest mail.");

        string[] timeline = [.. order.Where(id => id is "Row_2_1" or "Bundle_newsletters" or "Bundle_notifications" or "Row_1_8" or "Row_1_7" or "Row_1_6")];
        CollectionAssert.AreEqual((string[])["Row_2_1", "Bundle_newsletters"], timeline[..2], $"Ivy and then Newsletters are not first: {string.Join(", ", timeline)}");
        CollectionAssert.AreEqual((string[])["Row_1_8", "Row_1_7", "Row_1_6", "Bundle_notifications"], timeline[2..], $"Yesterday does not list its threads, then Notifications: {string.Join(", ", timeline)}");
    }

    /// <summary>
    /// The menu button sits in the title bar. In the wide start window the pane starts open with the names of the
    /// views (Auto), a click makes it a compact icon rail, and a second click opens it again.
    /// </summary>
    [TestMethod]
    public void MenuButtonInTitleBarTogglesPane()
    {
        AutomationElement button = App.Find("Main.MenuButton");
        // The title bar element has empty bounds, so the caption button row stands for it.
        AutomationElement bar    = App.Find("Minimize");
        Assert.IsTrue(button.BoundingRectangle.Top >= bar.BoundingRectangle.Top && button.BoundingRectangle.Bottom <= bar.BoundingRectangle.Bottom, $"The menu button is below the title bar. Button {button.BoundingRectangle}, bar {bar.BoundingRectangle}.");

        double open = 0;
        AppDriver.WaitUntil(() => (open = App.Find("NavSmart").BoundingRectangle.Width) > App.Find("Main.Island").BoundingRectangle.Width / 10.0, AppDriver.DefaultTimeout,
            () => $"The pane does not start open: Smart Inbox is {open} px wide.");
        button.Patterns.Invoke.Pattern.Invoke();
        AppDriver.WaitUntil(() => App.Find("NavSmart").BoundingRectangle.Width < open / 2, AppDriver.DefaultTimeout,
            () => "The pane did not go to the rail.");

        button.Patterns.Invoke.Pattern.Invoke();
        AppDriver.WaitUntil(() => App.Find("NavSmart").BoundingRectangle.Width >= open, AppDriver.DefaultTimeout,
            () => "The pane did not open again.");
    }

    /// <summary>
    /// At the narrowest window the pane is compact. The menu button opens it over the content, and a second click
    /// closes it again, with no reopen. A click on the drag area of the title bar also closes it.
    /// </summary>
    /// <remarks>
    /// While the pane is open over the content, a press on the menu button does not reach the button: the pane's
    /// light-dismiss layer covers the title bar row and closes the pane. A press that the title bar row takes as a
    /// caption press does not reach XAML at all, so the window closes the pane for it.
    /// </remarks>
    [TestMethod]
    public void MenuButtonOpensAndClosesPaneAtNarrowWidth()
    {
        App.ResizeWindow(820, 700);
        AutomationElement button = App.Find("Main.MenuButton");
        AppDriver.WaitUntil(() => App.Find("NavSmart").BoundingRectangle.Width < 100, AppDriver.DefaultTimeout,
            () => "The pane is not compact at the narrow width.");

        Mouse.Click(button.GetClickablePoint());
        AppDriver.WaitUntil(() => App.Find("NavSmart").BoundingRectangle.Width > 150, AppDriver.DefaultTimeout,
            () => "The pane did not open.");

        Mouse.Click(button.GetClickablePoint());
        AppDriver.WaitUntil(() => App.Find("NavSmart").BoundingRectangle.Width < 100, AppDriver.DefaultTimeout,
            () => "The pane did not close.");
        AppDriver.AssertHolds(() => App.Find("NavSmart").BoundingRectangle.Width < 100, TimeSpan.FromSeconds(1), () => "The pane reopened after it closed.");

        Mouse.Click(button.GetClickablePoint());
        AppDriver.WaitUntil(() => App.Find("NavSmart").BoundingRectangle.Width > 150, AppDriver.DefaultTimeout,
            () => "The pane did not open again.");

        // Between the menu button and the caption buttons
        AutomationElement minimize = App.Find("Minimize");
        Mouse.Click(new Point((button.BoundingRectangle.Right + minimize.BoundingRectangle.Left) / 2, button.BoundingRectangle.Top + (button.BoundingRectangle.Height / 2)));
        AppDriver.WaitUntil(() => App.Find("NavSmart").BoundingRectangle.Width < 100, AppDriver.DefaultTimeout,
            () => "A click on the title bar did not close the pane.");
    }

    /// <summary>
    /// A load that keeps a row keeps its row object, so a click during a load is not lost. Delete of Dave loads the
    /// list again, and the row of Carol stays the same element.
    /// </summary>
    [TestMethod]
    public void ReloadKeepsRowObjects()
    {
        int[] carol = App.Find("Row_1_6").Properties.RuntimeId.Value;
        int[] alice = App.Find("Row_1_2").Properties.RuntimeId.Value;

        InvokeRowButton("Row_1_7", "DeleteButton");
        App.WaitForGone("Row_1_7");

        CollectionAssert.AreEqual(carol, App.Find("Row_1_6").Properties.RuntimeId.Value, "The load made a new row for Carol.");
        CollectionAssert.AreEqual(alice, App.Find("Row_1_2").Properties.RuntimeId.Value, "The load made a new row for Alice.");
    }

    /// <summary>
    /// Up and Down go through the bundle rows without opening their page, and the reader stays open.
    /// </summary>
    [TestMethod]
    public void ArrowKeysPassBundlesWithoutOpening()
    {
        // Erin, Dave, Notifications: bundles sit after the threads of their date group.
        AutomationElement erin = App.Find("Row_1_8");
        erin.Patterns.SelectionItem.Pattern.Select();
        erin.Focus();
        App.WaitForText("ReaderSubject");
        List<string> rows = [.. ListOrder().Where(id => id.StartsWith("Row_", StringComparison.Ordinal) || id.StartsWith("Bundle_", StringComparison.Ordinal))];
        int presses       = rows.IndexOf("Bundle_notifications") - rows.IndexOf("Row_1_8");
        Assert.IsTrue(presses >= 2, $"Notifications is not after Erin and Dave: {string.Join(", ", rows)}.");
        PressDownUntilNotifications(presses);
        Assert.IsNull(App.TryFind("Page.Bundle_notifications"), "An arrow key opened the bundle page.");
        Assert.IsNull(App.TryFind("Row_1_9"), "An arrow key opened the bundle.");
    }

    // Presses Down until the Notifications row is selected. After each key a row or a bundle row is selected and the
    // reader shows.
    private void PressDownUntilNotifications(int presses)
    {
        for (int i = 0; i < presses; i++)
        {
            App.Type(VirtualKeyShort.DOWN);
            int press = i + 1;
            AppDriver.AssertHolds(() => App.Find("SmartInboxList").Patterns.Selection.Pattern.Selection.Value.Length == 1 && SafeText(App.TryFind("ReaderSubject")) != "",
                TimeSpan.FromMilliseconds(400), () => $"After Down {press} nothing is selected or the reader closed.");
        }

        AppDriver.WaitUntil(() => App.TryFind("Bundle_notifications")?.Patterns.SelectionItem.Pattern.IsSelected.Value == true, AppDriver.DefaultTimeout,
            () => "Down did not reach Notifications.");
    }

    /// <summary>
    /// A click on an unread row opens it. The row turns read in place: it stays the same row and stays selected.
    /// </summary>
    [TestMethod]
    public void ClickedRowTurnsReadInPlace()
    {
        StringAssert.StartsWith(App.Find("Row_1_3").Name, "Unread, ");
        int[] bob = App.Find("Row_1_3").Properties.RuntimeId.Value;

        ClickRow("Row_1_3");

        AppDriver.WaitUntil(() => App.TryFind("Row_1_3")?.Name.StartsWith("Unread, ", StringComparison.Ordinal) == false, AppDriver.DefaultTimeout,
            () => "Bob did not turn read.");
        CollectionAssert.AreEqual(bob, App.Find("Row_1_3").Properties.RuntimeId.Value, "The row of Bob was replaced.");
        AppDriver.WaitUntil(() => IsSelected("Row_1_3"), AppDriver.DefaultTimeout, () => "Bob is not selected.");
        WaitForReader();
    }

    /// <summary>
    /// Done groups its rows by date.
    /// </summary>
    [TestMethod]
    public void DoneViewGroupsByDate()
    {
        App.DoneRow("Row_1_7");
        App.WaitForGone("Row_1_7");

        Navigate("NavDone");

        // The seed puts Dave at 21:30 of the day before the seed day.
        string label = "Yesterday";
        App.Find("Row_1_7");
        List<string> order = ListOrder();
        Assert.AreEqual(0, order.IndexOf("DateGroup_" + label), $"Done does not start with the group {label}: {string.Join(", ", order)}");
        Assert.IsTrue(order.IndexOf("Row_1_7") > 0, "Dave is not under his date group.");
        Assert.IsNull(App.TryFind("Card_people"), "Done shows the cards of the Smart Inbox.");
    }

    /// <summary>
    /// Priority has Sweep in its block header, and each date group has Complete all. Pinned has no Sweep.
    /// </summary>
    [TestMethod]
    public void PinnedCardHasNoSweep()
    {
        App.Find("Card_pinned");
        App.Find("CardSweep_priority");
        Assert.AreEqual("Mark all as done: Today", App.Find("Sweep_Today").Properties.Name.ValueOrDefault);
        App.Find("Sweep_Yesterday");

        Assert.IsNull(App.TryFind("CardSweep_pinned"), "Pinned has Sweep.");
        Assert.IsNull(App.TryFind("CardSweep_people"), "People still has one Sweep for all dates.");
    }

    /// <summary>
    /// Mark all as done of a date group marks only the rows of that group as done, with the rows of its bundles, in one
    /// undoable action. The other groups and the blocks stay.
    /// </summary>
    [TestMethod]
    public void DateGroupSweepCompletesOnlyItsGroup()
    {
        // Today: Ivy and the Newsletters bundle (Weekly News).
        App.Find("Sweep_Today").Patterns.Invoke.Pattern.Invoke();

        App.WaitForGone("Row_2_1");
        App.WaitForGone("Bundle_newsletters");
        Assert.AreEqual("Marked as done (2 conversations)", App.WaitForText("UndoToast"));
        foreach (string id in (string[])["Row_1_2", "Row_1_3", "Row_1_6", "Row_1_7", "Row_1_8", "Bundle_notifications"])
        {
            App.Find(id);
        }

        Navigate("NavDone");
        App.Find("Row_2_1");
        App.Find("Row_1_10");
    }

    /// <summary>
    /// New mail that moves a row to another date group keeps the rows of the other groups as they are: the same
    /// elements, and the focus stays on its row.
    /// </summary>
    [TestMethod]
    public void NewMailKeepsRowsOfOtherGroups()
    {
        // Erin and Dave stay under Yesterday. The new mail of Carol moves her to Today.
        AutomationElement erin = App.Find("Row_1_8");
        int[] erinId           = erin.Properties.RuntimeId.Value;
        int[] daveId           = App.Find("Row_1_7").Properties.RuntimeId.Value;
        erin.Patterns.SelectionItem.Pattern.Select();
        erin.Focus();
        App.WaitForText("ReaderSubject");
        int loads = App.Loads();

        // Test command: new mail from Carol, as a sync brings it.
        App.LaunchAgain("--new-mail", "1");
        App.WaitForGone("Row_1_6");
        App.WaitForLoads(loads + 1);

        CollectionAssert.AreEqual(erinId, App.Find("Row_1_8").Properties.RuntimeId.Value, "The load made a new row for Erin.");
        CollectionAssert.AreEqual(daveId, App.Find("Row_1_7").Properties.RuntimeId.Value, "The load made a new row for Dave.");
        Assert.IsTrue(App.Find("Row_1_8").Properties.HasKeyboardFocus.Value, "Erin lost the focus.");
        Assert.AreEqual("DateGroup_Yesterday", HeaderOf(ListOrder(), "Row_1_8"), "Erin left her date group.");
    }

    /// <summary>
    /// Set category: Notification moves the row of the sender into the Notifications bundle row. The count grows, the
    /// sender shows as a chip, and the bundle stays in the date group of its newest mail.
    /// </summary>
    [TestMethod]
    public void SetCategoryMovesRowIntoBundle()
    {
        SetCategory("Row_1_7", "MenuNotification");

        AppDriver.WaitUntil(() => App.TryFind("Bundle_notifications")?.Properties.Name.ValueOrDefault == "Notifications, 3", AppDriver.DefaultTimeout,
            () => $"The bundle is '{App.TryFind("Bundle_notifications")?.Properties.Name.ValueOrDefault}'.");
        App.WaitForGone("Row_1_7");
        AutomationElement bundle = App.Find("Bundle_notifications");
        Assert.IsNotNull(bundle.FindFirstDescendant(cf => cf.ByName("Dave Lee")), "The bundle has no chip for Dave.");
        Assert.AreEqual("DateGroup_Yesterday", HeaderOf(ListOrder(), "Bundle_notifications"), "The bundle left the date of Bank.");
    }

    /// <summary>
    /// When newer mail joins a bundle, the bundle row moves to the date group of that mail.
    /// </summary>
    [TestMethod]
    public void BundleMovesBucketWhenNewerMailJoins()
    {
        Assert.AreEqual("DateGroup_Yesterday", HeaderOf(ListOrder(), "Bundle_notifications"));

        // Ivy is from today.
        SetCategory("Row_2_1", "MenuNotification");

        AppDriver.WaitUntil(() => HeaderOf(ListOrder(), "Bundle_notifications") == "DateGroup_Today", AppDriver.DefaultTimeout,
            () => $"The bundle is under {HeaderOf(ListOrder(), "Bundle_notifications")}.");
        Assert.AreEqual("Notifications, 3", App.Find("Bundle_notifications").Properties.Name.ValueOrDefault);
        Assert.AreEqual(1, ListOrder().Count(id => id == "Bundle_notifications"), "The bundle shows twice.");
    }

    // The date header above an item of the list.
    private static string HeaderOf(List<string> order, string id) =>
        order.Take(order.IndexOf(id)).LastOrDefault(item => item.StartsWith("DateGroup_", StringComparison.Ordinal)) ?? "";

    /// <summary>
    /// Archive removes the row from the Smart Inbox, and Done lists it.
    /// </summary>
    [TestMethod]
    public void ArchiveRemovesRowAndDoneShowsIt()
    {
        App.DoneRow("Row_1_7");

        App.WaitForGone("Row_1_7");
        Navigate("NavDone");
        App.Find("Row_1_7");
    }

    /// <summary>
    /// Pin moves the row from People to Pinned.
    /// </summary>
    [TestMethod]
    public void PinMovesRowToPinned()
    {
        InvokeRowButton("Row_1_6", "PinButton");

        AppDriver.WaitUntil(() => IsBetween("Row_1_6", "Section_pinned", "Section_priority"), AppDriver.DefaultTimeout,
            () => "Carol did not move to Pinned.");
    }

    /// <summary>
    /// Snooze until tomorrow hides the row, and Snoozed lists it.
    /// </summary>
    [TestMethod]
    public void SnoozeHidesRowAndSnoozedListsIt()
    {
        InvokeRowButton("Row_1_6", "SnoozeButton");
        App.Find("SnoozeTomorrow").Patterns.Invoke.Pattern.Invoke();

        App.WaitForGone("Row_1_6");
        Navigate("NavSnoozed");
        App.Find("Row_1_6");
        App.Find("Row_1_12");
    }

    /// <summary>
    /// Accept in New Senders moves the mail of the sender into the Smart Inbox.
    /// </summary>
    [TestMethod]
    public void GatekeeperAcceptMovesSenderIntoInbox()
    {
        Assert.IsNull(App.TryFind("Row_1_11"), "The new sender shows in the Smart Inbox before Accept.");

        App.Find("Gatekeeper.Open").Patterns.Invoke.Pattern.Invoke();
        InvokeRowButton("Row_1_11", "AcceptSenderButton");
        App.WaitForGone("Row_1_11");

        Navigate("NavSmart");
        App.Find("Row_1_11");
    }

    /// <summary>
    /// Typing in the search box shows only the rows that match.
    /// </summary>
    [TestMethod]
    public void SearchFiltersRows()
    {
        AutomationElement box = App.Find("Main.Search");
        AutomationElement edit = box.FindFirstDescendant(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Edit)) ?? box;
        edit.Patterns.Value.Pattern.SetValue("Quarterly");

        App.WaitForGone("Row_1_6");
        App.Find("Row_1_7");
    }

    /// <summary>
    /// E archives the selected row and selects the row in its place. The focus stays on the list after the reload,
    /// so the arrow keys still move the selection.
    /// </summary>
    [TestMethod]
    public void KeyboardEArchivesSelectedRow()
    {
        AutomationElement row = App.Find("Row_1_6");
        row.Patterns.SelectionItem.Pattern.Select();
        row.Focus();

        App.Type(VirtualKeyShort.KEY_E);

        // Carol is the last row of People, and the closed bundles under her are no rows, so Dave takes her place.
        App.WaitForGone("Row_1_6");
        AppDriver.WaitUntil(() => IsSelected("Row_1_7"), AppDriver.DefaultTimeout, () => "The next row is not selected.");

        App.Type(VirtualKeyShort.UP);

        AppDriver.WaitUntil(() => IsSelected("Row_1_8"), AppDriver.DefaultTimeout, () => "Up did not move the selection after the reload.");
    }

    private bool IsSelected(string rowId) => App.TryFind(rowId)?.Patterns.SelectionItem.Pattern.IsSelected.Value == true;

    /// <summary>
    /// One real mouse click on a row opens it right after the app starts.
    /// </summary>
    [TestMethod]
    public void FirstClickAfterLaunchOpensRow()
    {
        ClickRow("Row_1_6");

        WaitForReader();
    }

    /// <summary>
    /// One real mouse click on a row opens it after the view changed.
    /// </summary>
    [TestMethod]
    public void FirstClickAfterViewChangeOpensRow()
    {
        Navigate("NavDone");
        App.WaitForGone("Row_1_6");
        Navigate("NavSmart");

        ClickRow("Row_1_6");

        WaitForReader();
    }

    /// <summary>
    /// One real mouse click on a second row opens it while a first row is open.
    /// </summary>
    [TestMethod]
    public void FirstClickOnOtherRowOpensIt()
    {
        ClickRow("Row_1_6");
        WaitForReader();

        ClickRow("Row_1_7");

        AppDriver.WaitUntil(() => App.TryFind("ReaderMessage_7") is not null, TimeSpan.FromSeconds(5), () => "One click did not open the second row.");
    }

    /// <summary>
    /// A click opens its row also when the list loads again between the press and the release. A sync or an action
    /// can load the list at any time.
    /// </summary>
    [TestMethod]
    public void ClickDuringReloadOpensRow()
    {
        // Alice is at the top, so the load does not move her row from under the pointer.
        Rectangle bounds = RowBounds("Row_1_2");
        var middle       = new Point(bounds.X + (bounds.Width / 2), bounds.Y + (bounds.Height / 2));
        Mouse.MoveTo(middle);
        Mouse.Down(MouseButton.Left);
        try
        {
            InvokeRowButton("Row_1_7", "DeleteButton");
            App.WaitForGone("Row_1_7");
            AppDriver.AssertHolds(() => App.Find("Row_1_2").BoundingRectangle.Contains(middle), TimeSpan.FromMilliseconds(500), () => "The load moved the row from under the pointer.");
        }
        finally
        {
            Mouse.Up(MouseButton.Left);
        }

        WaitForReader();
    }

    /// <summary>
    /// The real pointer on a row, then a real click on its Delete button, moves the thread to the trash. In the
    /// split row template and in the list row template.
    /// </summary>
    [TestMethod]
    public void HoverDeleteWithRealMouse()
    {
        foreach (string row in (string[])["Row_1_7", "Row_1_8"])
        {
            if (row == "Row_1_8")
            {
                App.WaitForGone("UndoToast");
                App.SetViewMode("List");
                App.WaitForGone("Main.ReaderColumn");
            }

            Rectangle bounds = RowBounds(row);
            App.EnsureForeground();
            Point middle = new(bounds.X + (bounds.Width / 2), bounds.Y + (bounds.Height / 2));
            Rectangle delete = Rectangle.Empty;
            AppDriver.WaitUntil(
                () =>
                {
                    AppDriver.Hover(middle);
                    return AppDriver.TryWaitUntil(() => !(delete = Button(row, "DeleteButton")?.BoundingRectangle ?? Rectangle.Empty).IsEmpty
                        && AppDriver.HasMark(() => Button(row, "DeleteButton")?.BoundingRectangle ?? Rectangle.Empty), TimeSpan.FromMilliseconds(200));
                },
                AppDriver.DefaultTimeout,
                () => $"The strip of {row} does not show under the pointer.");
            AppDriver.WaitForSteadyPixels(() => Button(row, "DeleteButton")?.BoundingRectangle ?? Rectangle.Empty);

            App.Click(new Point(delete.X + (delete.Width / 2), delete.Y + (delete.Height / 2)));
            App.WaitForGone(row);
            Assert.AreEqual("Moved to trash", App.WaitForText("UndoToast"));
            Assert.IsNull(App.TryFind("Page.Thread"), "The click on Delete opened the row.");
        }
    }

    /// <summary>
    /// In the split view, Delete of the open thread opens the row that takes its place in the reader.
    /// </summary>
    [TestMethod]
    public void SplitDeleteOpensNextInReader()
    {
        List<string> rows = [.. ListOrder().Where(id => id.StartsWith("Row_", StringComparison.Ordinal))];
        int at            = rows.IndexOf("Row_1_7");
        string next       = rows[at + 1];
        ClickRow("Row_1_7");
        App.Find("ReaderMessage_7");

        App.Type(VirtualKeyShort.DELETE);
        App.WaitForGone("Row_1_7");
        App.Find("ReaderMessage_" + next[(next.LastIndexOf('_') + 1)..]);
        AppDriver.WaitUntil(() => App.TryFind(next)?.Patterns.SelectionItem.Pattern.IsSelected.Value == true, AppDriver.DefaultTimeout,
            () => $"{next} is not selected.");
    }

    // Clicks the middle of a row with the real mouse, as a person does. In the split view the hover strip sits on the
    // first line, so the middle opens the row.
    private void ClickRow(string rowId)
    {
        Rectangle bounds = RowBounds(rowId);
        App.Click(new Point(bounds.X + (bounds.Width / 2), bounds.Y + (bounds.Height / 2)));
    }

    // The screen bounds of a row, once the row shows. Right after the start, a found row can still have empty bounds.
    private Rectangle RowBounds(string rowId)
    {
        App.Find(rowId).Patterns.ScrollItem.Pattern.ScrollIntoView();
        Rectangle bounds = Rectangle.Empty;
        AppDriver.WaitUntil(() => !(bounds = App.Find(rowId).BoundingRectangle).IsEmpty, AppDriver.DefaultTimeout, () => $"{rowId} has no bounds.");
        return App.WaitForSteadyBounds(rowId);
    }

    // A short wait: the bug leaves the reader closed, and a second click must not be needed.
    private void WaitForReader() =>
        AppDriver.WaitUntil(() => SafeText(App.TryFind("ReaderSubject")).Length > 0, TimeSpan.FromSeconds(5), () => "One click did not open the row.");

    private static string SafeText(AutomationElement? element) => element?.Properties.Name.ValueOrDefault ?? "";

    /// <summary>
    /// An action that keeps its row (S pins) must not make a later view open a row by itself.
    /// </summary>
    [TestMethod]
    public void PinThenOtherViewOpensNothing()
    {
        App.DoneRow("Row_1_7");
        App.WaitForGone("Row_1_7");
        AutomationElement row = App.Find("Row_1_6");
        row.Patterns.SelectionItem.Pattern.Select();
        row.Focus();
        App.WaitForText("ReaderSubject");

        App.Type(VirtualKeyShort.KEY_S);
        AppDriver.WaitUntil(() => IsBetween("Row_1_6", "Section_pinned", "Section_priority"), AppDriver.DefaultTimeout, () => "S did not pin.");

        Navigate("NavDone");
        App.Find("Row_1_7");
        AppDriver.AssertHolds(() => App.TryFind("ReaderSubject") is null, TimeSpan.FromSeconds(1), () => "Done opened a row by itself.");
    }

    /// <summary>
    /// The pointer on a row shows its strip: Done first, as Spark's check on hover, then the order of the user:
    /// Mark as priority, Mark as unread, Pin, Change label, Delete, Snooze.
    /// </summary>
    [TestMethod]
    public void HoverStripOrder()
    {
        HoverCarol();

        AutomationElement row = App.Find("Row_1_6");
        string[] order        = ["DoneRowButton", "PriorityButton", "ReadButton", "PinButton", "LabelButton", "DeleteButton", "SnoozeButton"];
        Rectangle[] boxes     = [.. order.Select(id => row.FindFirstDescendant(cf => cf.ByAutomationId(id))?.BoundingRectangle ?? Rectangle.Empty)];
        for (int i = 0; i < order.Length; i++)
        {
            Assert.IsFalse(boxes[i].IsEmpty, $"The row has no {order[i]}.");
            Assert.IsTrue(i == 0 || boxes[i].Left > boxes[i - 1].Left, $"{order[i]} is not right of {order[i - 1]}: {string.Join(", ", boxes.Select(box => box.Left))}.");

            // Split view: the strip sits on the first line, so the subject and snippet lines stay free to click.
            Rectangle line = row.BoundingRectangle;
            Assert.IsTrue(boxes[i].Top + (boxes[i].Height / 2) < line.Top + (line.Height * 0.4), $"{order[i]} {boxes[i]} is not on the first line of the row {line}.");

            // The 24 px buttons are square, not cut by the 20 px line.
            Assert.IsTrue(boxes[i].Height >= boxes[i].Width - 1, $"{order[i]} {boxes[i]} is cut.");
        }

        WaitForName("DoneRowButton", "Done");
        WaitForName("PriorityButton", "Mark as priority");
        WaitForName("ReadButton", "Mark as read");
        WaitForName("LabelButton", "Change label");
        WaitForName("DeleteButton", "Delete");
        WaitForName("SnoozeButton", "Snooze");

        // The screenshots of the report, in the light and the dark theme, only when a report asks for them.
        if (Environment.GetEnvironmentVariable("MAIL_SCREENSHOT_DIR") is { Length: > 0 })
        {
            foreach (string theme in (string[])["light", "dark"])
            {
                App.DisposeAsync().AsTask().GetAwaiter().GetResult();
                _app = AppDriver.Start(true, null, "--theme", theme);
                App.EnsureForeground();
                HoverCarol();
                App.Screenshot($"InboxTests-hover-{theme}.png");
            }
        }
    }

    /// <summary>
    /// A real hover on the Priority block header shows "Mark all as done" at its right end.
    /// </summary>
    [TestMethod]
    public void PriorityHeaderSweepHasText()
    {
        AutomationElement header = App.Find("Card_priority");
        AutomationElement sweep  = App.Find("CardSweep_priority");
        Rectangle box            = header.BoundingRectangle;
        AppDriver.WaitUntil(
            () =>
            {
                AppDriver.Hover(new Point(box.Left + (box.Width / 3), box.Bottom - 8));
                return AppDriver.TryWaitUntil(() => AppDriver.HasMark(() => sweep.BoundingRectangle), TimeSpan.FromMilliseconds(200));
            },
            AppDriver.DefaultTimeout, () => "Mark all as done does not show on the Priority header.");

        // The block header has no inset at the right, so the button ends at the right edge of the block, as "…" of New senders.
        double scale = App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;
        Rectangle row = App.Find("Row_1_3").BoundingRectangle;
        Assert.AreEqual(row.Right, sweep.BoundingRectangle.Right, 4 * scale, $"Mark all as done {sweep.BoundingRectangle} does not end at the right edge of the block {row}.");
        Assert.IsNotNull(sweep.FindFirstDescendant(cf => cf.ByName("Mark all as done")), "The control has no text 'Mark all as done'.");
    }

    /// <summary>
    /// A real hover on a date header shows "Mark all as done" at its right end, on the right edge of the rows, as on
    /// the Priority header.
    /// </summary>
    [TestMethod]
    public void DateHeaderSweepEndsOnRightEdge()
    {
        AutomationElement header = App.Find("DateGroup_Today");
        AutomationElement sweep  = App.Find("Sweep_Today");
        Rectangle box            = header.BoundingRectangle;
        AppDriver.WaitUntil(
            () =>
            {
                AppDriver.Hover(new Point(box.Left + (box.Width / 3), box.Bottom - 8));
                return AppDriver.TryWaitUntil(() => AppDriver.HasMark(() => sweep.BoundingRectangle), TimeSpan.FromMilliseconds(200));
            },
            AppDriver.DefaultTimeout, () => "Mark all as done does not show on the Today header.");

        double scale = App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;
        Rectangle row = App.Find("Row_1_3").BoundingRectangle;
        Assert.AreEqual(row.Right, sweep.BoundingRectangle.Right, 4 * scale, $"Mark all as done {sweep.BoundingRectangle} does not end at the right edge of the rows {row}.");
    }

    /// <summary>
    /// A real hover on the Newsletters row turns its icon into the sweep button, in the same circle. The chevron at
    /// the right stays. A click on the sweep marks the bundle as done, with undo.
    /// </summary>
    [TestMethod]
    public void BundleSweepOnLeftChevronStays()
    {
        AutomationElement bundle = App.Find("Bundle_newsletters");
        bundle.Patterns.ScrollItem.Pattern.ScrollIntoView();
        Rectangle row = App.WaitForSteadyBounds("Bundle_newsletters");
        AutomationElement sweep = App.Find("CardSweep_newsletters");
        AppDriver.WaitUntil(
            () =>
            {
                AppDriver.Hover(new Point(row.Left + (row.Width / 2), row.Top + (row.Height / 2)));
                return AppDriver.TryWaitUntil(() => AppDriver.HasMark(() => sweep.BoundingRectangle), TimeSpan.FromMilliseconds(200));
            },
            AppDriver.DefaultTimeout, () => "The sweep does not show on the Newsletters row.");

        Rectangle icon = App.Find("BundleIcon_newsletters").BoundingRectangle;
        Rectangle box  = sweep.BoundingRectangle;
        Assert.IsTrue(Math.Abs(box.Left - icon.Left) <= 1 && Math.Abs(box.Top - icon.Top) <= 1 && Math.Abs(box.Width - icon.Width) <= 1 && Math.Abs(box.Height - icon.Height) <= 1,
            $"The sweep {box} is not on the icon {icon}.");
        // The area is read per monitor DPI aware inside HasMark, as the capture has physical pixels.
        Rectangle Chevron()
        {
            Rectangle bounds = App.Find("Bundle_newsletters").BoundingRectangle;
            double scale     = App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;
            return new((int)(bounds.Right - (40 * scale)), bounds.Top + (bounds.Height / 2) - (int)(8 * scale), (int)(28 * scale), (int)(16 * scale));
        }

        Assert.IsTrue(AppDriver.HasMark(Chevron), "The chevron does not show while the pointer is on the row.");

        Mouse.Click(new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2)));
        App.Find("UndoToast");
        App.WaitForGone("Bundle_newsletters");
    }

    /// <summary>
    /// A selected row shows no selection pill: the strip at its left edge has the tint of the row.
    /// </summary>
    [TestMethod]
    public void NoSelectionPillOnRows()
    {
        ClickRow("Row_1_6");
        AppDriver.WaitUntil(() => IsSelected("Row_1_6"), AppDriver.DefaultTimeout, () => "Carol is not selected.");
        Mouse.MoveTo(App.Find("Minimize").BoundingRectangle.Location);

        string failure = "";
        AppDriver.WaitUntil(() => (failure = DpiAware(Check)).Length == 0, TimeSpan.FromSeconds(3), () => failure);

        string Check()
        {
            Rectangle row     = App.Find("Row_1_6").BoundingRectangle;
            Rectangle window  = App.MainWindow.BoundingRectangle;
            using Bitmap shot = FlaUI.Core.Capturing.Capture.Rectangle(window).Bitmap;
            int middle        = row.Top + (row.Height / 2);
            Color tint        = shot.GetPixel(row.Left + 3 - window.Left, middle - (row.Height / 3) - window.Top);
            for (int x = row.Left + 1; x <= row.Left + 4; x++)
            {
                for (int y = middle - 10; y <= middle + 10; y++)
                {
                    Color pixel = shot.GetPixel(x - window.Left, y - window.Top);
                    if (Math.Abs(pixel.R - tint.R) > 6 || Math.Abs(pixel.G - tint.G) > 6 || Math.Abs(pixel.B - tint.B) > 6)
                    {
                        return $"The left edge of the row has {pixel} at ({x}, {y}), the row tint is {tint}.";
                    }
                }
            }

            return "";
        }
    }

    /// <summary>
    /// The Pinned view shows the pin mark on every row, in the split view and in list mode, also for a thread that
    /// got an unstarred reply after the pin.
    /// </summary>
    [TestMethod]
    public void PinnedViewRowsShowPinMark()
    {
        PinCarolThenReply();
        string newest = CarolRow();
        foreach (string mode in (string[])["Split", "List"])
        {
            if (mode == "List")
            {
                App.SetViewMode("List");
                App.WaitForGone("Main.ReaderColumn");
            }

            Navigate("NavPinned");
            AppDriver.WaitUntil(() => Rows().Count == 2, AppDriver.DefaultTimeout, () => $"{mode}: Pinned lists {string.Join(", ", Rows().Select(Id))}.");
            foreach (AutomationElement row in Rows())
            {
                Assert.IsTrue(HasPinMark(row), $"{mode}: {Id(row)} has no pin mark in Pinned.");
            }

            // Carol's row is her newest message, the unstarred reply of today, not the older starred one.
            AutomationElement carol = Rows().First(row => row.Name.Contains("Carol White", StringComparison.Ordinal));
            Assert.AreNotEqual("Row_1_6", Id(carol), $"{mode}: Pinned shows Carol's older starred message.");
            Assert.AreEqual(newest, Id(carol), $"{mode}: Carol's Pinned row is not the row of her newest message in the Smart Inbox.");

            Navigate("NavSmart");
            App.Find("Card_pinned");
        }
    }

    /// <summary>
    /// Every row of the Pinned block of the Smart Inbox shows the pin mark. A thread stays pinned when an unstarred
    /// reply comes after the pin, as pin state is per thread.
    /// </summary>
    [TestMethod]
    public void PinnedBlockRowsShowPinMark()
    {
        PinCarolThenReply();
        AppDriver.WaitUntil(() => IsBetween(CarolRow(), "Section_pinned", "Section_priority"), AppDriver.DefaultTimeout,
            () => $"Carol is not in the Pinned block: {string.Join(", ", ListOrder())}.");
        List<string> order = ListOrder();
        int priority       = order.IndexOf("Section_priority");
        foreach (string id in order.Take(priority).Where(id => id.StartsWith("Row_", StringComparison.Ordinal)))
        {
            Assert.IsTrue(HasPinMark(App.Find(id)), $"{id} has no pin mark in the Pinned block.");
        }
    }

    /// <summary>
    /// The real pointer on a row shows Done in its strip, and a real click on it marks the row as done.
    /// </summary>
    [TestMethod]
    public void HoverDoneMarksDone()
    {
        HoverCarol();
        Rectangle done = Button("Row_1_6", "DoneRowButton")?.BoundingRectangle ?? Rectangle.Empty;
        Assert.IsFalse(done.IsEmpty, "The strip has no Done.");

        App.Click(new Point(done.X + (done.Width / 2), done.Y + (done.Height / 2)));
        App.WaitForGone("Row_1_6");
        Navigate("NavDone");
        App.Find("Row_1_6");
    }

    /// <summary>
    /// The pin mark draws the whole pin, needle included. PinFill (E841) drew only the holder, so the bottom-left
    /// corner of the mark stayed empty. Light and dark, with screenshots.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task PinMarkDrawsWholePin()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            App.EnsureForeground();
            InvokeRowButton("Row_1_6", "PinButton");
            AppDriver.WaitUntil(() => HasPinMark(App.Find("Row_1_6")), AppDriver.DefaultTimeout, () => $"{theme}: Carol has no pin mark.");
            Mouse.Position = new Point(0, 0);
            AppDriver.WaitForSteadyPixels(() => App.Find("Row_1_6").BoundingRectangle);

            // The needle of the pin reaches the bottom-left quarter of the glyph box.
            AutomationElement mark = App.Find("Row_1_6").FindFirstDescendant(cf => cf.ByAutomationId("PinMark"))!;
            bool needle            = AppDriver.HasMark(() =>
            {
                Rectangle box = mark.BoundingRectangle;
                int quarter   = Math.Max(2, box.Width / 4);
                return new Rectangle(box.Left, box.Bottom - quarter, quarter, quarter);
            });
            Assert.IsTrue(needle, $"{theme}: the pin mark {mark.BoundingRectangle} has no needle.");
            App.Screenshot($"task-9-pin-{theme}.png");
        }
    }

    // Pins Carol, then her unstarred reply comes in, as a sync after the pin.
    private void PinCarolThenReply()
    {
        InvokeRowButton("Row_1_6", "PinButton");
        AppDriver.WaitUntil(() => IsBetween("Row_1_6", "Section_pinned", "Section_priority"), AppDriver.DefaultTimeout, () => "Carol did not move to Pinned.");
        App.LaunchAgain("--new-mail", "1");
        AppDriver.WaitUntil(() => App.TryFind("Row_1_6") is null, AppDriver.DefaultTimeout, () => "The reply of Carol did not come.");
    }

    // The row of Carol's thread: the row of her newest message.
    private string CarolRow() =>
        ListOrder().FirstOrDefault(id => id.StartsWith("Row_1_", StringComparison.Ordinal) && App.TryFind(id)?.Name.Contains("Carol White", StringComparison.Ordinal) == true) ?? "";

    private List<AutomationElement> Rows() =>
        [.. App.Find("SmartInboxList").FindAllDescendants().Where(element => element.Properties.AutomationId.ValueOrDefault?.StartsWith("Row_", StringComparison.Ordinal) == true)];

    private static string Id(AutomationElement element) => element.Properties.AutomationId.ValueOrDefault ?? "";

    // Runs a pixel check per monitor DPI aware, so the bounds are the physical pixels of the capture.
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

    private static bool HasPinMark(AutomationElement row) =>
        row.FindFirstDescendant(cf => cf.ByAutomationId("PinMark")) is { } mark && !mark.Properties.IsOffscreen.ValueOrDefault && !mark.BoundingRectangle.IsEmpty;

    // Puts the real pointer on the middle of the row of Carol and waits until her strip shows: the pin glyph appears
    // in the place of the button, which is empty while the strip is hidden.
    private void HoverCarol()
    {
        Rectangle bounds = RowBounds("Row_1_6");
        App.EnsureForeground();
        Assert.IsFalse(AppDriver.HasMark(Pin), "The pin glyph shows before the pointer is on the row.");

        // A reload can make a new row under a still pointer, so each try moves the pointer again.
        Point middle = new(bounds.X + (bounds.Width / 2), bounds.Y + (bounds.Height / 2));
        AppDriver.WaitUntil(
            () =>
            {
                AppDriver.Hover(middle);
                return AppDriver.TryWaitUntil(() => AppDriver.HasMark(Pin), TimeSpan.FromMilliseconds(200));
            },
            AppDriver.DefaultTimeout,
            () => $"The strip of Carol does not show under the pointer. Pointer {Mouse.Position}, row {bounds}, pin {Pin()}.");

        // The fade of the strip ends at full opacity.
        AppDriver.WaitForSteadyPixels(Pin);

        Rectangle Pin() => Button("Row_1_6", "PinButton")?.BoundingRectangle ?? Rectangle.Empty;
    }

    /// <summary>
    /// Over "Sign in again" of the sync error bar the pointer is the hand, over a row it is the arrow.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task HyperlinkButtonShowsHandCursor()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--auth-error", "1");
        AutomationElement link = App.Find("SignInAgainButton_1");
        App.Find("Row_1_6");
        AppDriver.WaitForSteadyBounds(link);
        App.EnsureForeground();

        Rectangle bounds = link.BoundingRectangle;
        AppDriver.Hover(new Point(bounds.X + (bounds.Width / 2), bounds.Y + (bounds.Height / 2)));
        AppDriver.WaitForCursor(AppDriver.HandCursor, "Sign in again");
        Rectangle row = App.Find("Row_1_6").BoundingRectangle;
        AppDriver.Hover(new Point(row.X + (row.Width / 3), row.Y + (row.Height / 2)));
        AppDriver.WaitForCursor(AppDriver.ArrowCursor, "the row of Carol");
    }

    /// <summary>
    /// Mark as priority moves a People row into the Priority block. Remove priority moves it back.
    /// </summary>
    [TestMethod]
    public void HoverPriorityMovesToPriorityBlock()
    {
        InvokeRowButton("Row_1_6", "PriorityButton");
        AppDriver.WaitUntil(() => InPriorityBlock("Row_1_6"), AppDriver.DefaultTimeout, () => "Carol did not move to Priority.");
        AppDriver.WaitUntil(() => Button("Row_1_6", "PriorityButton")?.Name == "Remove priority", AppDriver.DefaultTimeout,
            () => "The button does not say Remove priority.");

        InvokeRowButton("Row_1_6", "PriorityButton");
        AppDriver.WaitUntil(() => !InPriorityBlock("Row_1_6") && App.TryFind("Row_1_6") is not null, AppDriver.DefaultTimeout,
            () => "Carol did not move back.");
    }

    /// <summary>
    /// The unread dot of a row sits inside the row highlight, 8 epx in, and ends at least 4 epx before the avatar
    /// (its ring with two accounts): ink shows between those edges and none in the gaps.
    /// </summary>
    [TestMethod]
    public void DotSitsInsideHighlight()
    {
        Assert.IsTrue(IsUnread("Row_1_6"), "Carol does not start unread.");
        App.Find("Row_1_6").Patterns.ScrollItem.Pattern.ScrollIntoView();
        App.WaitForSteadyBounds("Row_1_6");
        string all = "";

        // The bounds are read inside the DPI-aware capture, so they are in the physical pixels of the screenshot.
        Rectangle Area(int part)
        {
            double scale     = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
            Rectangle row    = App.Find("Row_1_6").BoundingRectangle;
            Rectangle avatar = (App.TryFind("AvatarRing_1_6") ?? App.Find("Avatar_1_6")).BoundingRectangle;
            int inset        = row.Left + (int)Math.Round(8 * scale);
            int gap          = avatar.Left - (int)Math.Round(4 * scale);
            all              = $"row {row}, avatar {avatar}, scale {scale}";
            return part switch
            {
                0 => new Rectangle(inset - 1, avatar.Top, gap - inset + 1, avatar.Height),
                1 => new Rectangle(row.Left + 2, avatar.Top, inset - row.Left - 3, avatar.Height),
                _ => new Rectangle(gap + 2, avatar.Top, avatar.Left - gap - 3, avatar.Height),
            };
        }

        Assert.IsTrue(AppDriver.HasMark(() => Area(0)), $"No dot between the inset and the gap: {all}.");
        Assert.IsFalse(AppDriver.HasMark(() => Area(1)), $"The dot is in the 8 epx inset: {all}.");
        Assert.IsFalse(AppDriver.HasMark(() => Area(2)), $"The dot is less than 4 epx from the avatar: {all}.");
    }

    /// <summary>
    /// Mark as read makes an unread row read, and the same button then says Mark as unread. Mark as unread makes the
    /// read row unread again: the row says Unread, and the button says Mark as read.
    /// </summary>
    [TestMethod]
    public void HoverReadTogglesUnread()
    {
        Assert.IsTrue(IsUnread("Row_1_6"), "Carol does not start unread.");
        _ = RowBounds("Row_1_6");
        Assert.IsTrue(HasDot("Row_1_6"), "Carol starts without the unread dot.");
        Assert.AreEqual(600, SenderWeight("Row_1_6"), "Carol starts with a sender that is not bold.");

        InvokeRowButton("Row_1_6", "ReadButton");
        AppDriver.WaitUntil(() => App.TryFind("Row_1_6") is not null && !IsUnread("Row_1_6"), AppDriver.DefaultTimeout, () => "Carol did not turn read.");
        AppDriver.WaitUntil(() => Button("Row_1_6", "ReadButton")?.Name == "Mark as unread", AppDriver.DefaultTimeout,
            () => "The button does not say Mark as unread.");
        AppDriver.WaitUntil(() => !HasDot("Row_1_6"), AppDriver.DefaultTimeout, () => "The unread dot still shows.");
        Assert.AreEqual(400, SenderWeight("Row_1_6"), "The sender is still bold.");

        InvokeRowButton("Row_1_6", "ReadButton");
        AppDriver.WaitUntil(() => IsUnread("Row_1_6"), AppDriver.DefaultTimeout, () => "Carol did not turn unread.");
        AppDriver.WaitUntil(() => Button("Row_1_6", "ReadButton")?.Name == "Mark as read", AppDriver.DefaultTimeout,
            () => "The button does not say Mark as read.");
        AppDriver.WaitUntil(HasDotAgain, AppDriver.DefaultTimeout, () => "The unread dot does not show.");
        Assert.AreEqual(600, SenderWeight("Row_1_6"), "The sender is not bold.");

        bool HasDotAgain() => HasDot("Row_1_6");
    }

    /// <summary>
    /// A click on Mark as unread in the strip reloads the row under the pointer. A move of one pixel then shows the
    /// strip again, as the pointer is still on the row.
    /// </summary>
    [TestMethod]
    public void HoverStripShowsAgainAfterReloadUnderPointer()
    {
        InvokeRowButton("Row_1_6", "ReadButton");
        AppDriver.WaitUntil(() => App.TryFind("Row_1_6") is not null && !IsUnread("Row_1_6"), AppDriver.DefaultTimeout, () => "Carol did not turn read.");
        HoverCarol();

        Rectangle read = Button("Row_1_6", "ReadButton")!.BoundingRectangle;
        App.Click(new Point(read.X + (read.Width / 2), read.Y + (read.Height / 2)));
        AppDriver.WaitUntil(() => IsUnread("Row_1_6"), AppDriver.DefaultTimeout, () => "Carol did not turn unread.");

        // The reload of the row can take the strip away first; the move of one pixel must bring it back.
        AppDriver.TryWaitUntil(() => !AppDriver.HasMark(Pin), TimeSpan.FromMilliseconds(500));

        AppDriver.Hover(new Point(Mouse.Position.X + 1, Mouse.Position.Y));
        AppDriver.WaitUntil(() => AppDriver.HasMark(Pin), TimeSpan.FromSeconds(3), () => "The strip does not show after a move of one pixel.");

        Rectangle Pin() => Button("Row_1_6", "PinButton")?.BoundingRectangle ?? Rectangle.Empty;
    }

    // The unread dot is a shape, which UI Automation does not see. So the test reads the pixels of the dot column, left
    // of the avatar ring.
    private bool HasDot(string rowId)
    {
        string avatarId = $"Avatar_1_{rowId["Row_1_".Length..]}";
        return AppDriver.HasMark(() =>
        {
            Rectangle avatar = App.Find(avatarId).BoundingRectangle;
            Rectangle row    = App.Find(rowId).BoundingRectangle;
            int gap          = avatar.Width / 8;
            return new Rectangle(row.Left + 2, avatar.Top, avatar.Left - row.Left - 2 - (2 * gap), avatar.Height);
        });
    }

    // The font weight of the sender name of a row, from the Text pattern: 600 bold (semibold), 400 normal.
    private int SenderWeight(string rowId)
    {
        AutomationElement sender = App.Find(rowId).FindFirstDescendant(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Text).And(cf.ByName("Carol White")))
            ?? throw new AssertFailedException("The row has no sender text.");
        return Convert.ToInt32(sender.Patterns.Text.Pattern.DocumentRange.GetAttributeValue(App.Automation.TextAttributeLibrary.FontWeight), System.Globalization.CultureInfo.InvariantCulture);
    }

    private bool IsUnread(string rowId) => App.TryFind(rowId)?.Name.StartsWith("Unread, ", StringComparison.Ordinal) == true;

    /// <summary>
    /// Change label opens the label picker of the command bar for its row. A label moves that row.
    /// </summary>
    [TestMethod]
    public void HoverChangeLabelOpensPicker()
    {
        InvokeRowButton("Row_1_7", "LabelButton");
        App.Find("Command_Label_Blocked");
        App.Find("CommandBar.Input").AsTextBox().Text = "clie";
        AppDriver.WaitUntil(() => App.TryFind("Command_Label_Blocked") is null, AppDriver.DefaultTimeout, () => "The picker did not filter.");
        App.Type(VirtualKeyShort.RETURN);

        App.WaitForGone("Row_1_7");
        App.Find("UndoToast", "Moved to Work/Clients");
    }

    /// <summary>
    /// After a sync (syncing, then idle) no text says "Updated" or "Syncing", and the status line is gone.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task NoSyncStatusText()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--sync-idle", "1"]);
        App.Find("Row_1_6");
        AppDriver.AssertHolds(() => App.TryFind("SyncStatus") is null, TimeSpan.FromSeconds(1.5), () => "The status line still shows.");
        string[] texts = [.. App.MainWindow.FindAllDescendants(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Text))
            .Select(element => element.Properties.Name.ValueOrDefault ?? "")
            .Where(name => name.StartsWith("Updated", StringComparison.Ordinal) || name.StartsWith("Syncing", StringComparison.Ordinal))];
        Assert.AreEqual(0, texts.Length, $"Status text shows: {string.Join(", ", texts)}");
    }

    // Waits until a button of the strip of Carol has the name. A load can make her row again.
    private void WaitForName(string buttonId, string name) =>
        AppDriver.WaitUntil(() => Button("Row_1_6", buttonId)?.Name == name, AppDriver.DefaultTimeout,
            () => $"{buttonId} is '{Button("Row_1_6", buttonId)?.Name}', not '{name}'.");

    // A button of the strip of a row, or null.
    private AutomationElement? Button(string rowId, string buttonId) =>
        App.TryFind(rowId)?.FindFirstDescendant(cf => cf.ByAutomationId(buttonId));

    // True when the row sits in the Priority block: after its header and before the first date group.
    private bool InPriorityBlock(string rowId)
    {
        List<string> order = ListOrder();
        int row            = order.IndexOf(rowId);
        int firstDate      = order.FindIndex(id => id.StartsWith("DateGroup_", StringComparison.Ordinal));
        return row > order.IndexOf("Section_priority") && row < firstDate;
    }

    // Invokes a quick action of a row. The buttons are in the tree also while the pointer is not on the row.
    private void InvokeRowButton(string rowId, string buttonId)
    {
        AutomationElement row = App.Find(rowId);
        AutomationElement? button = null;
        AppDriver.WaitUntil(() => (button = row.FindFirstDescendant(cf => cf.ByAutomationId(buttonId))) is not null, AppDriver.DefaultTimeout,
            () => $"{rowId} has no {buttonId}.");
        button!.Patterns.Invoke.Pattern.Invoke();
    }

    // Sets the category of the sender of a row through More of the top bar.
    private void SetCategory(string rowId, string itemId)
    {
        App.Find(rowId).Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        App.Find("TopBar.More").Patterns.Invoke.Pattern.Invoke();
        App.Find("MenuSender").Patterns.ExpandCollapse.Pattern.Expand();
        App.Find(itemId).Patterns.Invoke.Pattern.Invoke();
        App.WaitForGone(itemId);
    }

    /// <summary>
    /// With many senders, the sender line of the Notifications row stays one line inside the row in list mode and
    /// in the split view at the window's narrow width. The line ends inside the row's text area, some senders hide,
    /// and the last name that shows ends with "…": it is narrower than a whole name of the same length. Takes the
    /// screenshot of the cut line.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task BundleSenderLineEllipsis()
    {
        await App.DisposeAsync();
        _app         = AppDriver.Start(true, null, "--seed-notifications", "12");
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.ResizeWindow((int)(1000 * scale), (int)(820 * scale));
        foreach (bool list in (bool[])[false, true])
        {
            if (list)
            {
                App.SetViewMode("List");
                App.WaitForGone("Main.ReaderColumn");
            }

            AutomationElement row = App.Find("Bundle_notifications");
            row.Patterns.ScrollItem.Pattern.ScrollIntoView();
            AppDriver.WaitForSteadyBounds(row);
            Rectangle line  = App.Find("BundleSenders_notifications").BoundingRectangle;
            Rectangle box   = row.BoundingRectangle;
            Rectangle title = App.Find("Section_notifications").BoundingRectangle;
            Assert.IsTrue(line.Right <= box.Right - (28 * scale), $"The sender line {line} runs past the row {box}.");
            Assert.IsTrue(line.Height <= 24 * scale, $"The sender line {line} is more than one line.");
            Assert.IsTrue(title.Right <= box.Right, $"The title {title} runs past the row {box}.");

            // The names are "Alerts 0" to "Alerts 11", newest first, so the names that show have one digit.
            List<Rectangle> names = [.. App.Find("BundleSenders_notifications")
                .FindAllDescendants(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Text))
                .Where(text => (text.Properties.Name.ValueOrDefault ?? "").StartsWith("Alerts ", StringComparison.Ordinal) && !text.BoundingRectangle.IsEmpty && text.BoundingRectangle.Width > 0)
                .Select(text => text.BoundingRectangle)];
            string widths = string.Join(", ", names.Select(name => name.Width));
            Assert.IsTrue(names.Count >= 2 && names.Count < 12, $"{names.Count} names show: {widths}.");
            Assert.IsTrue(names[^1].Width < names[0].Width - (4 * scale), $"The last name that shows is whole, with no \u2026: {widths}.");
        }

        App.Screenshot("task-8-bundle-ellipsis.png");
    }

    /// <summary>
    /// The Notifications page lists its rows newest first by the time Gmail received them: MyChart (received
    /// 09:50, Date header 12:50), then "Alerts 0" (07:30), "Alerts 1" and "Alerts 2", a minute apart.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task BundlePageNewestFirst()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--seed-v7", "--seed-notifications", "3");
        AutomationElement bundle = App.Find("Bundle_notifications");
        bundle.Patterns.ScrollItem.Pattern.ScrollIntoView();
        App.WaitForSteadyBounds("Bundle_notifications");
        Mouse.Click(App.Find("Bundle_notifications").GetClickablePoint());
        AutomationElement page = App.Find("Page.Bundle_notifications");
        List<AutomationElement> rows = [];
        AppDriver.WaitUntil(() => (rows = [.. page.FindAllDescendants().Where(element => element.Properties.AutomationId.ValueOrDefault?.StartsWith("Row_", StringComparison.Ordinal) == true)]).Count >= 4,
            AppDriver.DefaultTimeout, () => $"The page lists {rows.Count} rows.");
        int Position(string sender) => rows.FindIndex(row => row.FindFirstDescendant(cf => cf.ByName(sender)) is not null);
        int[] order  = [Position("MyChart"), Position("Alerts 0"), Position("Alerts 1"), Position("Alerts 2")];
        string shown = string.Join(", ", order);
        Assert.IsTrue(order[0] >= 0 && order[0] < order[1] && order[1] < order[2] && order[2] < order[3], $"The positions are {shown}.");
    }

    /// <summary>
    /// In the split view the list starts at its minimum width; at the narrowest window the title and the count of
    /// the Notifications row fit inside the row, before its chevron.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task BundleTitleTrims()
    {
        await App.DisposeAsync();
        _app         = AppDriver.Start(true, null, "--seed-notifications", "12");
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.ResizeWindow((int)(600 * scale), (int)(700 * scale));
        App.WaitForSteadyBounds("Main.Island");
        AutomationElement row = App.Find("Bundle_notifications");
        row.Patterns.ScrollItem.Pattern.ScrollIntoView();
        AppDriver.WaitForSteadyBounds(row);
        Rectangle box   = row.BoundingRectangle;
        Rectangle title = App.Find("Section_notifications").BoundingRectangle;
        Rectangle count = row.FindAllDescendants(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Text))
            .Select(text => text.BoundingRectangle)
            .Where(rect => !rect.IsEmpty && rect != title && Math.Abs(rect.Top + (rect.Height / 2) - (title.Top + (title.Height / 2))) <= 4)
            .MaxBy(rect => rect.Right);
        Assert.IsFalse(count.IsEmpty, "The row shows no count.");
        Assert.IsTrue(title.Right <= count.Left && count.Right <= box.Right - (28 * scale), $"The title {title} and count {count} do not fit in the row {box}.");
    }

    /// <summary>
    /// In the split view at the narrowest list, a sender of over 120 characters trims, and the time of its row
    /// shows whole inside the row.
    /// </summary>
    [TestMethod]
    public void SplitTimeStaysVisible()
    {
        List<string> before = ListOrder();
        App.LaunchAgain("--new-mail-kind", "longsender");
        string id = "";
        AppDriver.WaitUntil(() => (id = ListOrder().Except(before).FirstOrDefault(row => row.StartsWith("Row_", StringComparison.Ordinal)) ?? "") != "",
            AppDriver.DefaultTimeout, () => "The mail of the long sender did not come.");
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.ResizeWindow((int)(600 * scale), (int)(700 * scale));
        App.WaitForSteadyBounds("Main.Island");
        AutomationElement row = App.Find(id);
        row.Patterns.ScrollItem.Pattern.ScrollIntoView();
        AppDriver.WaitForSteadyBounds(row);
        Rectangle box = row.BoundingRectangle;
        AutomationElement[] texts = row.FindAllDescendants(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Text));
        AutomationElement sender  = texts.First(text => text.Name.StartsWith("Long Sender", StringComparison.Ordinal));
        Rectangle name            = sender.BoundingRectangle;
        Rectangle time            = texts
            .Where(text => text != sender && !text.BoundingRectangle.IsEmpty && Math.Abs(text.BoundingRectangle.Top - name.Top) <= 6)
            .Select(text => text.BoundingRectangle)
            .MaxBy(rect => rect.Right);
        Assert.IsFalse(time.IsEmpty, "The row shows no time.");
        Assert.IsTrue(time.Left >= name.Right && time.Right <= box.Right, $"The time {time} is not whole in the row {box} after the sender {name}.");
    }

    // Selects a view in the navigation pane.
    private void Navigate(string navId)
    {
        AutomationElement item = App.Find(navId);
        if (item.Patterns.Invoke.IsSupported)
        {
            item.Patterns.Invoke.Pattern.Invoke();
        }
        else
        {
            item.Patterns.SelectionItem.Pattern.Select();
        }
    }

    // True when the row shows below one section header and above the next.
    private bool IsBetween(string rowId, string sectionAbove, string sectionBelow)
    {
        List<string> order = ListOrder();
        int row            = order.IndexOf(rowId);
        return row > order.IndexOf(sectionAbove) && row < order.IndexOf(sectionBelow);
    }

    /// <summary>
    /// At the top of the list, new mail shows at the top at once: the new row is the first row of its group, on
    /// screen, the list stays at the top, and the row does not slide into its place.
    /// </summary>
    [TestMethod]
    public void NewMailAtTopShowsAtOnce()
    {
        var scroll = App.Find("SmartInboxList").Patterns.Scroll.Pattern;
        Assert.AreEqual(0, scroll.VerticalScrollPercent.Value, 0.01, "The list does not start at the top.");
        App.Screenshot("InboxTests-refresh-before-top.png");

        App.LaunchAgain("--new-mail", "1");
        string row = "";
        AppDriver.WaitUntil(() => (row = CarolRow()) is { Length: > 0 } && row != "Row_1_6", TimeSpan.FromSeconds(1), () => "The reply of Carol did not show within 1 s.");
        Rectangle first = App.Find(row).BoundingRectangle;
        AppDriver.AssertHolds(() => App.Find(row).BoundingRectangle is var now && Math.Abs(first.Top - now.Top) <= 1 && Math.Abs(first.Left - now.Left) <= 1, TimeSpan.FromMilliseconds(300),
            () => $"The new row moved from {first} to {App.Find(row).BoundingRectangle}.");
        App.Screenshot("InboxTests-refresh-after-top.png");

        List<string> order = ListOrder();
        int header         = order.FindLastIndex(order.IndexOf(row), id => id.StartsWith("DateGroup_", StringComparison.Ordinal) || id.StartsWith("Card_", StringComparison.Ordinal));
        Assert.AreEqual(header + 1, order.IndexOf(row), $"The new row is not the first row of its group: {string.Join(", ", order)}.");
        Rectangle list = App.Find("SmartInboxList").BoundingRectangle;
        Assert.IsTrue(first.Top >= list.Top && first.Bottom <= list.Bottom, $"The new row {first} is not on screen in {list}.");
        Assert.AreEqual(0, scroll.VerticalScrollPercent.Value, 0.01, "The list left the top.");
    }

    /// <summary>
    /// Scrolled down, new mail at the top does not move the rows on screen.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task NewMailWhileScrolledKeepsRowsInPlace()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--seed-extra", "40"]);
        App.Find("Card_priority");
        AutomationElement list = App.Find("SmartInboxList");
        AppDriver.WaitUntil(() => list.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout, () => "The list does not scroll.");
        list.Patterns.Scroll.Pattern.SetScrollPercent(-1, 30);
        AppDriver.WaitForSteady(() => list.Patterns.Scroll.Pattern.VerticalScrollPercent.Value, "The list scroll");
        Rectangle view = list.BoundingRectangle;
        AutomationElement anchor = Rows().First(row => row.BoundingRectangle.Top >= view.Top && !row.IsOffscreen);
        string id                = Id(anchor);
        int before               = anchor.BoundingRectangle.Top;
        int loads                = App.Loads();
        App.Screenshot("InboxTests-refresh-before-scrolled.png");

        App.LaunchAgain("--new-mail", "2");
        App.WaitForLoads(loads + 1);
        AppDriver.AssertHolds(() => Math.Abs(App.Find(id).BoundingRectangle.Top - before) <= 1, TimeSpan.FromMilliseconds(600),
            () => $"{id} moved from {before} to {App.Find(id).BoundingRectangle.Top}.");
        App.Screenshot("InboxTests-refresh-after-scrolled.png");
    }

    /// <summary>
    /// New mail keeps the row that the keyboard selected: its thread stays selected, the keyboard focus stays on it, and
    /// the reader keeps it.
    /// </summary>
    [TestMethod]
    public void NewMailKeepsSelectionAndFocus()
    {
        App.EnsureForeground();
        string status = "";
        for (int i = 0; i < 3; i++)
        {
            string before = App.FocusStatus();
            App.Type(VirtualKeyShort.KEY_J);
            AppDriver.TryWaitUntil(() => App.FocusStatus() != before, TimeSpan.FromSeconds(1));
        }

        AppDriver.WaitUntil(() => (status = App.FocusStatus()).StartsWith("focus:Row_", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"After J the focus status is '{status}'.");
        string row     = status.Split(':')[1];
        string subject = App.WaitForText("ReaderSubject");
        Assert.AreNotEqual("Row_1_6", row, "Row 3 is Carol, whose row the new mail changes.");

        int loads = App.Loads();
        App.LaunchAgain("--new-mail", "1");
        App.WaitForLoads(loads + 1);
        AppDriver.AssertHolds(() => IsSelected(row) && App.FocusStatus().StartsWith($"focus:{row}", StringComparison.Ordinal), TimeSpan.FromMilliseconds(600),
            () => $"{row} is not selected or focused after the new mail: '{App.FocusStatus()}'.");
        Assert.IsTrue(IsSelected(row), $"{row} is not selected after the new mail.");
        Assert.IsTrue(App.FocusStatus().StartsWith($"focus:{row}", StringComparison.Ordinal), $"The focus status is '{App.FocusStatus()}', not on {row}.");
        Assert.AreEqual(subject, SafeText(App.TryFind("ReaderSubject")), "The reader changed.");
    }

    /// <summary>
    /// Undo of Done puts the row back in its place at once, without a slide.
    /// </summary>
    [TestMethod]
    public void RowsDoNotAnimateOnUndo()
    {
        App.DoneRow("Row_1_7");
        App.WaitForGone("Row_1_7");
        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();

        Rectangle first = Rectangle.Empty;
        AppDriver.WaitUntil(() => App.TryFind("Row_1_7") is { } row && !(first = row.BoundingRectangle).IsEmpty, AppDriver.DefaultTimeout, () => "Undo did not bring the row back.");
        AppDriver.AssertHolds(() => App.Find("Row_1_7").BoundingRectangle is var later && Math.Abs(first.Top - later.Top) <= 1 && Math.Abs(first.Left - later.Left) <= 1,
            TimeSpan.FromMilliseconds(300), () => $"The row moved from {first} to {App.Find("Row_1_7").BoundingRectangle}.");
    }

    /// <summary>
    /// In Today, Brian Stoll (11:01), then "Green, Jazmin" (10:03), then the
    /// Notifications row, then the Newsletters row. The newest notification by the Date header (12:50) was received at
    /// 09:50, so it no longer lifts the row. Split view and list mode. Takes the screenshots of the order.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task BundlesSitByDate()
    {
        await App.DisposeAsync();
        _app         = AppDriver.Start(true, null, "--seed-v7");
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
        foreach (bool list in (bool[])[false, true])
        {
            if (list)
            {
                App.SetViewMode("List");
                App.WaitForGone("Main.ReaderColumn");
            }

            App.Find("Row_1_24");
            List<string> order = ListOrder();
            int pinned      = order.IndexOf("Card_pinned");
            int brian       = order.IndexOf("Row_1_24");
            int green       = order.IndexOf("Row_1_25");
            int bundle      = order.IndexOf("Bundle_notifications");
            int newsletters = order.IndexOf("Bundle_newsletters");
            string shown    = $"The order is {string.Join(", ", order)}.";
            Assert.IsTrue(pinned >= 0 && pinned < brian, $"Pinned is not first. {shown}");
            Assert.IsTrue(brian < green && green < bundle && bundle < newsletters, shown);
            App.Screenshot($"task-9-order-{(list ? "list" : "split")}.png");
        }
    }

    // The AutomationIds of the headers, rows and bundle rows of the list, from top to bottom. The tree order is the list
    // order, also for parts that are scrolled out of view.
    /// <summary>
    /// The row of a thread whose replies are reactions shows the parent's preview and no message count, as
    /// the reactions fold into the parent.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ListRowShowsParentPreview()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--seed-v8");
        // The base seed has Alice's "Re: Lunch plans" too, and rows drop "Re:"; the v8 thread is from Ana.
        AutomationElement? row = null;
        AppDriver.WaitUntil(() => (row = App.Find("SmartInboxList").FindAllDescendants().FirstOrDefault(found =>
                Id(found).StartsWith("Row_", StringComparison.Ordinal)
                && (found.Properties.Name.ValueOrDefault ?? "").Contains("Ana", StringComparison.Ordinal)
                && found.FindAllDescendants().Any(text => (text.Properties.Name.ValueOrDefault ?? "").StartsWith("Lunch plans", StringComparison.Ordinal)))) is not null,
            AppDriver.DefaultTimeout, () => "No row for Lunch plans.");
        row!.Patterns.ScrollItem.Pattern.ScrollIntoView();

        List<string> texts = [.. row.FindAllDescendants().Select(element => element.Properties.Name.ValueOrDefault ?? "")];
        CollectionAssert.Contains(texts, "Shall we have lunch on Friday?", $"The row shows {string.Join(" | ", texts)}.");
        Assert.AreEqual(0, row.FindAllDescendants(cf => cf.ByClassName("InfoBadge")).Length, "The row shows a message count.");
    }

    private List<string> ListOrder() =>
        [.. App.Find("SmartInboxList").FindAllDescendants()
            .Select(element => element.Properties.AutomationId.ValueOrDefault ?? "")
            .Where(id => id.StartsWith("Section_", StringComparison.Ordinal) || id.StartsWith("Row_", StringComparison.Ordinal) || id.StartsWith("Card_", StringComparison.Ordinal) || id.StartsWith("Bundle_", StringComparison.Ordinal) || id.StartsWith("DateGroup_", StringComparison.Ordinal))];
}
