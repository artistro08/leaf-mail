using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// Gmail reactions in the reader, on the v8 mail: "Lunch plans" from Ana with 👍 from Ana and Ben, your
/// own ❤️ and an orphan 😮 whose parent is not in the thread.
/// </summary>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class ReactionTests
{
    private AppDriver? _app;

    private AppDriver App => _app!;

    /// <summary>
    /// Starts the app on the v8 mail with a short send hold.
    /// </summary>
    [TestInitialize]
    public void StartApp()
    {
        _app = AppDriver.Start(true, null, "--seed-v8", "--send-ok", "--send-hold-ms", "2000");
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
    /// The reactions fold into their parent as chips: one card for the parent, the orphan as its own card.
    /// </summary>
    [TestMethod]
    public void ReactionsShowAsChips()
    {
        string id = OpenLunch();

        AutomationElement thumbs = App.Find($"Reaction_{id}_0");
        Assert.AreEqual("Ana, Ben reacted with \U0001F44D", thumbs.Name);
        Assert.AreEqual("\U0001F44D 2", thumbs.FindFirstDescendant(cf => cf.ByControlType(ControlType.Text))?.Name);
        Assert.AreEqual("You reacted with ❤️", App.Find($"Reaction_{id}_1").Name);
        // A chip of one reaction shows its count too, as Spark's chips do.
        Assert.AreEqual("❤️ 1", App.Find($"Reaction_{id}_1").FindFirstDescendant(cf => cf.ByControlType(ControlType.Text))?.Name);
        Assert.AreEqual(2, ById("MessageCard_").Count, "The thread does not show the parent and the orphan as cards.");
        Assert.AreEqual(0, ById("Attachment_").Count, "A reaction shows as an attachment.");
        App.Screenshot("task-9-reactions-light.png");
    }

    /// <summary>
    /// Outlook reactions: Dana's Outlook reaction mail folds into "Project files" (message 18) as a 👍 chip, not a card.
    /// </summary>
    [TestMethod]
    public void OutlookReactionShowsAsChip()
    {
        Open("Project files", "Dana Post");
        AutomationElement? chip = null;
        AppDriver.WaitUntil(() => (chip = App.TryFind("Reaction_18_0")) is not null, AppDriver.DefaultTimeout,
            () => "Project files shows no reaction chip.");
        Assert.AreEqual("Dana reacted with \U0001F44D", chip!.Name);
        Assert.AreEqual("\U0001F44D 1", chip.FindFirstDescendant(cf => cf.ByControlType(ControlType.Text))?.Name);
        Assert.AreEqual(1, ById("MessageCard_").Count, "The Outlook reaction shows as its own card.");
    }

    /// <summary>
    /// The reaction button opens the flyout with six emoji and More emoji.
    /// </summary>
    [TestMethod]
    public void ReactButtonOpensFlyout()
    {
        string id = OpenLunch();

        AutomationElement button = App.Find("ReactButton_" + id);
        Assert.AreEqual("Reaction", button.Name);
        button.Patterns.Invoke.Pattern.Invoke();

        App.Find("ReactionFlyout");
        Assert.AreEqual(6, ById("ReactionPick_").Count);
        Assert.AreEqual("More emoji", App.Find("ReactionMore").Name);
        App.Screenshot("task-9-flyout.png");
    }

    /// <summary>
    /// A pick sends the reaction with Undo for the hold; the chip shows, and the message goes after the hold.
    /// </summary>
    [TestMethod]
    public void PickSendsReactionWithUndo()
    {
        string id = OpenLunch();
        App.Find("ReactButton_" + id).Patterns.Invoke.Pattern.Invoke();

        App.Find("ReactionPick_5").Patterns.Invoke.Pattern.Invoke();

        Assert.AreEqual("Reaction sent", App.WaitForText("UndoToast"));
        App.Find("UndoButton");
        AppDriver.WaitUntil(() => ById("Reaction_" + id + "_").Any(chip => chip.Name == "You reacted with \U0001F389"), AppDriver.DefaultTimeout,
            () => "The sent reaction does not show.");
        string sent = Path.Combine(App.DataDir, "accounts", "1", "sent.eml");
        AppDriver.WaitUntil(() => File.Exists(sent), TimeSpan.FromSeconds(10), () => "The reaction did not go.");
        StringAssert.Contains(File.ReadAllText(sent), "text/vnd.google.email-reaction+json");
    }

    /// <summary>
    /// Undo within the hold takes the reaction back: the chip goes and nothing is sent.
    /// </summary>
    [TestMethod]
    public void UndoReactionWithinHold()
    {
        string id = OpenLunch();
        App.Find("ReactButton_" + id).Patterns.Invoke.Pattern.Invoke();
        App.Find("ReactionPick_5").Patterns.Invoke.Pattern.Invoke();
        App.WaitForText("UndoToast");

        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();

        AppDriver.WaitUntil(() => ById("Reaction_" + id + "_").All(chip => !chip.Name.EndsWith("\U0001F389", StringComparison.Ordinal)), AppDriver.DefaultTimeout,
            () => "The undone reaction still shows.");
        string sent = Path.Combine(App.DataDir, "accounts", "1", "sent.eml");
        AppDriver.AssertHolds(() => !File.Exists(sent), TimeSpan.FromSeconds(3), () => "The undone reaction went.");
    }

    /// <summary>
    /// The list mail of Club news takes no reaction.
    /// </summary>
    [TestMethod]
    public void NoReactButtonWhenNotAllowed()
    {
        Open("Club news");
        AppDriver.WaitUntil(() => ById("MessageCard_").Count > 0, AppDriver.DefaultTimeout, () => "Club news did not open.");
        AppDriver.AssertHolds(() => !ById("ReactButton_").Any(button => !button.IsOffscreen), TimeSpan.FromMilliseconds(500), () => "List mail has the reaction button.");
    }

    /// <summary>
    /// The thread takes no reaction in Trash, in Spam and in a Gatekeeper preview, though the same mail takes one in the
    /// inbox.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task NoReactButtonInTrashSpamOrPreview()
    {
        string id = OpenLunch();
        Assert.IsFalse(App.Find("ReactButton_" + id).IsOffscreen, "Lunch plans has no reaction button in the inbox.");

        // Trash
        RowOf("Lunch plans", "Ana Ruiz").Focus();
        App.Press(VirtualKeyShort.DELETE);
        App.WaitForText("UndoToast");
        App.Navigate("NavTrash");
        OpenListed("Lunch plans", "Ana Ruiz");
        AssertNoReactButton("Trash");

        // Spam, from the inbox of a new start
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--seed-v8", "--send-ok", "--send-hold-ms", "2000");
        App.Find("Row_1_6");
        _ = OpenLunch();
        RowOf("Lunch plans", "Ana Ruiz").Focus();
        App.TypeSimultaneously(VirtualKeyShort.SHIFT, VirtualKeyShort.KEY_1);
        AppDriver.WaitUntil(() => !ById("Row_").Any(found => found.Name.Contains("Lunch plans", StringComparison.Ordinal) && found.Name.Contains("Ana Ruiz", StringComparison.Ordinal)),
            AppDriver.DefaultTimeout, () => "Shift+1 did not move Lunch plans to Spam.");
        App.Navigate("NavSpam");
        OpenListed("Lunch plans", "Ana Ruiz");
        AssertNoReactButton("Spam");

        // Gatekeeper preview, on the base seed
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true);
        App.Find("GkCard_1_11").Patterns.Invoke.Pattern.Invoke();
        App.Find("PreviewBar");
        App.Find("ReaderMessage_11");
        AssertNoReactButton("a Gatekeeper preview");
    }

    /// <summary>
    /// Your older chip does not undo the reaction that is held: only the chip of the held reaction does.
    /// </summary>
    [TestMethod]
    public void OwnOlderChipKeepsHeldReaction()
    {
        string id = OpenLunch();
        App.Find("ReactButton_" + id).Patterns.Invoke.Pattern.Invoke();
        App.Find("ReactionPick_5").Patterns.Invoke.Pattern.Invoke();
        App.WaitForText("UndoToast");
        AppDriver.WaitUntil(() => ById("Reaction_" + id + "_").Any(chip => chip.Name == "You reacted with \U0001F389"), AppDriver.DefaultTimeout,
            () => "The sent reaction does not show.");

        ById("Reaction_" + id + "_").First(chip => chip.Name == "You reacted with ❤️").Patterns.Invoke.Pattern.Invoke();

        string sent = Path.Combine(App.DataDir, "accounts", "1", "sent.eml");
        AppDriver.WaitUntil(() => File.Exists(sent), TimeSpan.FromSeconds(10), () => "The older chip undid the held reaction.");
        StringAssert.Contains(File.ReadAllText(sent), "text/vnd.google.email-reaction+json");
    }

    /// <summary>
    /// The emoji box behind More emoji sends an emoji and drops letters and digits without a word. The test run does not
    /// open the emoji panel, so the test types into the box.
    /// </summary>
    [TestMethod]
    public void MoreEmojiTypesReaction()
    {
        string id = OpenLunch();
        App.Find("ReactButton_" + id).Patterns.Invoke.Pattern.Invoke();
        App.Find("ReactionMore").Patterns.Invoke.Pattern.Invoke();
        AutomationElement input = App.Find("ReactionInput");

        input.Patterns.Value.Pattern.SetValue("a");
        input.Patterns.Value.Pattern.SetValue("7");
        AppDriver.AssertHolds(() => App.TryFind("UndoToast") is null, TimeSpan.FromSeconds(1), () => "A letter or digit went as a reaction.");
        Assert.IsNotNull(App.TryFind("ReactionFlyout"), "A letter closed the flyout.");

        input.Patterns.Value.Pattern.SetValue("\U0001F680");
        Assert.AreEqual("Reaction sent", App.WaitForText("UndoToast"));
        AppDriver.WaitUntil(() => ById("Reaction_" + id + "_").Any(chip => chip.Name == "You reacted with \U0001F680"), AppDriver.DefaultTimeout,
            () => "The typed reaction does not show.");
    }

    // The reader shows the thread with no visible reaction button.
    private void AssertNoReactButton(string place)
    {
        AppDriver.WaitUntil(() => ById("MessageCard_").Count > 0 || ById("ReaderMessage_").Count > 0, AppDriver.DefaultTimeout, () => $"The thread did not open in {place}.");
        AppDriver.AssertHolds(() => !ById("ReactButton_").Any(button => !button.IsOffscreen), TimeSpan.FromMilliseconds(500), () => $"The reaction button shows in {place}.");
    }

    // The list row whose name has the text and the sender.
    private AutomationElement RowOf(string text, string sender)
    {
        AutomationElement? row = null;
        AppDriver.WaitUntil(() => (row = ById("Row_").FirstOrDefault(found => found.Name.Contains(text, StringComparison.Ordinal)
                && found.Name.Contains(sender, StringComparison.Ordinal))) is not null,
            AppDriver.DefaultTimeout, () => $"No row for '{text}'.");
        return row!;
    }

    // Opens a row of the current view, with no search.
    private void OpenListed(string text, string sender)
    {
        bool Shows() => App.TryFind("ReaderSubject")?.Properties.Name.ValueOrDefault?.StartsWith(text, StringComparison.Ordinal) == true;
        AppDriver.WaitUntil(() =>
        {
            if (Shows())
            {
                return true;
            }

            RowOf(text, sender).Patterns.SelectionItem.Pattern.Select();
            return AppDriver.TryWaitUntil(Shows, TimeSpan.FromMilliseconds(300));
        }, AppDriver.DefaultTimeout, () => $"'{text}' did not open.");
    }

    /// <summary>
    /// A collapsed message shows the emoji and counts of its reactions on its one line.
    /// </summary>
    [TestMethod]
    public void CollapsedMessageShowsReactions()
    {
        Open("Lunch plans", "Ana Ruiz");
        AutomationElement? line = null;
        AppDriver.WaitUntil(() => (line = ById("CollapsedReactions_").FirstOrDefault()) is not null, AppDriver.DefaultTimeout,
            () => "The collapsed parent shows no reactions.");
        StringAssert.Contains(line!.Name, "\U0001F44D 2", StringComparison.Ordinal);
        StringAssert.Contains(line.Name, "❤️ 1", StringComparison.Ordinal);
    }

    // Opens Lunch plans and gives the message ID of the parent: the card with the reaction list. The parent is older
    // than the orphan reaction, so it opens collapsed: expand it first.
    private string OpenLunch()
    {
        // The base seed has Alice's "Re: Lunch plans" too; the reaction thread is from Ana.
        Open("Lunch plans", "Ana Ruiz");
        AutomationElement? expand = null;
        AppDriver.WaitUntil(() => (expand = ById("MessageExpand_").FirstOrDefault()) is not null || ById("ReactionList_").Count > 1,
            AppDriver.DefaultTimeout, () => "Lunch plans did not open: " + string.Join(", ", ById("Message").Concat(ById("Reaction")).Select(e => e.Properties.AutomationId.ValueOrDefault)) + " subject " + App.TryFind("ReaderSubject")?.Properties.Name.ValueOrDefault);
        expand?.Patterns.Invoke.Pattern.Invoke();
        AutomationElement? list = null;
        AppDriver.WaitUntil(() => (list = ById("ReactionList_").FirstOrDefault(found => found.FindAllChildren().Length > 0)) is not null,
            AppDriver.DefaultTimeout, () => "Lunch plans shows no reactions.");
        return list!.Properties.AutomationId.Value["ReactionList_".Length..];
    }

    // Opens the first row that a search finds, whose name also has the sender when one is given.
    private void Open(string text, string sender = "")
    {
        AutomationElement box  = App.Find("Main.Search");
        AutomationElement edit = box.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)) ?? box;
        edit.Patterns.Value.Pattern.SetValue(text);
        AutomationElement? row = null;
        AppDriver.WaitUntil(() => (row = ById("Row_").FirstOrDefault(found => found.Name.Contains(text, StringComparison.Ordinal)
                && found.Name.Contains(sender, StringComparison.Ordinal))) is not null,
            AppDriver.DefaultTimeout, () => $"No row for '{text}'.");
        row!.Patterns.SelectionItem.Pattern.Select();

        // The search can reload the list after the pick, which drops it or closes the reader again just after: pick
        // again until the reader shows it for a whole second.
        bool Shows() => App.TryFind("ReaderSubject")?.Properties.Name.ValueOrDefault?.StartsWith(text, StringComparison.Ordinal) == true;
        AppDriver.WaitUntil(() =>
        {
            if (AppDriver.TryWaitUntil(Shows, TimeSpan.FromMilliseconds(300)) && AppDriver.Holds(Shows, TimeSpan.FromSeconds(1)))
            {
                return true;
            }

            ById("Row_").FirstOrDefault(found => found.Name.Contains(text, StringComparison.Ordinal) && found.Name.Contains(sender, StringComparison.Ordinal))?.Patterns.SelectionItem.Pattern.Select();
            return false;
        }, AppDriver.DefaultTimeout, () => $"'{text}' did not open.");
    }

    private List<AutomationElement> ById(string prefix) => App.FindAllByIdPrefix(prefix);
}
