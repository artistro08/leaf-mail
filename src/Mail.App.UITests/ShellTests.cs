using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The shell of Leaf Mail: the app icon, the search box and New message in the title bar, the page title over the list,
/// the island and its top bar.
/// </summary>
/// <remarks>
/// Row IDs come from the seeded mailbox. See <see cref="InboxTests"/>.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class ShellTests
{
    private static readonly string[] ThreadActions =
        ["TopBar.Reply", "TopBar.ReplyAll", "TopBar.Forward", "TopBar.Done", "TopBar.Pin", "TopBar.Snooze", "TopBar.Trash", "TopBar.Spam", "TopBar.More"];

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
    /// The 16 px app icon sits 12 px right of ☰, centered on it. The title bar has no "Leaf Mail" text, and the
    /// window itself keeps the name Leaf Mail, for the taskbar and Alt+Tab.
    /// </summary>
    [TestMethod]
    public void TitleBarShowsIconRightOfMenu()
    {
        Assert.AreEqual("Leaf Mail", App.MainWindow.Name);
        WaitTitle("Smart Inbox");
        Rectangle menu = App.Find("Main.MenuButton").BoundingRectangle;
        Rectangle icon = App.FindRaw(App.MainWindow, "TitleBar.Icon").BoundingRectangle;
        double scale   = menu.Width / 40.0;
        Assert.AreEqual(16 * scale, icon.Width, Near(scale), $"The icon {icon} is not 16 px wide.");
        Assert.AreEqual(16 * scale, icon.Height, Near(scale), $"The icon {icon} is not 16 px high.");
        Assert.AreEqual(menu.Right + (12 * scale), icon.Left, Near(scale), $"The icon is not 12 px right of ☰. ☰ {menu}, icon {icon}.");
        Assert.AreEqual(CenterY(menu), CenterY(icon), Near(scale), $"The icon {icon} is not centered on ☰ {menu}.");

        Rectangle row = App.Find("Minimize").BoundingRectangle;
        // The title bar element itself is named Leaf Mail for screen readers. It shows no text.
        // The window frame has a system title bar with the same AutomationId, so the search names both.
        App.Find("TitleBar", "Leaf Mail");
        AutomationElement? named = App.MainWindow.FindAllDescendants(cf => cf.ByName("Leaf Mail"))
            .FirstOrDefault(element => element.Properties.AutomationId.ValueOrDefault != "TitleBar"
                && element.BoundingRectangle is { IsEmpty: false } box && box.Top < row.Bottom);
        Assert.IsNull(named, $"The title bar shows 'Leaf Mail' in {named?.Properties.AutomationId.ValueOrDefault}.");
    }

    /// <summary>
    /// The title bar has no Back and no page title. The title is over the list, under the title bar.
    /// </summary>
    [TestMethod]
    public void TitleBarHasNoBackOrTitle()
    {
        WaitTitle("Smart Inbox");
        App.Navigate("NavSent");
        WaitTitle("Sent");
        Assert.IsNull(App.TryFind("TitleBar.Back"), "The title bar has Back.");
        Rectangle row   = App.Find("Minimize").BoundingRectangle;
        Rectangle title = App.Find("TopBar.Title").BoundingRectangle;
        Assert.IsTrue(title.Top >= row.Bottom, $"The title {title} is in the title bar row {row}.");
    }

    /// <summary>
    /// New message is in the title bar, centered on its row, 8 px left of Minimize. A click with the real mouse
    /// opens a new message in the dock.
    /// </summary>
    [TestMethod]
    public void ComposeIsInTitleBar()
    {
        WaitTitle("Smart Inbox");
        Rectangle row      = App.Find("Minimize").BoundingRectangle;
        Rectangle compose  = App.Find("TopBar.Compose").BoundingRectangle;
        double scale       = App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;
        Assert.AreEqual(CenterY(row), CenterY(compose), Near(scale), $"New message {compose} is not centered on the title bar row {row}.");
        Assert.AreEqual(row.Left - (8 * scale), compose.Right, Near(scale), $"New message {compose} is not 8 px left of Minimize {row}.");
        Assert.AreEqual("New message", App.Find("TopBar.Compose").Name);

        App.Click(new Point(compose.Left + (compose.Width / 2), compose.Top + (compose.Height / 2)));
        AppDriver.WaitUntil(() => App.TryFind("ComposeDock")?.Name == "New message", AppDriver.DefaultTimeout,
            () => $"The dock is '{App.TryFind("ComposeDock")?.Name}'.");
    }

    /// <summary>
    /// New message takes the pointer, so a drag that starts on it does not move the window. A drag from the empty
    /// part of the title bar left of it moves the window.
    /// </summary>
    [TestMethod]
    public void ComposeButtonIsDragHole()
    {
        WaitTitle("Smart Inbox");
        Rectangle compose = App.Find("TopBar.Compose").BoundingRectangle;
        Rectangle before  = App.MainWindow.BoundingRectangle;
        Drag(new Point(compose.Left + (compose.Width / 2), compose.Top + (compose.Height / 2)));
        AppDriver.AssertHolds(() => App.MainWindow.BoundingRectangle == before, TimeSpan.FromMilliseconds(500), () => "A drag from New message moved the window.");

        Rectangle search = App.Find("Main.Search").BoundingRectangle;
        Drag(new Point((search.Right + compose.Left) / 2, compose.Top + (compose.Height / 2)));
        AppDriver.WaitUntil(() => App.MainWindow.BoundingRectangle.Left != before.Left, AppDriver.DefaultTimeout,
            () => "A drag from the empty title bar did not move the window.");

        // Presses the left button at a point, moves 40 px to the right and lets go.
        static void Drag(Point from) => AppDriver.Drag(from, new Point(from.X + 40, from.Y));
    }

    /// <summary>
    /// The pop-out compose window and the sign-in page show the app icon and no New message.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task PopOutAndSignInShowIcon()
    {
        _ = App.WindowHandle;
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposePopOut").AsButton().Invoke();
        AutomationElement window = App.Find("ComposeWindow");
        App.FindRaw(window, "TitleBar.Icon");
        Assert.IsNull(window.FindFirstDescendant(cf => cf.ByAutomationId("TopBar.Compose")), "The pop-out has New message.");
        window.FindFirstDescendant(cf => cf.ByAutomationId("DiscardButton"))!.AsButton().Invoke();
        App.WaitForGone("ComposeWindow");

        await App.DisposeAsync();
        _app = AppDriver.Start();
        App.Find("SignInButton");
        App.FindRaw(App.MainWindow, "TitleBar.Icon");
        Assert.IsNull(App.TryFind("TopBar.Compose"), "The sign-in page has New message.");
    }

    /// <summary>
    /// The title and the scope under it are over the list, in the split view and in list mode. The title starts
    /// where the header text of the list starts ("Today", "New senders"), 12 px under the top of the island.
    /// </summary>
    [TestMethod]
    public void TitleOverListAlignsWithHeaderText()
    {
        foreach (bool list in (bool[])[false, true])
        {
            if (list)
            {
                App.SetViewMode("List");
                App.WaitForGone("Main.ReaderColumn");
            }

            WaitTitle("Smart Inbox");
            Assert.AreEqual("All accounts", App.Find("TopBar.Subtitle").Name);
            App.WaitForSteadyBounds("TopBar.Subtitle");
            string mode     = list ? "List" : "Split";
            double scale    = App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;
            Rectangle title = App.Find("TopBar.Title").BoundingRectangle;
            Rectangle scope = App.Find("TopBar.Subtitle").BoundingRectangle;
            Rectangle today = HeaderText("DateGroup_Today", "Today");
            Rectangle open  = HeaderText("Gatekeeper.Open", "New senders");
            Rectangle top   = App.Find("Main.Island").BoundingRectangle;
            Assert.IsTrue(scope.Top >= title.Bottom - Near(scale), $"{mode}: the scope {scope} is not under the title {title}.");
            // The icon of the page is on the line of the title, a bit smaller than its 14 px text, and starts on the text edge of the list.
            Rectangle icon = App.Find("TopBar.Icon").BoundingRectangle;
            Assert.AreEqual(icon.Left, scope.Left, Near(scale), $"{mode}: the scope {scope} does not start with the icon {icon}.");
            Assert.AreEqual(today.Left, icon.Left, Near(scale), $"{mode}: the icon {icon} does not start with \"Today\" {today}.");
            Assert.AreEqual(open.Left, icon.Left, Near(scale), $"{mode}: the icon {icon} does not start with \"New senders\" {open}.");
            Assert.AreEqual(icon.Right + (7 * scale), title.Left, Near(scale), $"{mode}: the title {title} is not 7 px right of the icon {icon}.");
            Assert.AreEqual(CenterY(title) + (1 * scale), CenterY(icon), Near(scale), $"{mode}: the icon {icon} is not 1 px under the middle of the title {title}.");
            Assert.AreEqual(12 * scale, icon.Height, Near(scale), $"{mode}: the icon {icon} is not 12 px high.");
            // The first line of the title is centered on the spot of Back, 26 px under the island top.
            Assert.AreEqual(top.Top + (16 * scale), title.Top, Near(scale), $"{mode}: the title {title} is not 16 px under the island top {top}.");
            App.Screenshot($"ShellTests-list-title-{mode.ToLowerInvariant()}.png");
        }
    }

    /// <summary>
    /// User request: the scroll line of the list keeps 12 px of room under the scope of the page title, in the light
    /// and the dark theme. At the top of the list, the first block starts 16 px under the line.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ScrollLineHasRoomUnderTitle()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--seed-extra", "40", "--theme", theme);
            App.Find("Card_priority");
            AutomationElement list = App.Find("SmartInboxList");
            AppDriver.WaitUntil(() => list.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout, () => "The list does not scroll.");
            double top   = App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;
            Rectangle at = list.BoundingRectangle;
            Rectangle gk = App.Find("Gatekeeper.Strip").BoundingRectangle;
            Assert.AreEqual(at.Top + (16 * top), gk.Top, Near(top), $"{theme}: the strip {gk} is not 16 px under the top of the list {at} (v8 item 5).");
            list.Patterns.Scroll.Pattern.SetScrollPercent(-1, 30);
            AutomationElement line = App.Find("ScrollEdge.List");
            AppDriver.WaitForSteadyBounds(line);

            double scale    = App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;
            Rectangle scope = App.Find("TopBar.Subtitle").BoundingRectangle;
            Rectangle edge  = line.BoundingRectangle;
            Assert.AreEqual(scope.Bottom + (12 * scale), edge.Top, Near(scale), $"{theme}: the scroll line {edge} is not 12 px under the scope {scope}.");
            Rectangle search = App.Find("Main.Search").BoundingRectangle;
            Mouse.MoveTo(new Point(search.Left - 60, search.Top + (search.Height / 2)));
            App.Screenshot($"ShellTests-scroll-line-{theme}.png");
        }
    }

    // The text of a header of the list, by its words.
    private Rectangle HeaderText(string automationId, string text)
    {
        Rectangle box = Rectangle.Empty;
        AppDriver.WaitUntil(() => App.Find(automationId).FindFirstDescendant(cf => cf.ByName(text)) is { } found && !(box = found.BoundingRectangle).IsEmpty,
            AppDriver.DefaultTimeout, () => $"No text '{text}' shows in {automationId}.");
        return box;
    }

    // One effective pixel, and the rounding of the bounds to whole pixels.
    private static double Near(double scale) => scale + 0.5;

    /// <summary>
    /// A start with no key pressed shows no focus ring: the first focus of the window is not keyboard focus.
    /// </summary>
    [TestMethod]
    public void StartShowsNoFocusRing()
    {
        string status = "";
        AppDriver.AssertHolds(() => !(status = App.FocusStatus()).EndsWith(":Keyboard", StringComparison.Ordinal), TimeSpan.FromSeconds(1),
            () => $"The start gave keyboard focus: '{status}'.");
    }

    private void WaitTitle(string title) =>
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == title, AppDriver.DefaultTimeout,
            () => $"The title is '{App.TryFind("TopBar.Title")?.Name}', not '{title}'.");

    private static int CenterY(Rectangle box) => box.Top + (box.Height / 2);

    /// <summary>
    /// The search box sits in the title bar row, and its center is within 10% of the center of the title bar.
    /// </summary>
    [TestMethod]
    public void SearchBoxIsCenteredInTitleBar()
    {
        Rectangle box    = App.Find("Main.Search").BoundingRectangle;
        // The title bar element has empty bounds. The window gives its width, and the caption buttons give its row.
        Rectangle window = App.MainWindow.BoundingRectangle;
        Rectangle row    = App.Find("Minimize").BoundingRectangle;

        double offset = Math.Abs((box.Left + (box.Width / 2.0)) - (window.Left + (window.Width / 2.0)));
        Assert.IsTrue(offset <= window.Width * 0.1, $"The search box is {offset:0} px from the center. Box {box}, window {window}.");
        Assert.IsTrue(box.Top >= row.Top && box.Bottom <= row.Bottom, $"The search box is not in the title bar. Box {box}, row {row}.");
        App.Find("Main.Island");
    }

    /// <summary>
    /// The island header has no view toggle: the mail view is in Settings. Not in the split view, not in list mode, and
    /// not on a thread page.
    /// </summary>
    [TestMethod]
    public void NoViewToggleInTopBar()
    {
        App.Find("TopBar.Compose");
        Assert.IsNull(App.TryFind("TopBar.ViewToggle"), "The split view has a view toggle.");

        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        App.Find("TopBar.Compose");
        Assert.IsNull(App.TryFind("TopBar.ViewToggle"), "List mode has a view toggle.");

        // The rows are laid out again for list mode, so the click waits for their bounds.
        App.Find("Row_1_6").Patterns.ScrollItem.Pattern.ScrollIntoView();
        Rectangle row = Rectangle.Empty;
        AppDriver.WaitUntil(() => !(row = App.Find("Row_1_6").BoundingRectangle).IsEmpty, AppDriver.DefaultTimeout, () => "Row_1_6 has no bounds.");
        row = App.WaitForSteadyBounds("Row_1_6");
        App.Click(new Point(row.X + (row.Width / 2), row.Y + (row.Height / 2)));
        App.Find("Page.Thread");
        App.Find("TopBar.Reply");
        Assert.IsNull(App.TryFind("TopBar.ViewToggle"), "A thread page has a view toggle.");
    }

    /// <summary>
    /// With a thread open, the top bar shows the thread actions. Done moves the thread to Done.
    /// </summary>
    [TestMethod]
    public void TopBarShowsThreadActionsWhenOpen()
    {
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");

        foreach (string id in ThreadActions)
        {
            App.Find(id);
        }

        Assert.IsNull(App.TryFind("ReplyButton"), "The reader header still has its own actions.");

        App.Find("TopBar.Done").Patterns.Invoke.Pattern.Invoke();

        App.WaitForGone("Row_1_6");
        App.Navigate("NavDone");
        App.Find("Row_1_6");
    }

    /// <summary>
    /// Enter in the title bar search shows the results in the island with the title Search. Esc (up to three presses)
    /// shows the view again.
    /// </summary>
    [TestMethod]
    public void SearchShowsResultsView()
    {
        AutomationElement box  = App.Find("Main.Search");
        AutomationElement edit = box.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)) ?? box;
        Mouse.Click(edit.GetClickablePoint());
        App.Type("Quarterly");
        App.Type(VirtualKeyShort.RETURN);

        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == "Search", AppDriver.DefaultTimeout,
            () => $"The title is '{App.TryFind("TopBar.Title")?.Name}'.");
        App.Find("Row_1_7");
        App.WaitForGone("Row_1_6");

        // With the focus still in the box, Esc closes the suggestions, then clears the box, then leaves the search.
        string SearchState() => $"{App.TryFind("TopBar.Title")?.Name}|{edit.Patterns.Value.PatternOrDefault?.Value.ValueOrDefault}|{App.TryFind("SearchSuggestion_0") is null}";
        for (int press = 0; press < 3 && App.TryFind("TopBar.Title")?.Name == "Search"; press++)
        {
            string before = SearchState();
            App.Type(VirtualKeyShort.ESCAPE);
            AppDriver.TryWaitUntil(() => SearchState() != before, TimeSpan.FromSeconds(1));
        }

        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == "Smart Inbox", AppDriver.DefaultTimeout,
            () => $"The title is '{App.TryFind("TopBar.Title")?.Name}'.");
        App.Find("Row_1_6");
    }

    /// <summary>
    /// / on the list puts the focus in the search box, so the next keys type the query.
    /// </summary>
    [TestMethod]
    public void SlashFromListFocusesSearch()
    {
        AutomationElement row = App.Find("Row_1_6");
        row.Patterns.SelectionItem.Pattern.Select();
        row.Focus();

        App.Type(VirtualKeyShort.OEM_2);
        App.Type("Quarterly");

        AutomationElement edit = App.Find("Main.Search").FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit))!;
        AppDriver.WaitUntil(() => edit.Patterns.Value.Pattern.Value.Value == "Quarterly", AppDriver.DefaultTimeout,
            () => $"The search box has '{edit.Patterns.Value.Pattern.Value.Value}'.");
        App.Find("Row_1_7");
        App.WaitForGone("Row_1_6");
    }

    /// <summary>
    /// In the split view, the divider between the list and the reader runs from the top of the island, through the
    /// top bar. The thread actions sit over the reader.
    /// </summary>
    [TestMethod]
    public void DividerRunsToIslandTop()
    {
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");

        Rectangle island = App.Find("Main.Island").BoundingRectangle;
        Rectangle column = App.Find("Main.ReaderColumn").BoundingRectangle;
        Assert.IsTrue(Math.Abs(column.Top - island.Top) <= 2, $"The divider starts at {column.Top}, the island at {island.Top}.");
        Assert.IsTrue(column.Bottom >= island.Bottom - 2, "The divider does not reach the bottom.");
        Assert.IsTrue(App.Find("TopBar.Reply").BoundingRectangle.Left >= column.Left, "The thread actions are not over the reader.");
        Assert.IsTrue(App.Find("Row_1_6").BoundingRectangle.Right <= column.Left + 1, "The list runs into the reader column.");
    }

    /// <summary>
    /// A layout cycle stops all layout for good, so the app does not stay as a dead window: it logs the cycle, starts a
    /// fresh copy with the same flags and ends. The fresh copy owns the data folder: --exit reaches it and it quits.
    /// </summary>
    [TestMethod]
    public void LayoutCycleRestartsTheApp()
    {
        DateTime asked = DateTime.Now;
        App.LaunchAgain("--layout-cycle");
        AppDriver.WaitUntil(() => App.HasExited, AppDriver.DefaultTimeout, () => "The app stayed after the layout cycle.");
        StringAssert.Contains(File.ReadAllText(Path.Combine(App.DataDir, "mail.log")), "LayoutCycleException");

        System.Diagnostics.Process? fresh = null;
        AppDriver.WaitUntil(() => (fresh = System.Diagnostics.Process.GetProcessesByName("LeafMail").FirstOrDefault(process => process.StartTime > asked)) is not null,
            AppDriver.DefaultTimeout, () => "No fresh copy started.");
        using (fresh)
        {
            AppDriver.WaitUntil(() =>
            {
                fresh!.Refresh();
                return fresh.MainWindowHandle != 0;
            }, AppDriver.DefaultTimeout, () => "The fresh copy shows no window.");
            Assert.AreEqual(0, App.LaunchAgain("--exit"));
            Assert.IsTrue(fresh!.WaitForExit(AppDriver.DefaultTimeout), "The fresh copy does not own the data folder: --exit did not reach it.");
        }
    }
}
