using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The open conversation follows new mail and sends, a reply shows in the list as "Me",
/// and the drafts of a thread show under its messages. Item 86 is in <see cref="ReactionTests"/>.
/// </summary>
/// <remarks>
/// Carol's thread is row 1_6 (messages 4 to 6). <c>--new-mail 1</c> adds a reply from Carol to it. Offline mode has
/// no SMTP, so a send stays an outbox row of the core, which the thread and the list show at once.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class ThreadUpdateTests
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
    /// Item 91: a thread page (list mode) shows a new message of its thread at once, with no reopen.
    /// </summary>
    [TestMethod]
    public void ThreadPageShowsNewMail()
    {
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        App.Navigate("NavSmart");
        AutomationElement row = App.Find("Row_1_6");
        row.Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "Row_1_6", AppDriver.DefaultTimeout,
            () => "The focus is not on Row_1_6.");
        App.Type(VirtualKeyShort.RETURN);
        App.Find("Page.Thread");
        App.Find("MessageCard_6");
        int before = ById("MessageCard_").Count;

        App.LaunchAgain("--new-mail", "1");

        AppDriver.WaitUntil(() => ById("MessageCard_").Count == before + 1, AppDriver.DefaultTimeout,
            () => $"The page shows {ById("MessageCard_").Count} messages, not {before + 1}.");
        App.Find("Page.Thread");
    }

    /// <summary>
    /// Items 85/90 and 88: a reply shows in the open thread at once, and its row names the sender "Me".
    /// </summary>
    [TestMethod]
    public void ReplyShowsInThreadAndListAsMe()
    {
        OpenCarol();
        int before = ById("MessageCard_").Count;
        App.Find("ReaderReply").AsButton().Invoke();
        AppDriver.WaitUntil(() => App.TryFind("ComposeTo")?.AsTextBox().Text == "carol@example.com", AppDriver.DefaultTimeout,
            () => "The reply did not open.");
        App.SetBodyText("Sounds good");
        App.Find("SendButton").AsButton().Invoke();
        App.WaitForGone("ComposeDock");

        AppDriver.WaitUntil(() => ById("MessageCard_").Count == before + 1, AppDriver.DefaultTimeout,
            () => $"The thread shows {ById("MessageCard_").Count} messages, not {before + 1}.");
        WaitForPreview("Row_1_6", "Sounds good", "Carol");
    }

    /// <summary>
    /// Reply order: a reply shows on its row as "Me", but the thread keeps its place in the list. Only mail from
    /// others moves a thread up.
    /// </summary>
    [TestMethod]
    public void ReplyDoesNotMoveThreadUp()
    {
        List<string> before = RowOrder();
        OpenCarol();
        App.Find("ReaderReply").AsButton().Invoke();
        AppDriver.WaitUntil(() => App.TryFind("ComposeTo")?.AsTextBox().Text == "carol@example.com", AppDriver.DefaultTimeout,
            () => "The reply did not open.");
        App.SetBodyText("Sounds good");
        App.Find("SendButton").AsButton().Invoke();
        App.WaitForGone("ComposeDock");

        WaitForPreview("Row_1_6", "Sounds good", "Carol");
        CollectionAssert.AreEqual(before, RowOrder(), "The reply moved the thread.");
    }

    // The AutomationIds of the list rows, top to bottom.
    private List<string> RowOrder() => [.. ById("Row_").Select(row => row.Properties.AutomationId.Value)];

    /// <summary>
    /// Item 95: a reply draft shows as a card under the messages: "Draft", its recipients, Delete, Edit and Send. Edit
    /// opens it, and Delete and Send are off while it is open. Delete asks, then says "Draft removed".
    /// </summary>
    [TestMethod]
    public void DraftShowsUnderThread()
    {
        OpenCarol();
        App.Find("ReaderReply").AsButton().Invoke();
        AppDriver.WaitUntil(() => App.TryFind("ComposeTo")?.AsTextBox().Text == "carol@example.com", AppDriver.DefaultTimeout,
            () => "The reply did not open.");
        App.SetBodyText("Draft check");
        App.Find("ComposeClose").AsButton().Invoke();
        App.WaitForGone("ComposeDock");

        AutomationElement card = WaitForOne("DraftCard_");
        string id              = card.Properties.AutomationId.Value["DraftCard_".Length..];
        StringAssert.Contains(App.Find("DraftTo_" + id).Name, "Carol", StringComparison.Ordinal);
        Assert.IsTrue(card.FindFirstDescendant(cf => cf.ByName("Draft")) is not null, "The card has no Draft pill.");

        App.Find("DraftEdit_" + id).AsButton().Invoke();
        AppDriver.WaitUntil(() => App.BodyText().Contains("Draft check", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => "Edit did not open the draft.");

        // The draft saves under a new id while it is open, so the card to check is the one that shows now.
        AppDriver.WaitUntil(() => ById("DraftDelete_").Count == 1 && !ById("DraftDelete_")[0].IsEnabled && !ById("DraftSend_")[0].IsEnabled,
            AppDriver.DefaultTimeout, () => "Delete or Send is on while the draft is open.");
        App.Find("ComposeClose").AsButton().Invoke();
        App.WaitForGone("ComposeDock");

        AutomationElement delete = null!;
        AppDriver.WaitUntil(() => ById("DraftDelete_") is [{ IsEnabled: true } found] && (delete = found) is not null, AppDriver.DefaultTimeout,
            () => "Delete is off after the compose closed.");
        delete.AsButton().Invoke();
        DialogButton("DeleteDraftDialog", "Delete").Invoke();
        Assert.AreEqual("Draft removed", App.WaitForText("UndoToast"));
        AppDriver.WaitUntil(() => ById("DraftCard_").Count == 0, AppDriver.DefaultTimeout, () => "The draft card stays.");
    }

    /// <summary>
    /// Draft content: the seeded reply draft to Bob shows its text on its card in his thread, and a click on the text
    /// opens the draft, as Edit does.
    /// </summary>
    [TestMethod]
    public void DraftShowsItsContentInThread()
    {
        App.Find("Row_1_3").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");

        AutomationElement text = App.Find("DraftText_17");
        Assert.AreEqual("I will read it tonight.", text.Name);
        Assert.IsFalse(text.IsOffscreen, "The draft text is not visible.");

        text.Click();
        AppDriver.WaitUntil(() => App.BodyText().Contains("I will read it tonight.", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => "A click on the draft text did not open the draft.");
    }

    /// <summary>
    /// Item 88: a reply in a bundle shows as "Me" on its row, but the bundle's sender line keeps the inbound sender.
    /// </summary>
    [TestMethod]
    public void BundleSendersStayInboundAfterReply()
    {
        string before = BundleSenders();
        AutomationElement bundle = App.Find("Bundle_notifications");
        bundle.Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "Bundle_notifications", AppDriver.DefaultTimeout,
            () => "The focus is not on the Notifications row.");
        App.Type(VirtualKeyShort.RETURN);
        App.Find("Page.Bundle_notifications");
        App.Find("Row_1_9").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        App.Find("ReaderReply").AsButton().Invoke();
        AppDriver.WaitUntil(() => App.TryFind("ComposeBody") is not null, AppDriver.DefaultTimeout, () => "The reply did not open.");
        App.SetBodyText("Thanks");
        App.Find("SendButton").AsButton().Invoke();
        App.WaitForGone("ComposeDock");
        WaitForPreview("Row_1_9", "Thanks", null);

        App.Find("ListBack").AsButton().Invoke();
        App.WaitForGone("Page.Bundle_notifications");

        string after = BundleSenders();
        Assert.AreEqual(before, after, "The bundle's sender line changed after the reply.");
        Assert.IsFalse(after.Split(',', StringSplitOptions.TrimEntries).Contains("Me"), $"The sender line is '{after}'.");
    }

    // The names on the sender line of the Notifications bundle, joined with commas.
    private string BundleSenders() =>
        string.Join(",", App.Find("BundleSenders_notifications")
            .FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
            .Select(text => (text.Properties.Name.ValueOrDefault ?? "").Trim().TrimEnd(','))
            .Where(name => name.Length > 0));

    // Selects Carol's row in the split view and waits for her thread.
    private void OpenCarol()
    {
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        App.Find("MessageCard_6");
    }

    // Waits until a row previews the user's reply, while it still names the other person, not "Me" (Spark order 2).
    private void WaitForPreview(string rowId, string reply, string? sender)
    {
        AppDriver.WaitUntil(() => App.Find(rowId).FindAllDescendants().Any(e => (e.Properties.Name.ValueOrDefault ?? "").StartsWith(reply, StringComparison.Ordinal)),
            AppDriver.DefaultTimeout, () => $"The row does not preview '{reply}'.");
        string name = App.Find(rowId).Name;
        Assert.IsFalse(name.StartsWith("Me, ", StringComparison.Ordinal) || name.Contains(", Me, ", StringComparison.Ordinal), $"The row is named '{name}'.");
        if (sender is not null)
        {
            StringAssert.Contains(name, sender, StringComparison.Ordinal);
        }
    }

    // Waits for exactly one control whose AutomationId starts with a prefix.
    private AutomationElement WaitForOne(string prefix)
    {
        List<AutomationElement> found = [];
        AppDriver.WaitUntil(() => (found = ById(prefix)).Count == 1, AppDriver.DefaultTimeout,
            () => $"{found.Count} controls start with '{prefix}'.");
        return found[0];
    }

    private List<AutomationElement> ById(string prefix) => App.FindAllByIdPrefix(prefix);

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
