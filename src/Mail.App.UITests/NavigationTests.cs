using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The page history of the island: the page title over the list, Back on the group pages, back and forward from the
/// keys and the mouse buttons, refresh, and the sidebar in the Auto display mode of NavigationView.
/// </summary>
/// <remarks>
/// Row IDs come from the seeded mailbox. See <see cref="InboxTests"/>.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class NavigationTests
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
    /// The title over the list names each page, and the scope under it names the account filter.
    /// </summary>
    [TestMethod]
    public void TitleNamesEachPage()
    {
        WaitTitle("Smart Inbox");
        App.Navigate("NavSnoozed");
        WaitTitle("Snoozed");

        App.Navigate("NavSmart");
        WaitTitle("Smart Inbox");
        OpenWithKey("Bundle_notifications");
        WaitTitle("Notifications");
        App.GoBack();
        WaitTitle("Smart Inbox");

        App.Find("Gatekeeper.Open").Patterns.Invoke.Pattern.Invoke();
        WaitTitle("New Senders");
        App.GoBack();
        WaitTitle("Smart Inbox");

        App.Navigate("NavLabel_Blocked");
        WaitTitle("Blocked");

        SearchEdit().Patterns.Value.Pattern.SetValue("x");
        WaitTitle("Search");

        App.Navigate("NavAccount_1");
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Subtitle")?.Name == "me@example.com", AppDriver.DefaultTimeout,
            () => $"The scope is '{App.TryFind("TopBar.Subtitle")?.Name}'.");
    }

    /// <summary>
    /// Back of a group page (ListBack) and Back of a full-page email (ReaderBack) sit at the same spot in the window
    /// with the same size, in list mode and in the split view. The title after Back starts at the same x on both pages,
    /// 8 after Back; the Smart Inbox, which has no Back, starts its title on the arrow of Back; and Back is
    /// centered on the first line of its title.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task BackSitsInSameSpotEverywhere()
    {
        // Split view: a group page.
        WaitTitle("Smart Inbox");
        int inbox = App.WaitForSteadyBounds("TopBar.Icon").Left;
        OpenWithKey("Bundle_notifications");
        WaitTitle("Notifications");
        Rectangle split = Settled(WaitBackShown);
        int splitTitle = App.Find("TopBar.Icon").BoundingRectangle.Left;
        App.GoBack();
        WaitTitle("Smart Inbox");

        // List mode: a group page, then a full-page email.
        SwitchToListMode();
        OpenWithKey("Bundle_notifications");
        WaitTitle("Notifications");
        Rectangle group      = Settled(WaitBackShown);
        Rectangle groupTitle = TitleBounds();
        int groupIcon        = App.Find("TopBar.Icon").BoundingRectangle.Left;
        App.GoBack();
        WaitTitle("Smart Inbox");
        int listInbox = App.WaitForSteadyBounds("TopBar.Icon").Left;
        OpenWithKey("Row_1_6");
        App.Find("Page.Thread");
        Rectangle page    = Settled(() => App.Find("ReaderBack"));
        Rectangle subject = App.Find("ReaderSubject").BoundingRectangle;

        double scale    = Scale();
        string all      = $"split {split}, group {group}, page {page}";
        Rectangle island = App.Find("Main.Island").BoundingRectangle;
        // Back is 13 under the top (4 under the action row) and 16 in from the left of the island
        // (PageEdge.BackLeft, the left edge of the boxes), after its 1 px border.
        Assert.AreEqual(island.Top + (14 * scale), page.Top, 1.5, $"Back is not 13 under the island {island}: {all}.");
        Assert.AreEqual(island.Left + (17 * scale), page.Left, 1.5, $"Back is not 16 in from the island {island}: {all}.");
        foreach (Rectangle other in (Rectangle[])[split, page])
        {
            Assert.AreEqual(group.Left, other.Left, 1, $"Back is not at one x: {all}.");
            Assert.AreEqual(group.Top, other.Top, 1, $"Back is not at one y: {all}.");
            Assert.AreEqual(group.Width, other.Width, 1, $"Back has not one width: {all}.");
            Assert.AreEqual(group.Height, other.Height, 1, $"Back has not one height: {all}.");
        }

        // The icon of a title after Back starts 8 after it; the icon of a title without Back starts on the text edge of the list
        // (PageEdge.Avatar), 20 after the left of Back (PageEdge.BackLeft, the edge of the boxes).
        string titles = $"Smart Inbox {inbox} / {listInbox}, split group {splitTitle}, group {groupIcon}, subject {subject.Left}, Back {group}";
        foreach (int left in (int[])[splitTitle, groupIcon, subject.Left])
        {
            Assert.AreEqual(group.Right + (8 * scale), left, 1.5 * scale, $"The titles after Back do not start 8 after it: {titles}.");
        }

        foreach (int left in (int[])[inbox, listInbox])
        {
            Assert.AreEqual(group.Left + (20 * scale), left, 1.5 * scale, $"The Smart Inbox title is not 20 after the left of Back: {titles}.");
        }

        // Back is 4 under the middle of the first line, so its arrow ink starts on the cap top of the text.
        // The title of a group page is one line, and the subject has the lines of that title.
        Assert.AreEqual(groupTitle.Top + (groupTitle.Height / 2.0) + (4 * scale), group.Top + (group.Height / 2.0), 1.5 * scale, $"Back {group} is not 4 under the middle of the title {groupTitle}.");
        Assert.AreEqual(subject.Top + (14 * scale), page.Top + (page.Height / 2.0), 1.5 * scale, $"Back {page} is not 4 under the middle of the subject {subject}.");
        App.Screenshot("NavigationTests-page-back.png");

        // A narrow window: the reader puts the subject under the action row, and Back stays at its spot. The window is
        // 500 epx wide, under the 800 that the app allows (--min-width). 560 fits the subject.
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--min-width", "460");
        WaitTitle("Smart Inbox");
        scale = Scale();
        App.ResizeWindow((int)(500 * scale), (int)(700 * scale));
        SwitchToListMode();
        WaitTitle("Smart Inbox");
        OpenWithKey("Bundle_notifications");
        WaitTitle("Notifications");
        Rectangle narrowGroup = Settled(WaitBackShown);
        App.GoBack();
        WaitTitle("Smart Inbox");
        OpenWithKey("Row_1_6");
        App.Find("Page.Thread");
        Rectangle narrowPage = Settled(() => App.Find("ReaderBack"));
        Rectangle done       = App.Find("TopBar.Done").BoundingRectangle;
        Rectangle under      = App.Find("ReaderSubject").BoundingRectangle;
        Assert.IsTrue(under.Top >= done.Bottom, $"The subject {under} is not under the actions {done}, so the narrow layout did not show.");
        Assert.AreEqual(narrowGroup.Left, narrowPage.Left, 1, $"Narrow: Back moved sideways: group {narrowGroup}, page {narrowPage}.");
        Assert.AreEqual(narrowGroup.Top, narrowPage.Top, 1, $"Narrow: Back moved down: group {narrowGroup}, page {narrowPage}.");
        Assert.AreEqual(narrowPage.Left + (20 * scale), under.Left, 1.5 * scale, $"Narrow: the subject {under} under the actions is not on the text edge, 20 after the left of Back {narrowPage}.");
        App.Screenshot("NavigationTests-page-back-narrow.png");

        // Waits until the bounds of an element show and stop moving.
        static Rectangle Settled(Func<AutomationElement> find)
        {
            AppDriver.WaitUntil(() => !find().BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout, () => "The element has no bounds.");
            return AppDriver.WaitForSteady(() => find().BoundingRectangle, "The bounds");
        }
    }

    /// <summary>
    /// On every page with Back, the drawn arrow starts 12 before the text edge of the page (the edge of the Smart
    /// Inbox title) within 1 epx: Back starts on the left edge of the boxes (PageEdge.BackLeft), 20 before the text
    /// edge, and its arrow is 8 into the button. Back is centered on the first line of its title within 1 epx: the Notifications
    /// page in the split view, and in list mode the Notifications and Newsletters pages, New Senders and a full-page
    /// email. In light and dark, with the screenshots of a group page and a full-page email.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task BackArrowOnTextEdge()
    {
        string failure = "";
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            App.Find("Row_1_6");
            double scale = Scale();
            App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
            WaitTitle("Smart Inbox");
            App.WaitForSteadyBounds("TopBar.Title");
            int edge = AppDriver.DpiAware(() => App.Find("TopBar.Icon").BoundingRectangle.Left);

            foreach ((string page, bool list, Action open) in (ValueTuple<string, bool, Action>[])[
                ("split Notifications", false, () => { OpenWithKey("Bundle_notifications"); WaitTitle("Notifications"); }),
                ("Notifications", true, () => { OpenWithKey("Bundle_notifications"); WaitTitle("Notifications"); }),
                ("New Senders", true, () => { App.Find("Gatekeeper.Open").Patterns.Invoke.Pattern.Invoke(); WaitTitle("New Senders"); }),
                ("full-page email", true, () => { OpenWithKey("Row_1_6"); App.Find("Page.Thread"); App.Find("MailText_6"); })])
            {
                if (list && App.TryFind("Main.ReaderColumn") is not null)
                {
                    SwitchToListMode();
                    WaitTitle("Smart Inbox");
                }

                open();
                string backId = page == "full-page email" ? "ReaderBack" : "ListBack";
                AppDriver.WaitUntil(() => App.TryFind(backId) is { IsOffscreen: false } back && !back.BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout,
                    () => $"{page}: {backId} does not show.");

                // The pointer away from Back, on the empty header middle, so the arrow has no hover fill around it.
                Rectangle area = App.Find("Main.Island").BoundingRectangle;
                FlaUI.Core.Input.Mouse.MoveTo(new Point(area.Left + (area.Width / 3), area.Top + (int)(60 * scale)));
                AppDriver.WaitForSteadyPixels(() => App.Find(backId).BoundingRectangle);
                (Rectangle box, Rectangle title) = AppDriver.DpiAware(() => (App.Find(backId).BoundingRectangle,
                    App.Find(backId == "ReaderBack" ? "ReaderSubject" : "TopBar.Title").BoundingRectangle));
                int ink        = AppDriver.InkLeft(() => App.Find(backId).BoundingRectangle);
                // On every page the top of the arrow ink is on the top of the ink of the first line of the
                // title or the subject (its cap top; an ascender is under 1 px taller).
                int arrowTop   = AppDriver.InkTop(() => App.Find(backId).BoundingRectangle);
                int textTop    = AppDriver.InkTop(() => App.Find(backId == "ReaderBack" ? "ReaderSubject" : "TopBar.Title").BoundingRectangle);
                // The ink and the bounds are device pixels: the 32 epx button gives their scale.
                double device = box.Width / 32.0;
                if (Math.Abs(ink - (edge - (12 * device))) > device || Math.Abs(arrowTop - textTop) > 1.5 * device)
                {
                    failure += $" {theme} {page}: arrow ink at {ink}, 12 before the text edge {edge}; arrow ink top {arrowTop}, text ink top {textTop} (Back {box}, title {title}).";
                }

                string shot = page switch
                {
                    "Notifications" => $"NavigationTests-r36-group-{theme}.png",
                    "full-page email" => $"NavigationTests-r36-page-{theme}.png",
                    _ => "",
                };
                if (shot.Length > 0)
                {
                    App.Screenshot(shot);
                }

                App.GoBack();
                WaitTitle("Smart Inbox");
                App.WaitForSteadyBounds("TopBar.Title");
            }
        }

        Assert.AreEqual("", failure, $"Back is off the text edge or the first line:{failure}");
    }

    /// <summary>
    /// A group page (the Notifications page and New Senders) shows Back left of its title, 8 px before it. A click
    /// with the real mouse shows the Smart Inbox. The Smart Inbox, Pinned, a label and Search have no Back.
    /// </summary>
    [TestMethod]
    public void ListBackOnGroupPages()
    {
        WaitTitle("Smart Inbox");
        Assert.IsTrue(IsBackHidden(), "The Smart Inbox has Back.");

        foreach (bool bundle in (bool[])[true, false])
        {
            if (bundle)
            {
                OpenWithKey("Bundle_notifications");
                WaitTitle("Notifications");
            }
            else
            {
                App.Find("Gatekeeper.Open").Patterns.Invoke.Pattern.Invoke();
                WaitTitle("New Senders");
            }

            AutomationElement back = WaitBackShown();
            Rectangle box = AppDriver.WaitForSteadyBounds(back);
            Assert.AreEqual(box.Right + (8 * Scale()), App.Find("TopBar.Icon").BoundingRectangle.Left, Scale() + 0.5, $"The icon of {TitleBounds()} is not 8 px after Back {box}.");
            if (bundle)
            {
                // A click on the empty end of the list takes the focus off the rows, so the screenshot has no focus ring.
                Rectangle area = App.Find("SmartInboxList").BoundingRectangle;
                App.Click(new Point(area.Left + (area.Width / 2), area.Bottom - 40));
                App.Screenshot("NavigationTests-bundle-back.png");
            }

            App.Click(new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2)));
            WaitTitle("Smart Inbox");
            AppDriver.WaitUntil(IsBackHidden, AppDriver.DefaultTimeout, () => "Back still shows on the Smart Inbox.");
        }

        App.Navigate("NavPinned");
        WaitTitle("Pinned");
        AppDriver.AssertHolds(IsBackHidden, TimeSpan.FromMilliseconds(500), () => "Pinned has Back.");
        App.Navigate("NavLabel_Blocked");
        WaitTitle("Blocked");
        AppDriver.AssertHolds(IsBackHidden, TimeSpan.FromMilliseconds(500), () => "A label has Back.");
        SearchEdit().Patterns.Value.Pattern.SetValue("Quarterly");
        WaitTitle("Search");
        AppDriver.AssertHolds(IsBackHidden, TimeSpan.FromMilliseconds(500), () => "Search has Back.");
    }

    /// <summary>
    /// The back button of the mouse goes back from a thread page to the bundle page and to the Smart
    /// Inbox, and the forward button goes forward again, also over a text field.
    /// </summary>
    [TestMethod]
    public void MouseBackStillWorksEverywhere()
    {
        SwitchToListMode();
        GoToThreadPageThroughBundle();

        MouseButtonOver("Page.Thread", MouseButton.XButton1);
        App.Find("Page.Bundle_notifications");
        WaitTitle("Notifications");
        MouseButtonOver("SmartInboxList", MouseButton.XButton1);
        WaitTitle("Smart Inbox");
        App.WaitForGone("Page.Bundle_notifications");

        MouseButtonOver("SmartInboxList", MouseButton.XButton2);
        App.Find("Page.Bundle_notifications");
        MouseButtonOver("SmartInboxList", MouseButton.XButton2);
        App.Find("Page.Thread");

        // Over the search box, which takes text, the buttons still go back and forward.
        Mouse.Click(SearchEdit().GetClickablePoint(), MouseButton.XButton1);
        App.WaitForGone("Page.Thread");
        App.Find("Page.Bundle_notifications");
        Mouse.Click(SearchEdit().GetClickablePoint(), MouseButton.XButton2);
        App.Find("Page.Thread");
    }

    /// <summary>
    /// Alt+Left and Alt+Right go back and forward on the same path, and also from Settings.
    /// </summary>
    [TestMethod]
    public void AltLeftRightStillWork()
    {
        SwitchToListMode();
        GoToThreadPageThroughBundle();

        App.GoBack();
        App.WaitForGone("Page.Thread");
        App.Find("Page.Bundle_notifications");
        App.GoBack();
        WaitTitle("Smart Inbox");
        App.WaitForGone("Page.Bundle_notifications");

        FocusRow(FirstRowId());
        App.TypeSimultaneously(VirtualKeyShort.ALT, VirtualKeyShort.RIGHT);
        App.Find("Page.Bundle_notifications");
        App.TypeSimultaneously(VirtualKeyShort.ALT, VirtualKeyShort.RIGHT);
        App.Find("Page.Thread");

        App.Navigate("NavSettings");
        App.Find("Settings.ViewMode");
        App.GoBack();
        App.WaitForGone("Settings.ViewMode");
        App.Find("Page.Thread");
        App.TypeSimultaneously(VirtualKeyShort.ALT, VirtualKeyShort.RIGHT);
        App.Find("Settings.ViewMode");
    }

    /// <summary>
    /// On a bundle page Backspace with the focus on a row goes back to the Smart Inbox. In the search
    /// box it deletes a letter.
    /// </summary>
    [TestMethod]
    public void BackspaceStillGoesBack()
    {
        OpenWithKey("Bundle_notifications");
        App.Find("Page.Bundle_notifications");
        WaitTitle("Notifications");
        FocusRow("Row_1_9");
        App.Type(VirtualKeyShort.BACK);
        WaitTitle("Smart Inbox");
        App.WaitForGone("Page.Bundle_notifications");

        AutomationElement edit = SearchEdit();
        Mouse.Click(edit.GetClickablePoint());
        App.Type("abc");
        WaitTitle("Search");
        App.Type(VirtualKeyShort.BACK);
        AppDriver.WaitUntil(() => edit.Patterns.Value.Pattern.Value.Value == "ab", AppDriver.DefaultTimeout,
            () => $"The search box has '{edit.Patterns.Value.Pattern.Value.Value}'.");
        AppDriver.AssertHolds(() => Title() == "Search", TimeSpan.FromMilliseconds(800), () => "Backspace in the search box went back.");
    }

    /// <summary>
    /// The search box stays in the center of the window on the Smart Inbox and on another view, in the light and the
    /// dark theme.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task SearchStaysCentered()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            App.Find("Row_1_6");
            AssertSearchCentered();
            App.Navigate("NavSent");
            WaitTitle("Sent");
            AssertSearchCentered();

            // A click with the mouse, as a person does, so no focus ring shows in the screenshot.
            // The pane can still move after the start, so the click waits until the point is on Smart Inbox.
            var smart = Point.Empty;
            AppDriver.WaitUntil(() =>
            {
                Rectangle item = App.WaitForSteadyBounds("NavSmart");
                smart          = new Point(item.X + (item.Width / 2), item.Y + (item.Height / 2));
                return App.Hits(smart, "NavSmart");
            }, AppDriver.DefaultTimeout, () => "Smart Inbox is not under its own middle.");
            App.Click(smart);
            WaitTitle("Smart Inbox");

            // The pointer rests on the empty title bar left of the search box, so no button shows its hover fill.
            Rectangle search = App.Find("Main.Search").BoundingRectangle;
            Mouse.MoveTo(new Point(search.Left - 60, search.Top + (search.Height / 2)));
            App.Screenshot($"NavigationTests-titlebar-{theme}.png");
        }
    }

    /// <summary>
    /// Alt+Right goes forward to the view that Back left.
    /// </summary>
    [TestMethod]
    public void ForwardAfterBack()
    {
        App.Navigate("NavSent");
        WaitTitle("Sent");
        App.GoBack();
        WaitTitle("Smart Inbox");

        FocusRow("Row_1_6");
        App.TypeSimultaneously(VirtualKeyShort.ALT, VirtualKeyShort.RIGHT);
        WaitTitle("Sent");
        App.TypeSimultaneously(VirtualKeyShort.ALT, VirtualKeyShort.LEFT);
        WaitTitle("Smart Inbox");
    }

    /// <summary>
    /// The back button of the mouse goes back, and the forward button goes forward.
    /// </summary>
    [TestMethod]
    public void MouseXButtonsGoBackAndForward()
    {
        App.Navigate("NavSent");
        WaitTitle("Sent");
        Rectangle list = App.Find("SmartInboxList").BoundingRectangle;
        var middle     = new Point(list.Left + (list.Width / 2), list.Top + (list.Height / 2));

        Mouse.Click(middle, MouseButton.XButton1);
        WaitTitle("Smart Inbox");
        Mouse.Click(middle, MouseButton.XButton2);
        WaitTitle("Sent");
    }

    /// <summary>
    /// Backspace goes back while a row has the focus. In the search box it deletes a letter and goes nowhere.
    /// </summary>
    [TestMethod]
    public void BackspaceGoesBackOnlyOutsideTextFields()
    {
        App.Navigate("NavSent");
        WaitTitle("Sent");
        FocusRow(FirstRowId());
        App.Type(VirtualKeyShort.BACK);
        WaitTitle("Smart Inbox");

        App.Navigate("NavSent");
        WaitTitle("Sent");
        AutomationElement edit = SearchEdit();
        Mouse.Click(edit.GetClickablePoint());
        App.Type("abc");
        WaitTitle("Search");
        App.Type(VirtualKeyShort.BACK);
        AppDriver.WaitUntil(() => edit.Patterns.Value.Pattern.Value.Value == "ab", AppDriver.DefaultTimeout,
            () => $"The search box has '{edit.Patterns.Value.Pattern.Value.Value}'.");
        AppDriver.AssertHolds(() => Title() == "Search", TimeSpan.FromMilliseconds(800), () => "Backspace in the search box went back.");
    }

    /// <summary>
    /// F5 and Ctrl+R each ask for one sync now. While the focus is in the search box they do nothing.
    /// </summary>
    [TestMethod]
    public void F5AndCtrlRSyncNow()
    {
        FocusRow("Row_1_6");
        App.Type(VirtualKeyShort.F5);
        AppDriver.WaitUntil(() => SyncNowCount() == 1, AppDriver.DefaultTimeout, () => $"sync-now.txt has {SyncNowCount()} lines after F5.");
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_R);
        AppDriver.WaitUntil(() => SyncNowCount() == 2, AppDriver.DefaultTimeout, () => $"sync-now.txt has {SyncNowCount()} lines after Ctrl+R.");

        Mouse.Click(SearchEdit().GetClickablePoint());
        App.Type(VirtualKeyShort.F5);
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_R);
        AppDriver.AssertHolds(() => SyncNowCount() == 2, TimeSpan.FromSeconds(1), () => "A key in the search box asked for a sync.");
    }

    /// <summary>
    /// The sidebar opens by itself in a wide window (240 px) and is a 48 px rail in a narrower one. ☰ toggles it in
    /// both.
    /// </summary>
    [TestMethod]
    public void PaneAutoExpandsWhenWide()
    {
        double scale = Scale();
        AutomationElement menu = App.Find("Main.MenuButton");

        App.ResizeWindow((int)(1400 * scale), (int)(820 * scale));
        WaitPane(240, scale);
        Assert.AreEqual("Smart Inbox", App.Find("NavSmart").Name);
        Assert.IsTrue(App.Find("NavSmart").BoundingRectangle.Width > 150 * scale, "The item text does not show in the open pane.");
        menu.Patterns.Invoke.Pattern.Invoke();
        WaitPane(48, scale);
        menu.Patterns.Invoke.Pattern.Invoke();
        WaitPane(240, scale);

        App.ResizeWindow((int)(900 * scale), (int)(820 * scale));
        WaitPane(48, scale);
        AppDriver.WaitUntil(() => App.Find("NavSmart").BoundingRectangle.Width < 100 * scale, AppDriver.DefaultTimeout, () => "The rail is not compact.");
        menu.Patterns.Invoke.Pattern.Invoke();
        AppDriver.WaitUntil(() => App.Find("NavSmart").BoundingRectangle.Width > 150 * scale, AppDriver.DefaultTimeout, () => "☰ did not open the pane.");
        menu.Patterns.Invoke.Pattern.Invoke();
        AppDriver.WaitUntil(() => App.Find("NavSmart").BoundingRectangle.Width < 100 * scale, AppDriver.DefaultTimeout, () => "☰ did not close the pane.");
    }

    /// <summary>
    /// In the split view a row opens in the reader beside the list. That is no new page, so Back stays hidden.
    /// </summary>
    [TestMethod]
    public void SplitModeOpenDoesNotPush()
    {
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        AppDriver.AssertHolds(IsBackHidden, TimeSpan.FromMilliseconds(500), () => "Back shows after a row opened in the split view.");
        Assert.IsNull(App.TryFind("Page.Thread"), "The split view shows a thread page.");
    }

    /// <summary>
    /// In the split view, a notification for another thread opens its page at once. The dock keeps the draft.
    /// </summary>
    [TestMethod]
    public void NotificationKeepsDock()
    {
        App.Find("Row_1_7").Patterns.SelectionItem.Pattern.Select();
        App.Find("ReaderReply").AsButton().Invoke();
        App.SetBodyText("Draft");

        App.LaunchAgain("--toast", CarolLaunch);
        App.Find("Page.Thread");
        WaitSubject("Trip photos");
        App.Find("ReaderMessage_6");
        Assert.IsNull(App.TryFind("DiscardDialog"), "The notification asked about the draft.");
        Assert.AreEqual("Draft", App.BodyText());
    }

    /// <summary>
    /// In both modes the Notifications row opens its own page: the title "Notifications", the scope under it, and only
    /// the rows of the bundle (Bank and Build failed). The split view keeps its reader column. Back shows the Smart
    /// Inbox with the bundle row focused. The sidebar keeps Smart Inbox selected. The split view also keeps the open
    /// thread in the reader, and a row of the page opens in the reader, not as a page. By the real mouse, in the dark
    /// theme, for the screenshot.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task NotificationsRowOpensBundlePage()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--theme", "dark");
        App.Find("Row_1_6");
        AssertBundlePageInBothModes("notifications", "Notifications", ["Row_1_9", "Row_2_2"], mouse: true);
    }

    /// <summary>
    /// The Newsletters row holds one thread (Weekly News), so Enter and a click open that thread, not the
    /// page of the bundle: in list mode as a thread page, in the split view in the reader.
    /// </summary>
    [TestMethod]
    public void NewslettersRowWithOneThreadOpensIt()
    {
        foreach (bool list in (bool[])[true, false])
        {
            foreach (bool mouse in (bool[])[false, true])
            {
                if (list)
                {
                    SwitchToListMode();
                }
                else
                {
                    App.SetViewMode("Split");
                    App.Find("Main.ReaderColumn");
                }

                WaitTitle("Smart Inbox");
                if (mouse)
                {
                    ClickRow("Bundle_newsletters");
                }
                else
                {
                    OpenWithKey("Bundle_newsletters");
                }

                string how = $"{(list ? "list mode" : "split view")}, {(mouse ? "click" : "Enter")}";
                App.Find("ReaderMessage_10");
                Assert.IsNull(App.TryFind("Page.Bundle_newsletters"), $"{how}: the Newsletters row opened its page.");
                if (list)
                {
                    App.Find("Page.Thread");
                    App.GoBack();
                    App.WaitForGone("Page.Thread");
                }
                else
                {
                    Assert.IsNull(App.TryFind("Page.Thread"), $"{how}: the split view opened a thread page.");

                    // The thread stays open through a load of the list, though no row of the list is it.
                    // Pin of Dave's row loads the list each time: the first pass pins it, the second takes the pin off.
                    int loads = App.Loads();
                    AutomationElement? pin = null;
                    AppDriver.WaitUntil(() => (pin = App.Find("Row_1_7").FindFirstDescendant(cf => cf.ByAutomationId("PinButton"))) is not null,
                        AppDriver.DefaultTimeout, () => "Dave's row has no Pin.");
                    pin!.Patterns.Invoke.Pattern.Invoke();
                    App.WaitForLoads(loads + 1);
                    AppDriver.AssertHolds(() => App.TryFind("ReaderMessage_10") is not null, TimeSpan.FromMilliseconds(500), () => $"{how}: a load of the list closed the thread.");
                    App.Find("Row_1_7").Patterns.SelectionItem.Pattern.Select();
                    App.WaitForGone("ReaderMessage_10");
                }
            }
        }
    }

    /// <summary>
    /// A bundle page has Complete all on its date groups. It marks the rows of the bundle as done in one undoable
    /// action, and Undo brings them back.
    /// </summary>
    [TestMethod]
    public void SweepOnBundlePageAndUndo()
    {
        OpenWithKey("Bundle_notifications");
        App.Find("Page.Bundle_notifications");
        App.Find("Row_1_9");

        App.Find("Sweep_Yesterday").Patterns.Invoke.Pattern.Invoke();
        Assert.AreEqual("Marked as done (2 conversations)", App.WaitForText("UndoToast"));
        App.WaitForGone("Row_1_9");
        App.WaitForGone("Row_2_2");

        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        App.Find("Row_1_9");
        App.Find("Row_2_2");
        App.Find("Page.Bundle_notifications");
    }

    /// <summary>
    /// List mode: a thread opens from a bundle page as its own page. Back shows the bundle page, and its Back the Smart
    /// Inbox.
    /// </summary>
    [TestMethod]
    public void OpenThreadFromBundlePageThenBackTwice()
    {
        SwitchToListMode();
        OpenWithKey("Bundle_notifications");
        App.Find("Page.Bundle_notifications");
        OpenWithKey("Row_1_9");
        App.Find("Page.Thread");
        WaitSubject("Your statement is ready");

        App.GoBack();
        App.WaitForGone("Page.Thread");
        App.Find("Page.Bundle_notifications");
        WaitTitle("Notifications");

        WaitBackShown().Patterns.Invoke.Pattern.Invoke();
        WaitTitle("Smart Inbox");
        App.WaitForGone("Page.Bundle_notifications");
        AppDriver.WaitUntil(IsBackHidden, AppDriver.DefaultTimeout, () => "Back still shows.");
    }

    /// <summary>
    /// Split view: Done on Carol's thread, kept open beside the Notifications page, marks it as done and closes the
    /// reader. The page keeps its rows (Bank and Build failed).
    /// </summary>
    [TestMethod]
    public void DoneOnKeptThreadBesideBundlePage()
    {
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.Find("ReaderMessage_6");
        OpenWithKey("Bundle_notifications");
        App.Find("Page.Bundle_notifications");
        Assert.AreEqual("Trip photos", App.WaitForText("ReaderSubject"));

        App.Find("TopBar.Done").Patterns.Invoke.Pattern.Invoke();
        StringAssert.StartsWith(App.WaitForText("UndoToast"), "Marked as done");
        App.WaitForGone("ReaderMessage_6");
        App.Find("Page.Bundle_notifications");
        AppDriver.WaitUntil(() => ListItems().SequenceEqual(["Row_1_9", "Row_2_2"]), AppDriver.DefaultTimeout,
            () => $"The page lists {string.Join(", ", ListItems())}.");
    }

    /// <summary>
    /// List mode: Pin on the page of a thread from a bundle page moves the thread out of the bundle, but not out of
    /// the Smart Inbox, so the page stays.
    /// </summary>
    [TestMethod]
    public void PinOnThreadFromBundlePageKeepsPage()
    {
        SwitchToListMode();
        OpenWithKey("Bundle_notifications");
        App.Find("Page.Bundle_notifications");
        OpenWithKey("Row_1_9");
        App.Find("ReaderMessage_9");

        App.Find("TopBar.Pin").AsButton().Invoke();
        Assert.AreEqual("Pinned", App.WaitForText("UndoToast"));
        AppDriver.AssertHolds(() => App.TryFind("Page.Thread") is not null, TimeSpan.FromSeconds(1), () => "The pin closed the thread page.");
        WaitSubject("Your statement is ready");
    }

    /// <summary>
    /// List mode: Pinned (Alice) and Priority (Bob) rows are conversations, so each opens as a thread page, not as a
    /// bundle page.
    /// </summary>
    [TestMethod]
    public void PinnedAndPriorityRowsOpenAsThreads()
    {
        SwitchToListMode();
        foreach (string row in (string[])["Row_1_2", "Row_1_3"])
        {
            OpenWithKey(row);
            string message = "ReaderMessage_" + row[(row.LastIndexOf('_') + 1)..];
            AppDriver.WaitUntil(() => App.TryFind("Page.Thread") is not null && App.TryFind(message) is not null, AppDriver.DefaultTimeout,
                () => $"{row} did not open as a thread page.");
            Assert.IsNull(App.TryFind("Page.Bundle_pinned") ?? App.TryFind("Page.Bundle_priority"), "A block opened as a bundle page.");

            App.GoBack();
            App.WaitForGone("Page.Thread");
            WaitTitle("Smart Inbox");
        }
    }

    /// <summary>
    /// List mode: a click on a date header opens no page, so Back stays hidden. The test checks that the point of the
    /// click is on the header, so a click that went elsewhere cannot pass.
    /// </summary>
    [TestMethod]
    public void DateGroupsDoNotPush()
    {
        SwitchToListMode();
        AutomationElement group = App.Find("DateGroup_Today");
        AppDriver.WaitUntil(() => !group.BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout, () => "The Today header has no place on the screen.");
        Rectangle header = group.BoundingRectangle;
        var point        = new Point(header.Left + (header.Height / 2), header.Top + (header.Height / 2));
        AutomationElement? hit = App.Automation.FromPoint(point);
        Assert.IsTrue(hit is not null && hit.ControlType != ControlType.ListItem && header.IntersectsWith(hit.BoundingRectangle),
            $"The point {point} is not on the header {header}: {hit?.Properties.AutomationId.ValueOrDefault} {hit?.BoundingRectangle}.");
        App.Click(point);
        AppDriver.AssertHolds(() => IsBackHidden() && Title() == "Smart Inbox", TimeSpan.FromMilliseconds(800), () => $"A date header made a page: the title is '{Title()}'.");
    }

    /// <summary>
    /// With the Gatekeeper on, the sidebar has no New Senders item. New senders show at the top of the Smart Inbox.
    /// </summary>
    [TestMethod]
    public void NoNewSendersNavItem()
    {
        App.Find("Gatekeeper.Strip");
        App.Find("NavSmart");
        Assert.IsNull(App.TryFind("NavNewSenders"), "The sidebar has a New Senders item.");
    }

    /// <summary>
    /// List mode: a result of a search opens as a thread page. Back shows the results again, with the query still in
    /// the search box.
    /// </summary>
    [TestMethod]
    public void SearchThenThreadThenBack()
    {
        SwitchToListMode();
        SearchEdit().Patterns.Value.Pattern.SetValue("Quarterly");
        WaitTitle("Search");
        App.WaitForGone("Row_1_6");

        OpenWithKey("Row_1_7");
        App.Find("Page.Thread");
        App.GoBack();

        App.WaitForGone("Page.Thread");
        WaitTitle("Search");
        App.Find("Row_1_7");
        Assert.AreEqual("Quarterly", SearchEdit().Patterns.Value.Pattern.Value.Value, "The query left the search box.");
    }

    /// <summary>
    /// A thread page whose thread was marked as done from somewhere else (here a notification button, while Sent
    /// shows) is skipped on Back. Back lands on the Smart Inbox, and a second Back finds nothing more: no empty
    /// thread page.
    /// </summary>
    [TestMethod]
    public void GoneThreadIsSkippedOnBack()
    {
        SwitchToListMode();
        OpenWithKey("Row_1_6");
        App.Find("ReaderMessage_6");
        App.Navigate("NavSent");
        WaitTitle("Sent");

        App.LaunchAgain("--toast", "action=done&account=1&thread=103&id=6");
        Assert.AreEqual("Marked as done", App.WaitForText("UndoToast"));

        App.GoBack();
        WaitTitle("Smart Inbox");
        Assert.IsNull(App.TryFind("Page.Thread"), "Back showed the page of the done thread.");
        App.WaitForGone("Row_1_6");

        AppDriver.WaitUntil(IsBackHidden, AppDriver.DefaultTimeout, () => "Back still shows.");
        App.Find("SmartInboxList").Focus();
        App.TypeSimultaneously(VirtualKeyShort.ALT, VirtualKeyShort.LEFT);
        AppDriver.AssertHolds(() => App.TryFind("Page.Thread") is null, TimeSpan.FromMilliseconds(800), () => "The second Back showed a thread page.");
        Assert.AreEqual("Smart Inbox", Title());
    }

    /// <summary>
    /// Toggle view from the command bar on a thread page shows the split view, with the thread in the reader and its
    /// row selected. Toggle view again shows the thread page again.
    /// </summary>
    [TestMethod]
    public void ModeSwitchOnThreadPage()
    {
        SwitchToListMode();
        OpenWithKey("Row_1_6");
        App.Find("ReaderMessage_6");
        WaitSubject("Trip photos");

        RunToggleView();
        App.Find("Main.ReaderColumn");
        App.WaitForGone("Page.Thread");
        Assert.AreEqual("Trip photos", App.WaitForText("ReaderSubject"));
        AppDriver.WaitUntil(() => App.Find("Row_1_6").Patterns.SelectionItem.Pattern.IsSelected.Value, AppDriver.DefaultTimeout,
            () => "The row of the thread is not selected.");

        RunToggleView();
        App.WaitForGone("Main.ReaderColumn");
        App.Find("Page.Thread");
        WaitSubject("Trip photos");
    }

    // Opens a bundle page in list mode, then in the split view, by the mouse or by Enter, and checks the page and the
    // Back from it. In the split view the reader keeps Carol's thread, and a row of the page opens in the reader.
    private void AssertBundlePageInBothModes(string section, string title, string[] rows, bool mouse)
    {
        foreach (bool list in (bool[])[true, false])
        {
            if (list)
            {
                SwitchToListMode();
            }
            else
            {
                App.SetViewMode("Split");
                App.Find("Main.ReaderColumn");
                App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
                Assert.AreEqual("Trip photos", App.WaitForText("ReaderSubject"));
            }

            if (mouse)
            {
                ClickRow("Bundle_" + section);
            }
            else
            {
                OpenWithKey("Bundle_" + section);
            }

            AutomationElement page = App.Find("Page.Bundle_" + section);
            WaitTitle(title);
            Assert.AreEqual("All accounts", App.Find("TopBar.Subtitle").Name);
            AppDriver.WaitUntil(() => ListItems().SequenceEqual(rows.Order()), AppDriver.DefaultTimeout,
                () => $"The page lists {string.Join(", ", ListItems())}.");
            Assert.IsNotNull(page.FindFirstDescendant(cf => cf.ByAutomationId(rows[0])), "The rows are not on the page.");
            Assert.IsTrue(App.Find("NavSmart").Patterns.SelectionItem.Pattern.IsSelected.Value, "The sidebar does not keep Smart Inbox selected.");
            if (!list)
            {
                App.Find("Main.ReaderColumn");
                AppDriver.AssertHolds(() => App.TryFind("ReaderSubject")?.Name == "Trip photos", TimeSpan.FromMilliseconds(500), () => "The bundle page closed the reader.");

                App.Find(rows[0]).Patterns.SelectionItem.Pattern.Select();
                AppDriver.WaitUntil(() => App.TryFind("ReaderSubject")?.Name is { } subject && subject != "Trip photos", AppDriver.DefaultTimeout,
                    () => "The row of the page did not open in the reader.");
                Assert.IsNull(App.TryFind("Page.Thread"), "The split view opened a thread page.");
                App.Find("Page.Bundle_" + section);
            }

            if (section == "notifications" && list)
            {
                // A click on the empty end of the list takes the focus and the pointer off the buttons, so the
                // screenshot has no tooltip and no focus ring.
                Rectangle area = App.Find("SmartInboxList").BoundingRectangle;
                App.Click(new Point(area.Left + (area.Width / 2), area.Bottom - 40));
                App.Screenshot("NavigationTests-bundle-page.png");
            }

            WaitBackShown().Patterns.Invoke.Pattern.Invoke();
            WaitTitle("Smart Inbox");
            App.WaitForGone("Page.Bundle_" + section);
            AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "Bundle_" + section, AppDriver.DefaultTimeout,
                () => $"The focus is on '{App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault}'.");
        }
    }

    // Opens a row or a bundle row with Enter, which does what a click does.
    private void OpenWithKey(string rowId)
    {
        AutomationElement row = App.Find(rowId);
        row.Patterns.ScrollItem.Pattern.ScrollIntoView();
        row.Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == rowId, AppDriver.DefaultTimeout,
            () => $"The focus is not on {rowId}.");
        App.Type(VirtualKeyShort.RETURN);
    }

    // The rows and bundle rows of the list, sorted.
    private List<string> ListItems() =>
        [.. App.Find("SmartInboxList").FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem))
            .Select(item => item.Properties.AutomationId.ValueOrDefault ?? "")
            .Where(id => id.StartsWith("Row_", StringComparison.Ordinal) || id.StartsWith("Bundle_", StringComparison.Ordinal))
            .Order()];

    // Switches to list mode in Settings.
    private void SwitchToListMode()
    {
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
    }

    // Runs Toggle view from the command bar.
    private void RunToggleView()
    {
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_K);
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "CommandBar.Input", AppDriver.DefaultTimeout,
            () => "The command bar has no focus.");
        App.Type("toggle view");
        AppDriver.WaitUntil(() => App.Find("CommandBar.List").FindAllChildren().FirstOrDefault(row => row.Patterns.SelectionItem.PatternOrDefault?.IsSelected.ValueOrDefault == true)?
                .Properties.AutomationId.ValueOrDefault == "Command_ToggleView", AppDriver.DefaultTimeout, () => "Toggle view is not the selected command.");
        App.Type(VirtualKeyShort.RETURN);
        App.WaitForGone("CommandBar");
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

    // The click on a notification of Carol's newest message, as the notification gives it.
    private const string CarolLaunch = "action=open&account=1&thread=103&id=6";

    // Opens Notifications, then the Bank thread from it as a thread page. Needs list mode.
    private void GoToThreadPageThroughBundle()
    {
        OpenWithKey("Bundle_notifications");
        App.Find("Page.Bundle_notifications");
        OpenWithKey("Row_1_9");
        App.Find("Page.Thread");
        WaitSubject("Your statement is ready");
    }

    // Clicks a mouse button over the middle of an element, as a person does.
    private void MouseButtonOver(string automationId, MouseButton button)
    {
        App.EnsureForeground();
        Rectangle box = App.Find(automationId).BoundingRectangle;
        Mouse.Click(new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2)), button);
    }

    // The display scale: ☰ is 40 DIP wide.
    private double Scale() => App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;

    private Rectangle TitleBounds() => App.Find("TopBar.Title").BoundingRectangle;

    private bool IsBackHidden() => App.TryFind("ListBack") is not { } back || back.Properties.IsOffscreen.ValueOrDefault;

    private AutomationElement WaitBackShown()
    {
        AutomationElement? back = null;
        AppDriver.WaitUntil(() => (back = App.TryFind("ListBack")) is not null && !back.Properties.IsOffscreen.ValueOrDefault && !back.BoundingRectangle.IsEmpty,
            AppDriver.DefaultTimeout, () => "Back does not show.");
        return back!;
    }

    private string Title() => App.TryFind("TopBar.Title")?.Name ?? "";

    // A thread page shows the subject at the top of the reader.
    private void WaitSubject(string subject) =>
        AppDriver.WaitUntil(() => App.TryFind("ReaderSubject")?.Name == subject, AppDriver.DefaultTimeout,
            () => $"The subject is '{App.TryFind("ReaderSubject")?.Name}', not '{subject}'.");

    private void WaitTitle(string title) =>
        AppDriver.WaitUntil(() => Title() == title, AppDriver.DefaultTimeout, () => $"The title is '{Title()}', not '{title}'.");

    private AutomationElement SearchEdit()
    {
        AutomationElement box = App.Find("Main.Search");
        return box.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)) ?? box;
    }

    // The center of the search box is within 2 px of the center of the window.
    private void AssertSearchCentered()
    {
        Rectangle box    = App.Find("Main.Search").BoundingRectangle;
        Rectangle window = App.MainWindow.BoundingRectangle;
        double offset    = Math.Abs((box.Left + (box.Width / 2.0)) - (window.Left + (window.Width / 2.0)));
        Assert.IsTrue(offset <= 2 * Scale(), $"The search box is {offset:0} px from the center. Box {box}, window {window}.");
    }

    // The width of the pane in DIP: from the left edge of the client area (4 DIP left of ☰: the edge column and the
    // margin of ☰) to the island.
    private double PaneWidth(double scale) =>
        (App.Find("Main.Island").BoundingRectangle.Left - (App.Find("Main.MenuButton").BoundingRectangle.Left - (4 * scale))) / scale;

    private void WaitPane(double width, double scale) =>
        AppDriver.WaitUntil(() => Math.Abs(PaneWidth(scale) - width) <= 1, AppDriver.DefaultTimeout,
            () => $"The pane is {PaneWidth(scale):0.#} DIP wide, not {width}.");

    // The first row of the list on screen.
    private string FirstRowId()
    {
        string id = "";
        AppDriver.WaitUntil(() => (id = App.Find("SmartInboxList").FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem))
            .Select(item => item.Properties.AutomationId.ValueOrDefault ?? "").FirstOrDefault(name => name.StartsWith("Row_", StringComparison.Ordinal)) ?? "").Length > 0,
            AppDriver.DefaultTimeout, () => "The list has no rows.");
        return id;
    }

    // Selects a row and puts the keyboard focus on it.
    private void FocusRow(string rowId)
    {
        AutomationElement row = App.Find(rowId);
        row.Patterns.SelectionItem.Pattern.Select();
        row.Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == rowId, AppDriver.DefaultTimeout,
            () => $"The focus is not on {rowId}.");
    }

    // The lines of sync-now.txt, one for each sync now that the app asked for.
    private int SyncNowCount()
    {
        string file = Path.Combine(App.DataDir, "sync-now.txt");
        try
        {
            return File.Exists(file) ? File.ReadAllLines(file).Length : 0;
        }
        catch (IOException)
        {
            return -1;
        }
    }
}
