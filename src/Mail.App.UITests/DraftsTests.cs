using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The Drafts view and the auto-save of the compose pane, driven in the real app on the seeded mailbox.
/// </summary>
/// <remarks>
/// The seed has two Gmail drafts: row 16, "Weekend plans" to Alice Park, a new message, and row 17, "Re: Contract
/// review" to Bob Stone, a reply in his thread (row 3). The app is offline, so a save writes the store only.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class DraftsTests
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
    /// Drafts sits between Snoozed and Sent. It lists the two drafts with their recipients, and the Smart Inbox shows
    /// neither of them.
    /// </summary>
    [TestMethod]
    public void DraftsNavItemListsDrafts()
    {
        Assert.IsNull(App.TryFind("Row_1_16"), "The Smart Inbox shows a draft.");
        Assert.IsNull(App.TryFind("Row_1_17"), "The Smart Inbox shows a draft.");
        int snoozed = App.FindNav("NavSnoozed").BoundingRectangle.Top;
        int drafts  = App.FindNav("NavDrafts").BoundingRectangle.Top;
        int sent    = App.FindNav("NavSent").BoundingRectangle.Top;
        Assert.IsTrue(snoozed < drafts && drafts < sent, $"Snoozed {snoozed}, Drafts {drafts}, Sent {sent}.");

        ShowDrafts();

        StringAssert.StartsWith(App.Find("Row_1_16").Name, "To: Alice Park, Weekend plans");
        StringAssert.StartsWith(App.Find("Row_1_17").Name, "To: Bob Stone, Re: Contract review");
        App.Screenshot("DraftsTests-drafts.png");
    }

    /// <summary>
    /// A click on a draft opens it in the compose pane with its fields. A reply draft opens as a reply.
    /// </summary>
    [TestMethod]
    public void OpenDraftLoadsCompose()
    {
        ShowDrafts();

        ClickRow("Row_1_17");

        WaitForField("ComposeSubject", "Re: Contract review");
        Assert.AreEqual("Reply", App.Find("ComposeDock").Name);
        Assert.AreEqual("bob@example.com", App.Find("ComposeTo").AsTextBox().Text);
        Assert.AreEqual("I will read it tonight.", App.BodyText().TrimEnd());

        ClickRow("Row_1_16");

        WaitForField("ComposeSubject", "Weekend plans");
        Assert.IsNull(App.TryFind("DiscardDialog"), "An unchanged draft asked.");
        Assert.AreEqual("New message", App.Find("ComposeDock").Name);
        Assert.AreEqual("alice@example.com", App.Find("ComposeTo").AsTextBox().Text);
        Assert.AreEqual("Are you free on Saturday?", App.BodyText().TrimEnd());
    }

    /// <summary>
    /// 2 s after the last key the draft is in Drafts. More text replaces it: Drafts still has one row for it.
    /// </summary>
    [TestMethod]
    public void TypingAutosavesDraft()
    {
        ShowDrafts();
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Autosave check";
        App.SetBodyText("First words");
        WaitForDraftRows("Autosave check", 1);

        // The span covers the 2 s save delay, so the second save has run while the count is checked.
        App.SetBodyText("First words and more");
        AppDriver.AssertHolds(() => DraftRows("Autosave check").Count == 1, TimeSpan.FromSeconds(3),
            () => $"Drafts has {DraftRows("Autosave check").Count} rows with 'Autosave check'.");
        Assert.IsNull(App.TryFind("ComposeDraftStatus"), "The pane shows a save error.");

        // The one row has the newest text.
        App.Find("ComposeClose").AsButton().Invoke();
        App.WaitForGone("ComposeDock");
        WaitForDraftRows("Autosave check", 1);
        ClickRow(DraftRows("Autosave check")[0].Properties.AutomationId.Value);
        WaitForField("ComposeBody", "First words and more");
    }

    /// <summary>
    /// A draft opens again with its formatting, from the HTML of the draft, so a send after the reopen
    /// still has the bold text.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ReopenedDraftKeepsFormatting()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok");
        App.Find("Row_1_6");
        ShowDrafts();
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Format check";
        App.Find("ComposeBody").Focus();
        App.Find("FormatBold").AsButton().Invoke();
        FlaUI.Core.Input.Keyboard.Type("Strong");
        App.Find("FormatBold").AsButton().Invoke();
        FlaUI.Core.Input.Keyboard.Type(" plain");
        WaitForDraftRows("Format check", 1);
        App.Find("ComposeClose").AsButton().Invoke();
        App.WaitForGone("ComposeDock");

        ClickRow(DraftRows("Format check")[0].Properties.AutomationId.Value);
        WaitForField("ComposeBody", "Strong plain");
        App.Find("SendButton").AsButton().Invoke();

        string file = Path.Combine(App.DataDir, "accounts", "1", "sent.eml");
        string html = "";
        AppDriver.WaitUntil(() =>
        {
            try
            {
                string raw = File.Exists(file) ? File.ReadAllText(file).Replace("=\r\n", "", StringComparison.Ordinal) : "";
                html       = raw.Contains("text/html", StringComparison.Ordinal) ? raw[raw.IndexOf("text/html", StringComparison.Ordinal)..] : "";
                return html.Length > 0;
            }
            catch (IOException)
            {
                return false;
            }
        }, AppDriver.DefaultTimeout, () => "No send.");
        StringAssert.Contains(html, "<b>Strong</b> plain");
    }

    /// <summary>
    /// A reply draft opens again with its quote rolled up under "...": the body has only the new text.
    /// </summary>
    [TestMethod]
    public void ReopenedDraftQuoteRolledUp()
    {
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        App.Find("ReaderReply").AsButton().Invoke();
        WaitForField("ComposeTo", "carol@example.com");
        App.Find("ComposeQuoteToggle").AsButton().Invoke();
        App.Find("ComposeQuote");
        App.SetBodyText("Reopen check");
        App.Find("ComposeClose").AsButton().Invoke();
        App.WaitForGone("ComposeDock");
        ShowDrafts();
        WaitForDraftRows("Re: Trip photos", 1);

        ClickRow(DraftRows("Re: Trip photos")[0].Properties.AutomationId.Value);

        WaitForField("ComposeBody", "Reopen check");
        Assert.AreEqual("Reply", App.Find("ComposeDock").Name);
        Assert.IsNull(App.TryFind("ComposeQuote"), "The quote shows at first.");
        AutomationElement toggle = App.Find("ComposeQuoteToggle");
        Assert.AreEqual("Show quoted text", toggle.Name);
        toggle.AsButton().Invoke();
        AppDriver.WaitUntil(() => (App.TryFind("ComposeQuote")?.AsTextBox().Text ?? "").Contains(" wrote:", StringComparison.Ordinal),
            AppDriver.DefaultTimeout, () => $"The quote is '{App.TryFind("ComposeQuote")?.AsTextBox().Text}'.");
    }

    /// <summary>
    /// A forward draft opens again with the file chip of the forwarded mail.
    /// </summary>
    [TestMethod]
    public void ForwardDraftKeepsChips()
    {
        App.Find("Row_1_7").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        App.Find("TopBar.Forward").AsButton().Invoke();
        App.Find("ComposeAttachment_0");
        App.SetBodyText("Forward check");
        App.Find("ComposeClose").AsButton().Invoke();
        App.WaitForGone("ComposeDock");
        ShowDrafts();
        WaitForDraftRows("Fwd: Quarterly report", 1);

        ClickRow(DraftRows("Fwd: Quarterly report")[0].Properties.AutomationId.Value);

        WaitForField("ComposeBody", "Forward check");
        StringAssert.StartsWith(App.Find("ComposeAttachment_0").Name, "report.pdf, ");
    }

    /// <summary>
    /// Close saves a changed draft without a question.
    /// </summary>
    [TestMethod]
    public void CloseSavesDraftWithoutAsking()
    {
        ShowDrafts();
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeSubject").AsTextBox().Text = "Closed early";
        App.SetBodyText("Half a thought");

        App.Find("ComposeClose").AsButton().Invoke();

        App.WaitForGone("ComposeDock");
        Assert.IsNull(App.TryFind("DiscardDialog"), "Close asked.");
        WaitForDraftRows("Closed early", 1);
        StringAssert.StartsWith(DraftRows("Closed early")[0].Name, "No recipients, Closed early");
    }

    /// <summary>
    /// Compose feedback: a draft with nothing of the user is never saved. Text typed and taken out again leaves an
    /// empty body, and neither the 2 s save nor Close puts a draft in Drafts.
    /// </summary>
    [TestMethod]
    public void EmptyDraftIsNotSaved()
    {
        ShowDrafts();
        int before = DraftRows("").Count;
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.SetBodyText("x");
        App.SetBodyText("");

        // The span covers the 2 s save delay.
        AppDriver.AssertHolds(() => DraftRows("").Count == before, TimeSpan.FromSeconds(3), () => "The 2 s save saved an empty draft.");
        App.Find("ComposeClose").AsButton().Invoke();

        App.WaitForGone("ComposeDock");
        AppDriver.AssertHolds(() => DraftRows("").Count == before, TimeSpan.FromSeconds(1), () => "An empty draft was saved.");
    }

    /// <summary>
    /// Compose feedback: a saved draft whose body the user empties again, with no recipients and no subject, goes from
    /// Drafts on Close.
    /// </summary>
    [TestMethod]
    public void EmptiedDraftIsDeletedOnClose()
    {
        ShowDrafts();
        int before = DraftRows("").Count;
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.SetBodyText("Gone soon");

        // A row names the recipients and the subject, not the body: the draft with neither is "No recipients,
        // (No subject)", so the rows are counted.
        WaitForDraftCount(before + 1);
        Assert.AreNotEqual(0, DraftRows("No recipients, (No subject)").Count, "The new draft is not 'No recipients, (No subject)'.");

        App.SetBodyText("");
        App.Find("ComposeClose").AsButton().Invoke();

        App.WaitForGone("ComposeDock");
        WaitForDraftCount(before);
    }

    /// <summary>
    /// Address text that is not a valid address yet stays in the draft: opened again, To has it.
    /// </summary>
    [TestMethod]
    public void UnfinishedAddressSurvivesReopen()
    {
        ShowDrafts();
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text      = "carol@exa";
        App.Find("ComposeSubject").AsTextBox().Text = "Half typed";

        App.Find("ComposeClose").AsButton().Invoke();
        App.WaitForGone("ComposeDock");
        WaitForDraftRows("Half typed", 1);
        ClickRow(DraftRows("Half typed")[0].Properties.AutomationId.Value);

        WaitForField("ComposeSubject", "Half typed");
        Assert.AreEqual("carol@exa", App.Find("ComposeTo").AsTextBox().Text);
    }

    /// <summary>
    /// Drafts in the light theme, for the screenshot.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task DraftsViewInLightTheme()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--theme", "light");
        ShowDrafts();
        App.Find("Row_1_16");
        App.Find("Row_1_17");
        App.Screenshot("DraftsTests-drafts-light.png");
    }

    /// <summary>
    /// A sent draft leaves Drafts.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task SendRemovesDraft()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok");
        ShowDrafts();
        ClickRow("Row_1_16");
        WaitForField("ComposeSubject", "Weekend plans");

        App.Find("SendButton").AsButton().Invoke();

        App.WaitForGone("ComposeDock");
        App.WaitForGone("Row_1_16");
        App.Find("Row_1_17");
    }

    /// <summary>
    /// Discard of an opened draft asks first, then deletes it from Drafts.
    /// </summary>
    [TestMethod]
    public void DiscardDeletesDraft()
    {
        ShowDrafts();
        ClickRow("Row_1_16");
        WaitForField("ComposeSubject", "Weekend plans");

        App.Find("DiscardButton").AsButton().Invoke();
        DialogButton("DiscardDialog", "Discard").Invoke();

        App.WaitForGone("ComposeDock");
        App.WaitForGone("Row_1_16");
        App.Find("Row_1_17");
    }

    /// <summary>
    /// Closing the window saves a changed draft without a question, and the next start lists it in Drafts.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ClosingWindowSavesDraft()
    {
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeSubject").AsTextBox().Text = "Saved on exit";
        App.SetBodyText("Half a thought");

        App.RequestClose();

        AppDriver.WaitUntil(() => App.HasExited, AppDriver.DefaultTimeout, () => "The app did not close.");
        _app = await App.RestartAsync();
        ShowDrafts();
        WaitForDraftRows("Saved on exit", 1);
    }

    /// <summary>
    /// Closing the window during a send waits for the send, then quits. The sent mail does not come back as a draft,
    /// and it goes once.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ClosingWindowDuringSendMakesNoDraft()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok", "--action-delay", "4000");
        App.Find("Row_1_6");
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Sent while closing";
        App.Find("SendButton").AsButton().Invoke();
        AppDriver.WaitUntil(() => !App.Find("SendButton").IsEnabled, AppDriver.DefaultTimeout, () => "The send did not start.");

        App.RequestClose();

        AppDriver.WaitUntil(() => App.HasExited, AppDriver.DefaultTimeout, () => "The app did not close.");
        string[] sends = File.ReadAllLines(Path.Combine(App.DataDir, "send.txt"));
        Assert.AreEqual(1, sends.Length, $"send.txt has {string.Join(" | ", sends)}.");
        _app = await App.RestartAsync();
        ShowDrafts();
        App.Find("Row_1_16");
        Assert.AreEqual(0, DraftRows("Sent while closing").Count, "The sent mail came back as a draft.");
    }

    // Shows the Drafts view and waits for a seeded draft or the empty state.
    private void ShowDrafts()
    {
        App.Navigate("NavDrafts");
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Properties.Name.ValueOrDefault == "Drafts", AppDriver.DefaultTimeout,
            () => "The list title is not 'Drafts'.");
    }

    // The rows of the list whose name has the text.
    private List<AutomationElement> DraftRows(string text) =>
        [.. App.MainWindow.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem))
            .Where(row => (row.Properties.AutomationId.ValueOrDefault ?? "").StartsWith("Row_", StringComparison.Ordinal)
                && (row.Properties.Name.ValueOrDefault ?? "").Contains(text, StringComparison.Ordinal))];

    private void WaitForDraftCount(int count) =>
        AppDriver.WaitUntil(() => DraftRows("").Count == count, AppDriver.DefaultTimeout,
            () => $"Drafts has {DraftRows("").Count} rows, not {count}.");

    private void WaitForDraftRows(string text, int count) =>
        AppDriver.WaitUntil(() => DraftRows(text).Count == count, AppDriver.DefaultTimeout,
            () => $"Drafts has {DraftRows(text).Count} rows with '{text}'.");

    private void WaitForField(string automationId, string text) =>
        AppDriver.WaitUntil(() => FieldText(automationId) == text, AppDriver.DefaultTimeout, () => $"{automationId} is '{FieldText(automationId)}'.");

    // The text of a field. The body is a rich editor; see AppDriver.BodyText.
    private string? FieldText(string automationId) =>
        automationId == "ComposeBody" ? App.BodyText() : App.TryFind(automationId)?.AsTextBox().Text;

    // Clicks a row in its middle, as a person does. A click opens a draft; a selection does not.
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
        AutomationElement dialog  = App.Find(dialogId);
        AutomationElement? button = null;
        AppDriver.WaitUntil(() => (button = dialog.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByName(name)))) is not null,
            AppDriver.DefaultTimeout, () => $"The dialog has no '{name}' button.");
        return button!.AsButton();
    }
}
