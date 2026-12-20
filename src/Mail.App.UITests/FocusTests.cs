using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// Keyboard-only focus rings: a focus move after a mouse action has the Pointer state, so no ring shows. A focus move
/// after a key has the Keyboard state, so the ring shows. The test build writes the focus status on the root of the
/// main window.
/// </summary>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class FocusTests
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
    /// A click on a row in the split view leaves the focus without the Keyboard state, also after the reload that
    /// marks the mail read.
    /// </summary>
    [TestMethod]
    public void RowClickLeavesPointerFocus()
    {
        ClickRow("Row_1_3");
        App.WaitForText("ReaderSubject");
        AssertNoKeyboardFocus("the row click");
        App.Screenshot("FocusTests-no-ring-after-click.png");
    }

    /// <summary>
    /// A click on Delete of the hover strip removes the row. After the reload the focus has no Keyboard state.
    /// </summary>
    [TestMethod]
    public void HoverDeleteLeavesNoKeyboardFocus()
    {
        App.EnsureForeground();
        App.Find("Row_1_7").Patterns.ScrollItem.Pattern.ScrollIntoView();
        App.WaitForSteadyBounds("Row_1_7");

        // A reload can make a new row under a still pointer, so each try moves the pointer again.
        AutomationElement? delete = null;
        AppDriver.WaitUntil(
            () =>
            {
                Rectangle row = App.Find("Row_1_7").BoundingRectangle;
                AppDriver.Hover(new Point(row.X + (row.Width / 2), row.Y + (row.Height / 2)));
                return AppDriver.TryWaitUntil(() => (delete = App.Find("Row_1_7").FindFirstDescendant(cf => cf.ByAutomationId("DeleteButton"))) is { BoundingRectangle.IsEmpty: false },
                    TimeSpan.FromMilliseconds(200));
            },
            AppDriver.DefaultTimeout, () => "Row_1_7 shows no Delete button.");
        Rectangle button = AppDriver.WaitForSteadyBounds(delete!);
        App.Click(new Point(button.X + (button.Width / 2), button.Y + (button.Height / 2)));
        App.WaitForGone("Row_1_7");
        AssertNoKeyboardFocus("Delete of the hover strip");
    }

    /// <summary>
    /// A click on Back of a bundle page goes back to the Smart Inbox. The focused bundle row has no Keyboard state.
    /// </summary>
    [TestMethod]
    public void BackButtonClickLeavesNoKeyboardFocus()
    {
        ClickRow("Bundle_notifications");
        App.Find("Page.Bundle_notifications");
        Rectangle back = App.WaitForSteadyBounds("ListBack");
        App.Click(new Point(back.X + (back.Width / 2), back.Y + (back.Height / 2)));
        App.WaitForGone("Page.Bundle_notifications");
        AssertNoKeyboardFocus("Back of the bundle page");
        Assert.IsTrue(App.FocusStatus().StartsWith("focus:Bundle_notifications", StringComparison.Ordinal),
            $"After Back the focus is not on the Notifications row: '{App.FocusStatus()}'.");
    }

    /// <summary>
    /// List mode: a click on Back of a thread page goes back to the list. The focused row has no Keyboard state, so
    /// no ring shows (the reader header buttons use TopBarButtonStyle, with rings for key input only).
    /// </summary>
    [TestMethod]
    public void ReaderBackClickLeavesNoKeyboardFocus()
    {
        OpenPageWithClick("Row_1_6");
        Rectangle back = App.Find("ReaderBack").BoundingRectangle;
        App.Click(new Point(back.X + (back.Width / 2), back.Y + (back.Height / 2)));
        App.WaitForGone("Page.Thread");
        AssertNoKeyboardFocus("Back of the thread page", row: true);
    }

    /// <summary>
    /// Dark theme: a click on the sun button of the action row switches the colors and leaves no ring on it.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task DarkToggleClickLeavesNoKeyboardFocus()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--theme", "dark");
        App.Find("Row_1_6");
        ClickRow("Row_1_3");
        AppDriver.WaitUntil(() => App.TryFind("TopBar.DarkToggle") is { IsOffscreen: false }, AppDriver.DefaultTimeout, () => "No sun button.");
        Rectangle toggle = App.WaitForSteadyBounds("TopBar.DarkToggle");
        App.Click(new Point(toggle.X + (toggle.Width / 2), toggle.Y + (toggle.Height / 2)));
        AppDriver.WaitUntil(() => App.TryFind("TopBar.DarkToggle")?.Name == "Show dark colors", AppDriver.DefaultTimeout,
            () => $"The button is '{App.TryFind("TopBar.DarkToggle")?.Name}'.");
        AssertNoKeyboardFocus("a click on the sun button");
    }

    /// <summary>
    /// Enter on the Notifications row opens its page and puts the keyboard focus on its first row, so J, K and Enter
    /// go on in the list, not on the ☰ button.
    /// </summary>
    [TestMethod]
    public void EnterOnBundleFocusesItsList()
    {
        AutomationElement bundle = App.Find("Bundle_notifications");
        bundle.Patterns.ScrollItem.Pattern.ScrollIntoView();
        bundle.Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "Bundle_notifications", AppDriver.DefaultTimeout,
            () => "The focus is not on the Notifications row.");
        App.Type(VirtualKeyShort.RETURN);
        App.Find("Page.Bundle_notifications");
        string status = "";
        AppDriver.WaitUntil(() => (status = App.FocusStatus()).StartsWith("focus:Row_", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"After Enter on the Notifications row the focus status is '{status}'.");
    }

    /// <summary>
    /// The first load of a bundle page fails. A later reload, here for new mail, does not take the focus from the
    /// compose pane: a typed letter there must never run a shortcut of the list.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task FailedBundleLoadDoesNotTakeFocusLater()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--fail-bundle-load");
        App.Find("Row_1_6");
        AutomationElement bundle = App.Find("Bundle_notifications");
        bundle.Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "Bundle_notifications", AppDriver.DefaultTimeout,
            () => "The focus is not on the Notifications row.");
        App.Type(VirtualKeyShort.RETURN);
        App.Find("Page.Bundle_notifications");
        int loads = App.Loads();

        App.Find("TopBar.Compose").Patterns.Invoke.Pattern.Invoke();
        App.Find("ComposeTo").Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "ComposeTo", AppDriver.DefaultTimeout,
            () => "The focus is not in To.");

        App.LaunchAgain("--new-mail", "1");
        App.WaitForLoads(loads + 1);
        string focused = "";
        AppDriver.WaitUntil(() => (focused = App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault ?? "") is { Length: > 0 }, AppDriver.DefaultTimeout,
            () => "No element has the focus.");
        Assert.AreEqual("ComposeTo", focused, "The reload took the focus from the compose pane.");
    }

    /// <summary>
    /// A click with the real mouse on a view of the sidebar shows no focus ring there.
    /// </summary>
    [TestMethod]
    public void NavItemClickLeavesNoKeyboardFocus()
    {
        foreach (string id in (string[])["NavSent", "NavSmart"])
        {
            Rectangle item = App.Find(id).BoundingRectangle;
            App.Click(new Point(item.X + (item.Width / 2), item.Y + (item.Height / 2)));
            AssertNoKeyboardFocus("a click on " + id);
        }
    }

    /// <summary>
    /// List mode: the back button of the mouse goes back to the list. The focused row has no Keyboard state.
    /// </summary>
    [TestMethod]
    public void MouseBackButtonLeavesNoKeyboardFocus()
    {
        OpenPageWithClick("Row_1_6");
        Rectangle page = App.Find("Page.Thread").BoundingRectangle;
        Mouse.Click(new Point(page.X + (page.Width / 2), page.Y + (page.Height / 2)), MouseButton.XButton1);
        App.WaitForGone("Page.Thread");
        AssertNoKeyboardFocus("the back button of the mouse", row: true);
    }

    /// <summary>
    /// J moves the selection to the next row without a ring, also after the reload. Takes the screenshot.
    /// </summary>
    [TestMethod]
    public void JLeavesNoRing()
    {
        ClickRow("Row_1_3");
        App.WaitForText("ReaderSubject");
        App.Type(VirtualKeyShort.KEY_J);
        string status = "";
        AppDriver.WaitUntil(() => (status = App.FocusStatus()).StartsWith("focus:Row_", StringComparison.Ordinal) && !status.StartsWith("focus:Row_1_3:", StringComparison.Ordinal),
            AppDriver.DefaultTimeout, () => $"After J the focus status is '{status}'.");
        AssertNoKeyboardFocus("J", row: true);
        App.Screenshot("task-10-after-j.png");
    }

    /// <summary>
    /// Down moves the focus through the rows without a ring, and Down in the navigation pane after a click moves its
    /// focus without a ring too.
    /// </summary>
    [TestMethod]
    public void ArrowsMoveFocusWithoutRing()
    {
        ClickRow("Row_1_3");
        App.WaitForText("ReaderSubject");
        string first = App.FocusStatus();
        App.Type(VirtualKeyShort.DOWN);
        App.Type(VirtualKeyShort.DOWN);
        string status = "";
        AppDriver.WaitUntil(() => (status = App.FocusStatus()) != first && (status.StartsWith("focus:Row_", StringComparison.Ordinal) || status.StartsWith("focus:Bundle_", StringComparison.Ordinal)),
            AppDriver.DefaultTimeout, () => $"After Down the focus status is '{status}'.");
        AssertNoKeyboardFocus("Down in the list");

        Rectangle nav = App.Find("NavSmart").BoundingRectangle;
        App.Click(new Point(nav.X + (nav.Width / 2), nav.Y + (nav.Height / 2)));
        AssertNoKeyboardFocus("the nav click");
        string before = App.FocusStatus();
        App.Type(VirtualKeyShort.DOWN);
        AppDriver.WaitUntil(() => (status = App.FocusStatus()) != before, AppDriver.DefaultTimeout, () => $"Down in the nav did not move the focus: '{status}'.");
        AssertNoKeyboardFocus("Down in the nav");
    }

    /// <summary>
    /// List mode, Enter opens a row as a page and Esc goes back. The row has the focus again, without a ring.
    /// </summary>
    [TestMethod]
    public void EscBackLeavesNoRing()
    {
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        App.Find("Row_1_6").Focus();
        App.Type(VirtualKeyShort.RETURN);
        App.Find("Page.Thread");
        App.Type(VirtualKeyShort.ESCAPE);
        App.WaitForGone("Page.Thread");
        AssertNoKeyboardFocus("Esc on the thread page", row: true);
    }

    /// <summary>
    /// Tab and Shift + Tab after a click show the ring, and J right after them, with no click in between, moves the
    /// focus without one. Takes the screenshot.
    /// </summary>
    [TestMethod]
    public void TabStillShowsRing()
    {
        ClickRow("Row_1_3");
        App.WaitForText("ReaderSubject");
        AssertNoKeyboardFocus("the row click");
        string status = "";

        App.Type(VirtualKeyShort.TAB);
        AppDriver.WaitUntil(() => (status = App.FocusStatus()).EndsWith(":Keyboard", StringComparison.Ordinal), AppDriver.DefaultTimeout, () => $"After Tab the focus status is '{status}'.");
        App.Screenshot("task-10-after-tab.png");

        Keyboard.TypeSimultaneously(VirtualKeyShort.SHIFT, VirtualKeyShort.TAB);
        AppDriver.WaitUntil(() => (status = App.FocusStatus()).EndsWith(":Keyboard", StringComparison.Ordinal), AppDriver.DefaultTimeout, () => $"After Shift + Tab the focus status is '{status}'.");

        // J moves the selection to the next row, and the focus that it moves has no ring.
        App.Type(VirtualKeyShort.KEY_J);
        AppDriver.WaitUntil(() => (status = App.FocusStatus()).StartsWith("focus:Row_", StringComparison.Ordinal) && !status.StartsWith("focus:Row_1_3:", StringComparison.Ordinal),
            AppDriver.DefaultTimeout, () => $"After Tab and J the focus status is '{status}'.");
        Assert.IsFalse(status.EndsWith(":Keyboard", StringComparison.Ordinal), $"After Tab and J the focus status is '{status}'.");
    }

    /// <summary>
    /// After a click on a row, Tab moves the focus, and the newly focused element has the Keyboard state.
    /// </summary>
    [TestMethod]
    public void TabShowsKeyboardFocusAfterClick()
    {
        ClickRow("Row_1_3");
        App.WaitForText("ReaderSubject");
        AssertNoKeyboardFocus("the row click");

        App.Type(VirtualKeyShort.TAB);
        string status = "";
        AppDriver.WaitUntil(() => (status = App.FocusStatus()).EndsWith(":Keyboard", StringComparison.Ordinal),
            AppDriver.DefaultTimeout, () => $"After Tab the focus status is '{status}'.");
    }

    /// <summary>
    /// List mode: a click opens the thread page of Carol, and a click on her collapsed first message expands it. The
    /// focus has no Keyboard state after each click, also when it moves to the link in her text.
    /// </summary>
    [TestMethod]
    public void MouseOpenAndExpandLeaveNoKeyboardFocus()
    {
        OpenPageWithClick("Row_1_6");
        AssertNoKeyboardFocus("the click that opens the thread");

        App.Find("ReaderScroller").Patterns.Scroll.Pattern.SetScrollPercent(-1, 0);
        Rectangle card = App.WaitForSteadyBounds("MessageCard_4");
        App.Click(new Point(card.X + (card.Width / 2), card.Y + (card.Height / 2)));
        App.Find("MailText_4");
        AssertNoKeyboardFocus("the click that expands a message");
        App.Screenshot("FocusTests-no-ring-after-expand.png");
    }

    /// <summary>
    /// Tab onto a collapsed message shows its ring inside the card. Takes the screenshot.
    /// </summary>
    [TestMethod]
    public void TabRingOfCollapsedMessage()
    {
        ClickRow("Row_1_6");
        App.Find("MailText_6");
        App.Find("ReaderScroller").Patterns.Scroll.Pattern.SetScrollPercent(-1, 0);
        var seen = new List<string>();
        for (int i = 0; i < 30 && App.FocusStatus() != "focus:MessageExpand_5:Keyboard"; i++)
        {
            string before = App.FocusStatus();
            App.Type(VirtualKeyShort.TAB);
            AppDriver.TryWaitUntil(() => App.FocusStatus() != before, TimeSpan.FromSeconds(1));
            seen.Add(App.FocusStatus());
        }

        Assert.AreEqual("focus:MessageExpand_5:Keyboard", App.FocusStatus(), $"Tab never reached the collapsed message: {string.Join(", ", seen)}.");
        App.Screenshot("FocusTests-collapsed-tab-ring.png");
    }

    // Switches to list mode and opens the thread page of a row with a click.
    private void OpenPageWithClick(string rowId)
    {
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        ClickRow(rowId);
        string message = "ReaderMessage_" + rowId[(rowId.LastIndexOf('_') + 1)..];
        AppDriver.WaitUntil(() => App.TryFind("Page.Thread") is not null && App.TryFind(message) is not null, AppDriver.DefaultTimeout,
            () => $"No thread page of {rowId}.");
        App.WaitForSteadyBounds(message);
    }

    // Clicks the middle of a row with the real mouse, as a person does.
    private void ClickRow(string rowId)
    {
        App.EnsureForeground();
        App.Find(rowId).Patterns.ScrollItem.Pattern.ScrollIntoView();
        Rectangle bounds = Rectangle.Empty;
        AppDriver.WaitUntil(() => !(bounds = App.Find(rowId).BoundingRectangle).IsEmpty, AppDriver.DefaultTimeout, () => $"{rowId} has no bounds.");
        bounds = App.WaitForSteadyBounds(rowId);
        App.Click(new Point(bounds.X + (bounds.Width / 2), bounds.Y + (bounds.Height / 2)));
    }

    /// <summary>
    /// A click in the HTML mail of Bob puts the focus in the mail for Ctrl+C, with no Keyboard state,
    /// so no ring shows.
    /// </summary>
    [TestMethod]
    public void CanvasFocusIsKeyboardOnlyRing()
    {
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        ClickRow("Row_1_3");
        AppDriver.WaitUntil(() => (App.TryFind("MailCanvas_3")?.Properties.ItemStatus.ValueOrDefault ?? "").Contains(";colors:", StringComparison.Ordinal),
            AppDriver.DefaultTimeout, () => "The mail of Bob is not drawn.");
        App.WaitForSteadyBounds("MailScroll_3");

        // Empty paper at the right end of the first line
        Rectangle mail = App.Find("MailScroll_3").BoundingRectangle;
        App.Click(new Point(mail.Right - (int)(20 * scale), mail.Top + (int)(10 * scale)));

        AssertNoKeyboardFocus("a click in the mail");
        StringAssert.StartsWith(App.FocusStatus(), "focus:MailScroll_3:");
    }

    // Waits for a focus status, then checks that the focused element has no Keyboard state through the reloads after
    // the action. With row true, the focus must be on a row.
    private void AssertNoKeyboardFocus(string action, bool row = false)
    {
        string status = "";
        AppDriver.WaitUntil(() => (status = App.FocusStatus()).StartsWith("focus:", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"After {action} there is no focus status.");
        AppDriver.AssertHolds(() => !(status = App.FocusStatus()).EndsWith(":Keyboard", StringComparison.Ordinal), TimeSpan.FromSeconds(1.5),
            () => $"After {action} the focus has the Keyboard state: '{status}'.");
        if (row)
        {
            Assert.IsTrue(status.StartsWith("focus:Row_", StringComparison.Ordinal), $"After {action} the focus is not on a row: '{status}'.");
        }
    }
}
