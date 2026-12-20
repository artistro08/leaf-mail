using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The contact card of a sender, opened from the sender name of an open message on the seeded mailbox.
/// </summary>
/// <remarks>
/// Row 1_6 is "Re: Trip photos" from Carol White (carol@example.com), a known sender. Sam (row 1_11) is the only new
/// sender while Gatekeeper is on.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class ContactCardTests
{
    private const string Carol = "carol@example.com";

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
    /// A real left click on the sender name opens the 325 epx card under it with the name and the address. The message
    /// stays open. Takes the screenshots of the card in light and dark.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task LeftClickOnSenderOpensCard()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app         = AppDriver.Start(true, null, "--theme", theme);
            double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
            App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
            AutomationElement sender = OpenCard(right: false);

            Rectangle card = App.Find("ContactCard").BoundingRectangle;
            Assert.AreEqual(325 * scale, card.Width, 1.5 * scale, "The card is not 325 epx wide.");
            Assert.IsTrue(card.Top >= sender.BoundingRectangle.Bottom - 1, $"The card {card} is not under the sender {sender.BoundingRectangle}.");
            Assert.AreEqual("Carol White", App.Find("ContactCardName").Name);
            Assert.AreEqual(Carol, App.Find("ContactCardAddress").Name);
            App.Find("MessageHeader_6");
            App.Screenshot($"task-5-card-{theme}.png");
        }
    }

    /// <summary>
    /// A right click on the sender name opens the same card.
    /// </summary>
    [TestMethod]
    public void RightClickOnSenderOpensCard()
    {
        OpenCard(right: true);
        Assert.AreEqual(Carol, App.Find("ContactCardAddress").Name);
        App.Find("MessageHeader_6");
    }

    /// <summary>
    /// A click on the address copies it, closes the card and says "Email copied" with no Undo.
    /// </summary>
    [TestMethod]
    public void CopyAddressShowsToast()
    {
        OpenCard(right: false);
        App.Find("ContactCardAddress").Patterns.Invoke.Pattern.Invoke();
        App.WaitForGone("ContactCard");
        Assert.AreEqual(Carol, File.ReadAllText(Path.Combine(App.DataDir, "copied-text.txt")).Trim());
        Assert.AreEqual("Email copied", App.WaitForText("UndoToast"));
        Assert.IsNull(App.TryFind("UndoButton"), "The copy toast has Undo.");
    }

    /// <summary>
    /// A real click on "Compose an Email" opens a new message from the account of the message, to the address.
    /// </summary>
    [TestMethod]
    public void ComposeAnEmailPrefillsTo()
    {
        OpenCard(right: false);
        // UI Automation gives a wrong clickable point for the content of the card's popup window, so the click goes to
        // the middle of the row's bounds.
        Rectangle row = App.Find("ContactCardCompose").BoundingRectangle;
        Mouse.Click(new Point(row.Left + (row.Width / 2), row.Top + (row.Height / 2)));
        App.WaitForGone("ContactCard");
        App.Find("ComposeDock");
        AppDriver.WaitUntil(() => App.Find("ComposeTo").AsTextBox().Text == Carol, AppDriver.DefaultTimeout,
            () => $"To is '{App.Find("ComposeTo").AsTextBox().Text}'.");
        AutomationElement[] from = App.Find("ComposeFrom").Patterns.Selection.Pattern.Selection.ValueOrDefault ?? [];
        Assert.AreEqual("me@example.com", from.Length > 0 ? from[0].Name : "", "From is not the account of the message.");
    }

    /// <summary>
    /// The card and its rows have accessible names: "Contact Card" on the card.
    /// </summary>
    [TestMethod]
    public void CardHasAccessibleName()
    {
        OpenCard(right: false);
        Assert.AreEqual("Contact Card", App.Find("ContactCard").Name);
    }

    /// <summary>
    /// "Search Emails from" shows the address on its second line, puts "from: address" in the box and runs it.
    /// </summary>
    [TestMethod]
    public void SearchEmailsFromRunsSearch()
    {
        OpenCard(right: false);
        Assert.AreEqual("Search Emails from", App.Find("ContactCardSearch").Name);
        App.Find("ContactCardSearch").Patterns.Invoke.Pattern.Invoke();
        App.WaitForGone("ContactCard");
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == "Search", AppDriver.DefaultTimeout, () => "The search did not run.");
        AutomationElement box = App.Find("Main.Search");
        AutomationElement edit = box.FindFirstDescendant(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Edit)) ?? box;
        Assert.AreEqual("from: " + Carol, edit.Patterns.Value.Pattern.Value.Value);
        App.Find("Row_1_6");
    }

    /// <summary>
    /// The category pick has "People", "Notifications" and "Newsletters". A pick sets the sender's category, so the
    /// row moves to its bundle.
    /// </summary>
    [TestMethod]
    public void CategoryPick()
    {
        OpenCard(right: false);
        ComboBox pick = App.Find("ContactCardCategory").AsComboBox();
        pick.Expand();
        CollectionAssert.AreEqual((string[])["People", "Notifications", "Newsletters"], pick.Items.Select(item => item.Name).ToArray());
        Assert.AreEqual("People", pick.SelectedItem?.Name);
        pick.Items[2].Click();
        App.WaitForGone("ContactCard");
        Assert.AreEqual("Sender set to Newsletter", App.WaitForText("UndoToast"));

        // Carol's row moves into the Newsletters bundle, and her card shows the new category.
        App.WaitForGone("Row_1_6");
        OpenFromSearch("from: " + Carol, "Row_1_6", "MessageSender_6");
        Assert.AreEqual("Newsletters", App.Find("ContactCardCategory").AsComboBox().SelectedItem?.Name);
    }

    /// <summary>
    /// "Mark as Priority" turns VIP on, with the VIP toast.
    /// </summary>
    [TestMethod]
    public void MarkAsPriority()
    {
        OpenCard(right: false);
        AutomationElement toggle = App.Find("ContactCardPriority");
        Assert.AreEqual(FlaUI.Core.Definitions.ToggleState.Off, toggle.Patterns.Toggle.Pattern.ToggleState.Value);
        toggle.Patterns.Toggle.Pattern.Toggle();
        App.WaitForGone("ContactCard");
        Assert.AreEqual("Sender marked as VIP", App.WaitForText("UndoToast"));

        // Carol's row moves into the Priority block, before the timeline.
        AppDriver.WaitUntil(() =>
        {
            List<string> order = ListOrder();
            int row = order.IndexOf("Row_1_6");
            int firstDate = order.FindIndex(id => id.StartsWith("DateGroup_", StringComparison.Ordinal));
            return row > order.IndexOf("Section_priority") && row < firstDate;
        }, AppDriver.DefaultTimeout, () => $"Carol did not move to Priority: {string.Join(", ", ListOrder())}.");
    }

    /// <summary>
    /// A known sender has no "Accept Sender" and no "Block Sender".
    /// </summary>
    [TestMethod]
    public void AcceptBlockOnlyForNewSenders()
    {
        OpenCard(right: false);
        App.Find("ContactCardCompose");
        Assert.IsNull(App.TryFind("ContactCardAccept"), "A known sender has Accept Sender.");
        Assert.IsNull(App.TryFind("ContactCardBlock"), "A known sender has Block Sender.");
    }

    /// <summary>
    /// A new sender has "Accept Sender" and "Block Sender", outside the Gatekeeper preview: Sam from a search.
    /// </summary>
    [TestMethod]
    public void AcceptBlockShowForNewSender()
    {
        OpenFromSearch("from: sam@newcorp.example", "Row_1_11", "MessageSender_11");
        Assert.AreEqual("Accept Sender", App.Find("ContactCardAccept").Name);
        Assert.AreEqual("Block Sender", App.Find("ContactCardBlock").Name);
    }

    /// <summary>
    /// Esc closes the card, and so does a click outside it.
    /// </summary>
    [TestMethod]
    public void CardClosesOnEsc()
    {
        OpenCard(right: false);
        App.Type(VirtualKeyShort.ESCAPE);
        App.WaitForGone("ContactCard");
        App.Find("MessageHeader_6");

        AutomationElement sender = OpenCard(right: false);
        Rectangle window = App.MainWindow.BoundingRectangle;
        Mouse.Click(new Point(window.Left + (window.Width / 2), window.Bottom - 40));
        App.WaitForGone("ContactCard");
        Assert.IsNotNull(sender);
    }

    // Runs a search, opens the row and clicks its sender name with a real mouse, so the card opens.
    private void OpenFromSearch(string query, string rowId, string senderId)
    {
        AutomationElement box  = App.Find("Main.Search");
        AutomationElement edit = box.FindFirstDescendant(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Edit)) ?? box;
        Mouse.Click(edit.GetClickablePoint());
        App.Type(query);
        App.Type(VirtualKeyShort.RETURN);
        App.Find(rowId).Patterns.SelectionItem.Pattern.Select();
        Mouse.Click(App.Find(senderId).GetClickablePoint());
        App.Find("ContactCard");
    }

    // The AutomationIds of the headers, rows and bundle rows of the Smart Inbox, from top to bottom.
    private List<string> ListOrder() =>
        [.. App.Find("SmartInboxList").FindAllDescendants()
            .Select(element => element.Properties.AutomationId.ValueOrDefault ?? "")
            .Where(id => id.StartsWith("Section_", StringComparison.Ordinal) || id.StartsWith("Row_", StringComparison.Ordinal) || id.StartsWith("DateGroup_", StringComparison.Ordinal))];

    // Opens Carol's message and clicks its sender name with a real mouse. Gives the sender name.
    private AutomationElement OpenCard(bool right)
    {
        if (App.TryFind("MessageSender_6") is null)
        {
            App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        }

        AutomationElement sender = App.Find("MessageSender_6");
        Point at                 = sender.GetClickablePoint();
        if (right)
        {
            Mouse.RightClick(at);
        }
        else
        {
            Mouse.Click(at);
        }

        App.Find("ContactCard");
        return sender;
    }
}
