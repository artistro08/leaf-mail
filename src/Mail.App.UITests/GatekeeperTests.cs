using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The Gatekeeper strip at the top of the Smart Inbox, driven in the real app on the seeded mailboxes.
/// </summary>
/// <remarks>
/// The seed turns the Gatekeeper on. Sam (row 1_11, "Hello from a new sender") is the only new sender.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class GatekeeperTests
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
    /// While the Gatekeeper is on, the strip shows a card for Sam with the subject, Accept and Block. Accept all and Block all are in the menu of the strip. Other views do not show it.
    /// </summary>
    [TestMethod]
    public void GatekeeperStripShowsWhenOn()
    {
        App.Find("Gatekeeper.Strip");
        App.Find("GkCard_1_11");
        App.Find("GkAccept_1_11");
        App.Find("GkSubject_1_11");
        App.Find("GkBlock_1_11");
        OpenStripMenu();
        App.Find("Gatekeeper.AcceptAll");
        App.Find("Gatekeeper.BlockAll");
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.ESCAPE);
        App.WaitForGone("Gatekeeper.AcceptAll");

        App.Navigate("NavPinned");
        App.WaitForGone("Gatekeeper.Strip");
    }

    /// <summary>
    /// The strip is "New senders N" over one row of cards. No two parts of the strip overlap, the cards share one
    /// line, and each card holds the name, the address, the subject, Accept and Block, each apart from the others.
    /// </summary>
    [TestMethod]
    public void GatekeeperCardsSitInOneRowWithoutOverlap()
    {
        App.Find("GkCard_1_11");
        string[] parts = ["Gatekeeper.Open", "Gatekeeper.More", "GkName_1_11", "GkAddress_1_11", "GkSubject_1_11", "GkAccept_1_11", "GkBlock_1_11"];
        List<(string Id, Rectangle Box)> boxes = [.. parts.Select(id => (id, App.Find(id).BoundingRectangle))];
        foreach ((string id, Rectangle box) in boxes)
        {
            Assert.IsFalse(box.IsEmpty, $"{id} has no bounds.");
        }

        for (int i = 0; i < boxes.Count; i++)
        {
            for (int j = i + 1; j < boxes.Count; j++)
            {
                Assert.IsFalse(boxes[i].Box.IntersectsWith(boxes[j].Box), $"{boxes[i].Id} {boxes[i].Box} overlaps {boxes[j].Id} {boxes[j].Box}.");
            }
        }

        Rectangle card = App.Find("GkCard_1_11").BoundingRectangle;
        Rectangle open = App.Find("Gatekeeper.Open").BoundingRectangle;
        Assert.IsTrue(card.Top >= open.Bottom, $"The card {card} is not under \"New senders\" {open}.");
        foreach (string id in parts.Skip(2))
        {
            Assert.IsTrue(card.Contains(App.Find(id).BoundingRectangle), $"{id} is not inside the card {card}.");
        }

        List<AutomationElement> cards = [.. App.Find("Gatekeeper.Strip").FindAllDescendants()
            .Where(element => element.Properties.AutomationId.ValueOrDefault?.StartsWith("GkCard_", StringComparison.Ordinal) == true)];
        Assert.IsTrue(cards.All(other => Math.Abs(other.BoundingRectangle.Top - card.Top) <= 1), "The cards are not on one line.");
        Assert.AreEqual("New senders, 1", App.Find("Gatekeeper.Open").Name, "\"New senders\" does not show the count.");
    }

    /// <summary>
    /// "New senders N ›" opens the New Senders page, and Back shows the Smart Inbox again. G then N does the same. In
    /// the light theme, for the screenshot.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task NewSendersLabelOpensPage()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--theme", "light");
        App.Find("Row_1_6");
        App.Find("Gatekeeper.Open").Patterns.Invoke.Pattern.Invoke();
        WaitTitle("New Senders");
        App.Find("Row_1_11");
        Assert.IsTrue(App.Find("NavSmart").Patterns.SelectionItem.Pattern.IsSelected.Value, "The sidebar does not keep Smart Inbox selected.");
        App.Screenshot("GatekeeperTests-new-senders.png");
        App.GoBack();
        WaitTitle("Smart Inbox");

        AutomationElement row = App.Find("Row_1_6");
        row.Patterns.SelectionItem.Pattern.Select();
        row.Focus();
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.KEY_G);
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.KEY_N);
        WaitTitle("New Senders");
        App.GoBack();
        WaitTitle("Smart Inbox");
    }

    /// <summary>
    /// The command bar has "Go to New Senders" while the Gatekeeper is on. It opens the New Senders page, and Back
    /// shows the Smart Inbox again.
    /// </summary>
    [TestMethod]
    public void CommandBarGoesToNewSenders()
    {
        AutomationElement row = App.Find("Row_1_6");
        row.Patterns.SelectionItem.Pattern.Select();
        row.Focus();
        App.TypeSimultaneously(FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL, FlaUI.Core.WindowsAPI.VirtualKeyShort.KEY_K);
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "CommandBar.Input", AppDriver.DefaultTimeout,
            () => "The command bar has no focus.");
        App.Type("new senders");
        AutomationElement goTo = App.Find("Command_GoTo_new_senders");
        Assert.AreEqual("Go to New Senders", goTo.Name);
        AppDriver.WaitUntil(() => goTo.Patterns.SelectionItem.Pattern.IsSelected.Value, AppDriver.DefaultTimeout, () => "Go to New Senders is not the selected row.");
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.RETURN);

        WaitTitle("New Senders");
        App.Find("Row_1_11");
        App.GoBack();
        WaitTitle("Smart Inbox");
    }

    private void WaitTitle(string title) =>
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == title, AppDriver.DefaultTimeout,
            () => $"The title is '{App.TryFind("TopBar.Title")?.Name}', not '{title}'.");

    /// <summary>
    /// The strip buttons say which sender they act on.
    /// </summary>
    [TestMethod]
    public void GatekeeperButtonsNameTheSender()
    {
        Assert.AreEqual("Accept Sam New", App.Find("GkAccept_1_11").Properties.Name.ValueOrDefault);
        Assert.AreEqual("Block Sam New", App.Find("GkBlock_1_11").Properties.Name.ValueOrDefault);
    }

    /// <summary>
    /// A load of the list keeps the sender rows of the strip.
    /// </summary>
    [TestMethod]
    public void ReloadKeepsStripRows()
    {
        int[] sam = App.Find("GkAccept_1_11").Properties.RuntimeId.Value;

        App.Find("Row_1_7").FindFirstDescendant(cf => cf.ByAutomationId("DeleteButton"))!.Patterns.Invoke.Pattern.Invoke();
        App.WaitForGone("Row_1_7");

        CollectionAssert.AreEqual(sam, App.Find("GkAccept_1_11").Properties.RuntimeId.Value, "The load made a new strip row for Sam.");
    }

    /// <summary>
    /// With the Gatekeeper off, the strip does not show, and the mail of Sam is in the Smart Inbox.
    /// </summary>
    [TestMethod]
    public void GatekeeperStripHiddenWhenOff()
    {
        App.Find("Gatekeeper.Strip");
        App.Navigate("NavSettings");
        AutomationElement toggle = App.Find("GatekeeperToggle");
        AppDriver.WaitUntil(() => toggle.Patterns.Toggle.Pattern.ToggleState.Value == FlaUI.Core.Definitions.ToggleState.On, AppDriver.DefaultTimeout,
            () => "The switch does not show the Gatekeeper as on.");
        toggle.Patterns.Toggle.Pattern.Toggle();
        AppDriver.WaitUntil(() => toggle.Patterns.Toggle.Pattern.ToggleState.Value == FlaUI.Core.Definitions.ToggleState.Off, AppDriver.DefaultTimeout,
            () => "The switch did not turn off.");

        App.Navigate("NavSmart");

        App.Find("Row_1_11");
        Assert.IsNull(App.TryFind("Gatekeeper.Strip"), "The strip shows with the Gatekeeper off.");
    }

    /// <summary>
    /// Accept all moves the mail of every new sender into the Smart Inbox, with one toast. Undo puts it back.
    /// </summary>
    [TestMethod]
    public void GatekeeperAcceptAllAndUndo()
    {
        OpenStripMenu();
        App.Find("Gatekeeper.AcceptAll").Patterns.Invoke.Pattern.Invoke();

        App.Find("Row_1_11");
        App.WaitForGone("Gatekeeper.Strip");
        Assert.AreEqual("Accepted 1 sender", App.WaitForText("UndoToast"));

        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();

        App.WaitForGone("Row_1_11");
        App.Find("GkAccept_1_11");
    }

    /// <summary>
    /// Block takes the sender out of the strip, and the mail stays out of the Smart Inbox.
    /// </summary>
    [TestMethod]
    public void GatekeeperBlockLeavesNewSenders()
    {
        App.Find("GkBlock_1_11").Patterns.Invoke.Pattern.Invoke();

        App.WaitForGone("Gatekeeper.Strip");
        Assert.AreEqual("Sender blocked", App.WaitForText("UndoToast"));
        App.WaitForGone("Row_1_11");
    }

    /// <summary>
    /// v9 approved extra: Settings has no Blocked senders while no sender is blocked. A blocked sender shows there with
    /// its name and Unblock. Unblock takes the row out, the section hides once it is empty, and the mail of the sender
    /// comes back.
    /// </summary>
    [TestMethod]
    public void UnblockInSettingsBringsMailBack()
    {
        App.Navigate("NavSettings");
        App.Find("GatekeeperToggle");
        AppDriver.AssertHolds(() => App.TryFind("BlockedSendersExpander") is null, TimeSpan.FromSeconds(1), () => "Blocked senders shows with no blocked sender.");
        App.Navigate("NavSmart");
        App.WaitForGone("Settings.Scroller");

        App.Find("GkBlock_1_11").Patterns.Invoke.Pattern.Invoke();
        App.WaitForGone("Row_1_11");

        // Settings lists Sam with Unblock.
        App.Navigate("NavSettings");
        App.ExpandSetting("BlockedSendersExpander");
        AutomationElement? row = null;
        AppDriver.WaitUntil(() => (row = WithIdStart("BlockedSender_1_")) is not null, AppDriver.DefaultTimeout,
            () => "Blocked senders has no row for Sam.");
        Assert.AreEqual("Sam New", row!.Name);
        AutomationElement unblock = WithIdStart("Unblock_1_") ?? throw new AssertFailedException("The row has no Unblock.");
        Assert.AreEqual("Unblock", unblock.Name);

        unblock.Patterns.Invoke.Pattern.Invoke();
        App.WaitForGone("BlockedSendersExpander");

        // Sam's mail is back: as a row, or in New Senders.
        App.Navigate("NavSmart");
        App.WaitForGone("Settings.Scroller");
        AppDriver.WaitUntil(() => App.TryFind("Row_1_11") is not null || App.TryFind("GkName_1_11") is not null, AppDriver.DefaultTimeout,
            () => "Sam's mail did not come back after Unblock.");
    }

    // The first element whose AutomationId starts with `start`, or null.
    private AutomationElement? WithIdStart(string start) =>
        App.MainWindow.FindAllDescendants().FirstOrDefault(e => e.Properties.AutomationId.ValueOrDefault?.StartsWith(start, StringComparison.Ordinal) == true);

    /// <summary>
    /// Block takes the mail of the sender out of the Smart Inbox at once, and new mail from
    /// the sender never shows there and sends no notification.
    /// </summary>
    [TestMethod]
    public void BlockedSenderMailStaysOutAndQuiet()
    {
        // Carol is row 1_6. Block runs from the command bar on the selected row.
        AutomationElement carol = App.Find("Row_1_6");
        carol.Patterns.SelectionItem.Pattern.Select();
        carol.Focus();
        App.WaitForText("ReaderSubject");
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_K);
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "CommandBar.Input", AppDriver.DefaultTimeout,
            () => "The command bar input has no focus.");
        App.Type("block sender");
        App.Find("Command_Block");
        App.Type(VirtualKeyShort.RETURN);
        Assert.AreEqual("Sender blocked", App.WaitForText("UndoToast"));
        App.WaitForGone("Row_1_6");

        // The window shows no notification while it shows the Smart Inbox.
        App.Navigate("NavDone");
        App.LaunchAgain("--new-mail", "1");

        // The new mail is in the store: a search for its text finds the thread of Carol (a row names the subject, not
        // the text).
        AutomationElement box  = App.Find("Main.Search");
        AutomationElement edit = box.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)) ?? box;
        edit.Patterns.Value.Pattern.SetValue("One more photo");
        AppDriver.WaitUntil(() => App.MainWindow.FindAllDescendants().Any(e => e.Properties.AutomationId.ValueOrDefault?.StartsWith("Row_", StringComparison.Ordinal) == true
                && (e.Properties.Name.ValueOrDefault ?? "").Contains("Trip photos", StringComparison.Ordinal)),
            AppDriver.DefaultTimeout, () => "The new mail of the blocked sender did not arrive.");
        Assert.AreEqual(0, App.Notifications().Length, "New mail of a blocked sender sent a notification.");

        edit.Patterns.Value.Pattern.SetValue("");
        App.Navigate("NavSmart");
        App.Find("Row_1_3");
        Assert.IsNull(App.TryFind("Row_1_6"), "The mail of the blocked sender shows in the Smart Inbox.");
        // The new mail may have a row ID of its own, so look for its subject too.
        Assert.IsFalse(App.MainWindow.FindAllDescendants().Any(e => e.Properties.AutomationId.ValueOrDefault?.StartsWith("Row_", StringComparison.Ordinal) == true
                && (e.Properties.Name.ValueOrDefault ?? "").Contains("Trip photos", StringComparison.Ordinal)),
            "The new mail of the blocked sender shows in the Smart Inbox.");
    }

    // =========================================================================
    // GATEKEEPER PREVIEW
    // =========================================================================

    /// <summary>
    /// A real-mouse click on the body of Sam's card (not a pill) opens the preview: in the split view in the reader,
    /// in list mode as a Thread page. The name, the avatar and the subject all open it, and so does Enter on the
    /// focused card. The sender card shows Spark's "NEW SENDER" pill, and the top of the reader names the sender.
    /// </summary>
    [TestMethod]
    public void CardClickOpensPreview()
    {
        ClickElement("GkName_1_11");
        WaitPreview();
        Assert.AreEqual("New sender", App.Find("PreviewLabel").Name);
        Assert.AreEqual("Sam New", App.WaitForText("ReaderSubject"));
        Assert.AreEqual("Hello from a new sender", App.WaitForText("PreviewSubject"));
        Assert.IsNull(App.TryFind("Page.Thread"), "The split view opened a page.");

        SwitchToListMode();
        ClickCard();
        App.Find("Page.Thread");
        WaitPreview();

        // The card body left of the name, where the avatar sits. The card's avatar has no AutomationId.
        GoBackToList();
        Rectangle card = App.Find("GkCard_1_11").BoundingRectangle;
        Rectangle name = App.Find("GkName_1_11").BoundingRectangle;
        App.Click(new Point((card.Left + name.Left) / 2, name.Y + (name.Height / 2)));
        App.Find("Page.Thread");
        WaitPreview();

        // Enter on the focused card.
        GoBackToList();
        AutomationElement gkCard = App.Find("GkCard_1_11");
        gkCard.Focus();
        AppDriver.WaitUntil(() => gkCard.Properties.HasKeyboardFocus.Value, AppDriver.DefaultTimeout, () => "The card has no focus.");
        App.Type(VirtualKeyShort.ENTER);
        App.Find("Page.Thread");
        WaitPreview();
    }

    /// <summary>
    /// A Gatekeeper preview in the split view keeps its header: the sender name in the header row, Accept and
    /// Block on the same row, and no Back.
    /// </summary>
    [TestMethod]
    public void PreviewHeaderStillWorks()
    {
        ClickElement("GkName_1_11");
        WaitPreview();
        Assert.AreEqual(App.Find("PreviewName").Name, App.WaitForText("ReaderSubject"));

        double scale      = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        Rectangle subject = App.Find("ReaderSubject").BoundingRectangle;
        foreach (string id in (string[])["TopBar.Accept", "TopBar.Block"])
        {
            Rectangle box = App.Find(id).BoundingRectangle;
            // The subject has the style of the list title (BodyStrong): its first line is 20 epx high.
            Assert.AreEqual(subject.Top + (10 * scale), box.Top + (box.Height / 2.0), 2, $"{id} {box} is not on the header row {subject}.");
            Assert.IsTrue(subject.Right <= box.Left - (12 * scale) + 1, $"The header text ends at {subject.Right}, {id} starts at {box.Left}.");
        }

        Assert.IsTrue(App.TryFind("ReaderBack") is not { } back || back.IsOffscreen || back.BoundingRectangle.IsEmpty, "The split view shows Back in the reader.");
    }

    /// <summary>
    /// In a preview: a preview of one message taller than the reader opens at its top, under the sender card, and
    /// the scroll line does not show. Nia New's tall mail comes from <c>--seed-rollup</c> (message 30).
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task TallPreviewOpensAtTop()
    {
        await App.DisposeAsync();
        _app         = AppDriver.Start(true, null, "--seed-rollup");
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
        ClickElement("GkName_1_30");
        App.Find("PreviewBar");
        App.Find("ReaderMessage_30");

        // The mail gets its height in steps. The test waits until it stays for 500 ms.
        AppDriver.WaitUntil(() => App.TryFind("MailCanvas_30")?.BoundingRectangle.Height > 300, AppDriver.DefaultTimeout,
            () => $"The mail of Nia is {App.TryFind("MailCanvas_30")?.BoundingRectangle.Height} high.");
        AppDriver.WaitForSteady(() => App.TryFind("MailCanvas_30")?.BoundingRectangle.Height ?? -1, "The height of the mail of Nia", TimeSpan.FromMilliseconds(500));

        var scroll = App.Find("ReaderScroller").Patterns.Scroll.Pattern;
        Assert.IsTrue(scroll.VerticallyScrollable.Value, "The preview is not taller than the reader.");
        Assert.AreEqual(0, scroll.VerticalScrollPercent.Value, 0.01, $"The preview is scrolled {scroll.VerticalScrollPercent.Value} %.");
        Assert.IsTrue(App.TryFind("ScrollEdge.Reader") is not { IsOffscreen: false } line || line.BoundingRectangle.IsEmpty, "The scroll line shows.");
    }

    /// <summary>
    /// A click on a row of the New Senders page opens the preview too.
    /// </summary>
    [TestMethod]
    public void NewSendersRowOpensPreview()
    {
        App.Find("Gatekeeper.Open").Patterns.Invoke.Pattern.Invoke();
        WaitTitle("New Senders");
        ClickElement("Row_1_11");
        WaitPreview();
        Assert.AreEqual("Sam New", App.WaitForText("ReaderSubject"));
    }

    /// <summary>
    /// A preview marks nothing read: after the card preview, a row preview and a restart, the row of
    /// Sam is still unread and the strip still counts one new sender.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task PreviewKeepsMailUnread()
    {
        SwitchToListMode();
        ClickCard();
        WaitPreview();
        WaitCanvas();
        App.GoBack();
        App.WaitForGone("Page.Thread");
        Assert.AreEqual("New senders, 1", App.Find("Gatekeeper.Open").Name, "The preview changed the New Senders count.");

        App.Find("Gatekeeper.Open").Patterns.Invoke.Pattern.Invoke();
        WaitTitle("New Senders");
        ClickElement("Row_1_11");
        WaitPreview();
        WaitCanvas();
        App.GoBack();
        App.WaitForGone("Page.Thread");
        AppDriver.AssertHolds(() => App.Find("Row_1_11").Name.StartsWith("Unread, ", StringComparison.Ordinal), TimeSpan.FromSeconds(1), () => "The preview marked the mail read.");

        // The store of the core has no read mark either: a restart loads the list from it.
        _app = await App.RestartAsync();
        App.Find("Row_1_6");
        Assert.AreEqual("New senders, 1", App.Find("Gatekeeper.Open").Name, "After a restart the New Senders count changed.");
        App.Find("Gatekeeper.Open").Patterns.Invoke.Pattern.Invoke();
        WaitTitle("New Senders");
        StringAssert.StartsWith(App.Find("Row_1_11").Name, "Unread, ", "After a restart the mail is read.");
    }

    /// <summary>
    /// A preview is read-only: the top bar has only Accept and Block, and there are no reply buttons, in the split view
    /// and on a Thread page.
    /// </summary>
    [TestMethod]
    public void PreviewIsReadOnly()
    {
        ClickCard();
        WaitPreview();
        AssertReadOnly();

        SwitchToListMode();
        ClickCard();
        App.Find("Page.Thread");
        WaitPreview();
        AssertReadOnly();
    }

    /// <summary>
    /// The preview of Sam's HTML mail with a remote image loads no images and has no Show images bar. The app recorded
    /// each open of the mail document without images.
    /// </summary>
    [TestMethod]
    public void PreviewShowsNoImages()
    {
        ClickCard();
        WaitPreview();
        WaitCanvas();
        AppDriver.AssertHolds(() => App.TryFind("ShowImagesButton") is null, TimeSpan.FromSeconds(1), () => "The preview shows the Show images bar.");
        string[] opens = RenderOpens();
        Assert.IsTrue(opens.Length > 0, "The mail document never opened.");
        CollectionAssert.AreEqual(opens.Select(_ => "11 no-images").ToArray(), opens, $"The preview loaded images: {string.Join(" | ", opens)}.");
    }

    /// <summary>
    /// The sender card has three plain buttons, "Accept", "Accept and open" and "Block", and no menus.
    /// </summary>
    [TestMethod]
    public void PreviewHasThreePlainButtons()
    {
        ClickCard();
        WaitPreview();
        foreach ((string id, string name) in (ValueTuple<string, string>[])[("PreviewAccept", "Accept"), ("PreviewAcceptOpen", "Accept and open"), ("PreviewBlock", "Block")])
        {
            AutomationElement button = App.Find(id);
            Assert.AreEqual(name, button.Name, $"{id} has the wrong label.");
            Assert.AreEqual(ControlType.Button, button.ControlType, $"{id} is not a plain button.");
            Assert.IsFalse(button.Patterns.ExpandCollapse.IsSupported, $"{id} opens a menu.");
        }

        Assert.IsNull(App.TryFind("PreviewAcceptMenu"), "The Accept menu still shows.");
        Assert.IsNull(App.TryFind("PreviewBlockMenu"), "The Block menu still shows.");

        // In a small window the buttons go under the name and stay inside the card.
        App.ResizeWindow(1000, 700);
        AppDriver.WaitUntil(() =>
        {
            System.Drawing.Rectangle card = App.Find("PreviewBar").BoundingRectangle;
            return ((string[])["PreviewAccept", "PreviewAcceptOpen", "PreviewBlock"]).All(id => App.Find(id).BoundingRectangle.Right <= card.Right);
        }, AppDriver.DefaultTimeout, () => "A button goes past the edge of the card.");
    }

    /// <summary>
    /// Accept and open in the sender card accepts Sam and makes the preview the normal view: the card goes, the reply
    /// buttons show, the subject heads the reader and the mail turns read. In the split view from the strip, and on a
    /// Thread page from the New Senders page, which then stays.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task AcceptFromPreviewOpensMail()
    {
        ClickCard();
        WaitPreview();
        App.Find("PreviewAcceptOpen").Patterns.Invoke.Pattern.Invoke();
        AssertAccepted();
        App.Find("ReaderMessage_11");
        AppDriver.WaitUntil(() => App.TryFind("Row_1_11")?.Name.StartsWith("Unread, ", StringComparison.Ordinal) == false, AppDriver.DefaultTimeout,
            () => "The accepted mail did not turn read.");

        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true);
        App.Find("Row_1_6");
        SwitchToListMode();
        App.Find("Gatekeeper.Open").Patterns.Invoke.Pattern.Invoke();
        WaitTitle("New Senders");
        ClickElement("Row_1_11");
        App.Find("Page.Thread");
        WaitPreview();
        App.Find("PreviewAcceptOpen").Patterns.Invoke.Pattern.Invoke();
        AssertAccepted();
        AppDriver.AssertHolds(() => App.TryFind("Page.Thread") is not null, TimeSpan.FromSeconds(1.5), () => "The page did not stay after Accept and open.");
        Assert.AreEqual("Hello from a new sender", App.WaitForText("ReaderSubject"), "The page did not stay after Accept and open.");
    }

    /// <summary>
    /// Accept in the sender card, and Accept of the top bar, accept Sam and leave the preview: the reader
    /// closes in the split view, the Thread page goes back to the list in list mode. The thread stays in the Smart
    /// Inbox, unread, as a normal row.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task AcceptFromPreviewGoesBack()
    {
        ClickCard();
        WaitPreview();
        App.Find("PreviewAccept").Patterns.Invoke.Pattern.Invoke();
        Assert.AreEqual("Sender accepted", App.WaitForText("UndoToast"));
        App.WaitForGone("PreviewBar");
        App.WaitForGone("ReaderMessage_11");
        App.WaitForGone("Gatekeeper.Strip");
        StringAssert.StartsWith(App.Find("Row_1_11").Name, "Unread, ", "Accept marked the mail read.");

        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true);
        App.Find("Row_1_6");
        SwitchToListMode();
        ClickCard();
        App.Find("Page.Thread");
        WaitPreview();
        App.Find("TopBar.Accept").Patterns.Invoke.Pattern.Invoke();
        Assert.AreEqual("Sender accepted", App.WaitForText("UndoToast"));
        App.WaitForGone("Page.Thread");
        WaitTitle("Smart Inbox");
        App.Find("Row_1_11");
    }

    /// <summary>
    /// Block Sender in the sender card blocks Sam and leaves the preview: back on the Smart Inbox in list mode, the
    /// reader closed in the split view. Undo brings Sam's card back.
    /// </summary>
    [TestMethod]
    public void BlockFromPreviewGoesBack()
    {
        ClickCard();
        WaitPreview();
        App.Find("PreviewBlock").Patterns.Invoke.Pattern.Invoke();
        Assert.AreEqual("Sender blocked", App.WaitForText("UndoToast"));
        App.WaitForGone("PreviewBar");
        App.WaitForGone("ReaderMessage_11");
        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        App.Find("GkCard_1_11");

        SwitchToListMode();
        ClickCard();
        App.Find("Page.Thread");
        WaitPreview();
        App.Find("PreviewBlock").Patterns.Invoke.Pattern.Invoke();
        Assert.AreEqual("Sender blocked", App.WaitForText("UndoToast"));
        App.WaitForGone("Page.Thread");
        WaitTitle("Smart Inbox");
        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        App.Find("GkCard_1_11");
    }

    /// <summary>
    /// The Accept and Block pills of the card act as in v4, without a preview.
    /// </summary>
    [TestMethod]
    public void AcceptPillsStillWork()
    {
        ClickElement("GkAccept_1_11");
        Assert.AreEqual("Sender accepted", App.WaitForText("UndoToast"));
        App.Find("Row_1_11");
        Assert.IsNull(App.TryFind("PreviewBar"), "Accept opened the preview.");
        StringAssert.StartsWith(App.Find("Row_1_11").Name, "Unread, ", "Accept marked the mail read.");
        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        App.Find("GkCard_1_11");

        ClickElement("GkBlock_1_11");
        Assert.AreEqual("Sender blocked", App.WaitForText("UndoToast"));
        App.WaitForGone("Gatekeeper.Strip");
        Assert.IsNull(App.TryFind("PreviewBar"), "Block opened the preview.");
    }

    /// <summary>
    /// T on a selected New Senders row accepts the sender and opens the mail, read. "Accept and open" of the command
    /// bar does the same. On a row of a known sender T does nothing.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task TAcceptsAndOpens()
    {
        SwitchToListMode();
        SelectRow("Row_1_6");
        App.Type(VirtualKeyShort.KEY_T);
        AppDriver.AssertHolds(() => App.TryFind("Page.Thread") is null, TimeSpan.FromSeconds(1), () => "T opened a known sender's mail.");
        Assert.IsNull(App.TryFind("UndoToast"), "T ran an action on a known sender.");

        App.Find("Gatekeeper.Open").Patterns.Invoke.Pattern.Invoke();
        WaitTitle("New Senders");
        SelectRow("Row_1_11");
        App.Type(VirtualKeyShort.KEY_T);
        AssertAcceptedPage();

        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true);
        App.Find("Row_1_6");
        SwitchToListMode();
        App.Find("Gatekeeper.Open").Patterns.Invoke.Pattern.Invoke();
        WaitTitle("New Senders");
        SelectRow("Row_1_11");
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_K);
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "CommandBar.Input", AppDriver.DefaultTimeout,
            () => "The command bar input has no focus.");
        App.Type("accept and open");
        AutomationElement acceptOpen = App.Find("Command_AcceptOpen");
        Assert.AreEqual("Accept and open", acceptOpen.Name);
        AppDriver.WaitUntil(() => acceptOpen.Patterns.SelectionItem.Pattern.IsSelected.Value, AppDriver.DefaultTimeout, () => "Accept and open is not the selected row.");

        // The bar closes when the window loses the foreground, and then Enter opens the row as a preview.
        AppDriver.AssertHolds(() => App.TryFind("CommandBar.Input") is not null, TimeSpan.FromMilliseconds(300),
            () => $"The command bar closed before Enter (foreground: {AppDriver.ForegroundProcessName()}).");
        App.Type(VirtualKeyShort.RETURN);
        AssertAcceptedPage();
    }

    /// <summary>
    /// Screenshots of the preview on a Thread page at 1280 x 820, in the light and the dark theme.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task PreviewScreenshots()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            App.Find("Row_1_6");
            App.ResizeWindow(1280, 820);
            SwitchToListMode();
            ClickCard();
            App.Find("Page.Thread");
            WaitPreview();
            WaitCanvas();
            App.Screenshot($"GatekeeperTests-preview-{theme}.png");
        }
    }

    // Clicks the subject line of Sam's card with the real mouse: the body of the card, not a pill.
    /// <summary>
    /// User request: the card strip scrolls sideways only on sideways input. The tilt wheel scrolls it; a normal wheel
    /// turn over it scrolls the list and leaves the strip where it is.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task WheelOverStripScrollsList()
    {
        // Extra mail makes the list scroll, and three new mails from new senders make the cards wider than the strip.
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--seed-extra", "40"]);
        App.Find("Card_priority");
        App.LaunchAgain("--new-senders", "3");
        AssertWheelOverStripScrollsList();
    }

    /// <summary>
    /// Fix: the strip is collapsed when the list loads, and shows later. A normal wheel turn over it still scrolls the
    /// list and leaves the strip where it is.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task WheelOverStripShownLaterScrollsList()
    {
        // Off and on again with a restart between, so the app starts with the Gatekeeper on and no new sender: the
        // strip is collapsed when the list loads. A visit to Settings loads the list again, so the new senders come in
        // while the Smart Inbox stays open.
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--seed-extra", "40"]);
        SetGatekeeper(on: false);
        _app = await App.RestartAsync();
        SetGatekeeper(on: true);
        _app = await App.RestartAsync();
        App.Find("Card_priority");
        Assert.IsNull(App.TryFind("Gatekeeper.Strip"), "The strip shows with no new sender.");

        App.LaunchAgain("--new-senders", "4");
        AssertWheelOverStripScrollsList();
    }

    /// <summary>
    /// A wheel turn over the page title scrolls the list, and a tilt over it, or over the list, never
    /// scrolls up or down.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task WheelOverTitleScrollsList()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--seed-extra", "40"]);
        App.Find("Card_priority");
        AutomationElement list = App.Find("SmartInboxList");
        AppDriver.WaitUntil(() => list.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout, () => "The list does not scroll.");
        App.EnsureForeground();

        Rectangle title = App.Find("TopBar.Title").BoundingRectangle;
        Mouse.MoveTo(new Point(title.Left + (title.Width / 2), title.Top + (title.Height / 2)));
        Mouse.HorizontalScroll(2);
        AppDriver.AssertHolds(() => Math.Abs(list.Patterns.Scroll.Pattern.VerticalScrollPercent.Value) <= 0.01, TimeSpan.FromMilliseconds(500), () => "A tilt over the title scrolled the list.");

        Mouse.Scroll(-3);
        AppDriver.WaitUntil(() => list.Patterns.Scroll.Pattern.VerticalScrollPercent.Value > 0, AppDriver.DefaultTimeout,
            () => "A wheel turn over the title did not scroll the list.");

        // A tilt over the rows leaves the list where it is.
        double down    = AppDriver.WaitForSteady(() => list.Patterns.Scroll.Pattern.VerticalScrollPercent.Value, "The list scroll");
        Rectangle rows = list.BoundingRectangle;
        Mouse.MoveTo(new Point(rows.Left + (rows.Width / 2), rows.Top + (rows.Height / 2)));
        Mouse.HorizontalScroll(2);
        AppDriver.AssertHolds(() => Math.Abs(list.Patterns.Scroll.Pattern.VerticalScrollPercent.Value - down) <= 0.01, TimeSpan.FromMilliseconds(500), () => "A tilt over the rows scrolled the list.");
    }

    /// <summary>
    /// A wheel turn over the empty header space right of the title scrolls the list, and on the
    /// Notifications page a wheel turn over the title scrolls its list.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task WheelOverHeaderSpaceAndNotificationsPage()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--seed-extra", "40", "--seed-notifications", "30"]);
        App.Find("Card_priority");
        AutomationElement list = App.Find("SmartInboxList");
        AppDriver.WaitUntil(() => list.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout, () => "The list does not scroll.");
        App.EnsureForeground();

        Rectangle title = App.Find("TopBar.Title").BoundingRectangle;
        Mouse.MoveTo(new Point(title.Right + 24, title.Top + (title.Height / 2)));
        Mouse.Scroll(-3);
        AppDriver.WaitUntil(() => list.Patterns.Scroll.Pattern.VerticalScrollPercent.Value > 0, AppDriver.DefaultTimeout,
            () => "A wheel turn over the header space did not scroll the list.");

        // The Notifications page: its row shows when the list scrolls to it.
        AutomationElement? bundle = null;
        for (int percent = 0; percent <= 100 && (bundle = App.TryFind("Bundle_notifications")) is null; percent += 10)
        {
            list.Patterns.Scroll.Pattern.SetScrollPercent(-1, percent);
            AppDriver.TryWaitUntil(() => App.TryFind("Bundle_notifications") is not null, TimeSpan.FromMilliseconds(400));
        }

        Assert.IsNotNull(bundle, "The list has no Notifications row.");
        bundle!.Patterns.ScrollItem.Pattern.ScrollIntoView();
        bundle.Focus();
        App.Type(VirtualKeyShort.RETURN);
        App.Find("Page.Bundle_notifications");
        list = App.Find("SmartInboxList");
        AppDriver.WaitUntil(() => list.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout, () => "The Notifications page does not scroll.");
        list.Patterns.Scroll.Pattern.SetScrollPercent(-1, 0);
        AppDriver.WaitUntil(() => list.Patterns.Scroll.Pattern.VerticalScrollPercent.Value <= 0.01, AppDriver.DefaultTimeout, () => "The Notifications page did not scroll to its top.");
        title = App.Find("TopBar.Title").BoundingRectangle;
        Mouse.MoveTo(new Point(title.Left + (title.Width / 2), title.Top + (title.Height / 2)));
        Mouse.Scroll(-3);
        AppDriver.WaitUntil(() => list.Patterns.Scroll.Pattern.VerticalScrollPercent.Value > 0, AppDriver.DefaultTimeout,
            () => "A wheel turn over the title of Notifications did not scroll its list.");
    }

    // Turns the Gatekeeper switch in Settings on or off.
    private void SetGatekeeper(bool on)
    {
        App.Navigate("NavSettings");
        AutomationElement toggle = App.Find("GatekeeperToggle");
        var state = on ? FlaUI.Core.Definitions.ToggleState.On : FlaUI.Core.Definitions.ToggleState.Off;
        if (toggle.Patterns.Toggle.Pattern.ToggleState.Value != state)
        {
            toggle.Patterns.Toggle.Pattern.Toggle();
        }

        AppDriver.WaitUntil(() => toggle.Patterns.Toggle.Pattern.ToggleState.Value == state, AppDriver.DefaultTimeout,
            () => $"The Gatekeeper switch is not {state}.");
    }

    // With four new senders in a strip that scrolls sideways: the tilt wheel scrolls the strip, and a normal wheel turn
    // over a card, the band under the cards or the scroll bar scrolls the list and leaves the strip where it is.
    private void AssertWheelOverStripScrollsList()
    {
        AppDriver.WaitUntil(() => App.TryFind("Gatekeeper.Open")?.Name == "New senders, 4", AppDriver.DefaultTimeout,
            () => $"The strip is '{App.TryFind("Gatekeeper.Open")?.Name}'.");
        AutomationElement strip = App.Find("Gatekeeper.Scroller");
        AutomationElement list  = App.Find("SmartInboxList");
        AppDriver.WaitUntil(() => strip.Patterns.Scroll.Pattern.HorizontallyScrollable.Value, AppDriver.DefaultTimeout, () => $"The strip does not scroll sideways. Strip {strip.BoundingRectangle}, card {App.TryFind("GkCard_1_11")?.BoundingRectangle}, view {strip.Patterns.Scroll.Pattern.HorizontalViewSize.Value}.");
        AppDriver.WaitUntil(() => list.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout, () => "The list does not scroll.");

        // The tilt wheel still scrolls the strip.
        App.EnsureForeground();
        App.Find("SmartInboxList").Patterns.Scroll.Pattern.SetScrollPercent(-1, 0);
        AppDriver.WaitUntil(() => list.Patterns.Scroll.Pattern.VerticalScrollPercent.Value <= 0.01, AppDriver.DefaultTimeout, () => "The list did not scroll to its top.");
        Rectangle box = AppDriver.WaitForSteadyBounds(strip);
        Mouse.MoveTo(new Point(box.Left + 60, box.Top + (box.Height / 2)));
        AppDriver.WaitUntil(() =>
        {
            // The first tilt after the start sometimes goes nowhere, so each check tilts again.
            Mouse.HorizontalScroll(2);
            return AppDriver.TryWaitUntil(() => strip.Patterns.Scroll.Pattern.HorizontalScrollPercent.Value > 0, TimeSpan.FromMilliseconds(300));
        }, AppDriver.DefaultTimeout,
            () => $"The tilt wheel did not scroll the strip. Strip {strip.Patterns.Scroll.Pattern.HorizontalScrollPercent.Value}, list {list.Patterns.Scroll.Pattern.VerticalScrollPercent.Value}.");

        // The strip goes to the middle, so a sideways scroll in either direction shows. The tilt scroll animates, so
        // the test waits until the strip stands still.
        AppDriver.WaitForSteady(() => strip.Patterns.Scroll.Pattern.HorizontalScrollPercent.Value, "The sideways scroll of the strip");
        strip.Patterns.Scroll.Pattern.SetScrollPercent(50, -1);
        double sideways = AppDriver.WaitForSteady(() => strip.Patterns.Scroll.Pattern.HorizontalScrollPercent.Value, "The sideways scroll of the strip", TimeSpan.FromMilliseconds(500));

        // A wheel turn over a card, over the band under the cards, and over the scroll bar at the bottom edge.
        // Each probe is measured up from the bottom of the strip, which moves up after each turn.
        foreach ((string spot, int fromBottom) in (ReadOnlySpan<(string, int)>)[("a card", box.Height / 2), ("the band under the cards", 6), ("the scroll bar", 2)])
        {
            Rectangle now = strip.BoundingRectangle;
            Mouse.MoveTo(new Point(now.Left + 60, now.Bottom - fromBottom));
            double down = AppDriver.WaitForSteady(() => list.Patterns.Scroll.Pattern.VerticalScrollPercent.Value, "The list scroll");
            Mouse.Scroll(-1);
            AppDriver.WaitUntil(() => list.Patterns.Scroll.Pattern.VerticalScrollPercent.Value > down, AppDriver.DefaultTimeout,
                () => $"A wheel turn over {spot} did not scroll the list.");
            AppDriver.AssertHolds(() => Math.Abs(strip.Patterns.Scroll.Pattern.HorizontalScrollPercent.Value - sideways) <= 0.01, TimeSpan.FromMilliseconds(500),
                () => $"A wheel turn over {spot} scrolled the strip sideways.");
        }
    }

    private void ClickCard() => ClickElement("GkSubject_1_11");

    // Leaves the list-mode Thread page for the Smart Inbox with the Back button.
    private void GoBackToList()
    {
        App.GoBack();
        App.WaitForGone("Page.Thread");
        App.Find("GkCard_1_11");
    }

    // Clicks the middle of a control with the real mouse.
    private void ClickElement(string id)
    {
        Rectangle box = Rectangle.Empty;
        AppDriver.WaitUntil(() => !(box = App.Find(id).BoundingRectangle).IsEmpty, AppDriver.DefaultTimeout, () => $"{id} has no bounds.");
        box = App.WaitForSteadyBounds(id);
        App.Click(new Point(box.X + (box.Width / 2), box.Y + (box.Height / 2)));
    }

    // Waits for the preview of Sam's mail: the sender card and the message.
    private void WaitPreview()
    {
        App.Find("PreviewBar");
        App.Find("ReaderMessage_11");
    }

    // Waits until the mail document of Sam has a height.
    private void WaitCanvas() =>
        AppDriver.WaitUntil(() => App.TryFind("MailCanvas_11") is { } canvas && canvas.BoundingRectangle.Height > 0, AppDriver.DefaultTimeout,
            () => "The mail of Sam did not show.");

    private void AssertReadOnly()
    {
        App.Find("TopBar.Accept");
        App.Find("TopBar.Block");
        foreach (string id in (string[])["TopBar.Reply", "TopBar.ReplyAll", "TopBar.Forward", "TopBar.Done", "TopBar.More", "ReaderReply"])
        {
            Assert.IsNull(App.TryFind(id), $"The preview shows {id}.");
        }
    }

    // After Accept: the toast, no sender card, the subject and the reply buttons of the normal view.
    private void AssertAccepted()
    {
        Assert.AreEqual("Sender accepted", App.WaitForText("UndoToast"));
        App.WaitForGone("PreviewBar");
        App.Find("ReaderReply");
        Assert.IsNull(App.TryFind("TopBar.Accept"), "The normal view shows Accept.");
        AppDriver.WaitUntil(() => App.TryFind("ReaderSubject")?.Name == "Hello from a new sender", AppDriver.DefaultTimeout,
            () => $"The reader shows '{App.TryFind("ReaderSubject")?.Name}', not the subject.");
    }

    // After T or Accept and open in list mode: a normal Thread page of Sam's mail, and the mail is read.
    private void AssertAcceptedPage()
    {
        App.Find("Page.Thread");
        App.Find("ReaderMessage_11");
        AssertAccepted();
        App.GoBack();
        App.WaitForGone("Page.Thread");
        App.Navigate("NavSmart");
        AppDriver.WaitUntil(() => App.TryFind("Row_1_11")?.Name.StartsWith("Unread, ", StringComparison.Ordinal) == false, AppDriver.DefaultTimeout,
            () => "The accepted mail is not read.");
    }

    private void SelectRow(string rowId)
    {
        AutomationElement row = App.Find(rowId);
        row.Patterns.SelectionItem.Pattern.Select();
        row.Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == rowId, AppDriver.DefaultTimeout,
            () => $"The focus is not on {rowId}.");
    }

    private void SwitchToListMode()
    {
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        App.Find("Row_1_6");
    }

    // The lines of render-open.txt: one for each open of a mail document, with its image choice.
    private string[] RenderOpens()
    {
        string file = Path.Combine(App.DataDir, "render-open.txt");
        return File.Exists(file) ? File.ReadAllLines(file) : [];
    }

    // Opens the menu of the strip with Accept all and Block all.
    private void OpenStripMenu()
    {
        App.Find("Gatekeeper.More").Patterns.Invoke.Pattern.Invoke();
        App.Find("Gatekeeper.AcceptAll");
    }
}
