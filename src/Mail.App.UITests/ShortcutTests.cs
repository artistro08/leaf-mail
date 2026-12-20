using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The Gmail keyboard shortcuts, driven with real key presses in the app on the seeded mailbox. Each test covers one
/// group of the shortcut table of the spec.
/// </summary>
/// <remarks>
/// The keys go in as virtual keys, as a keyboard sends them, so the window sees the key and Shift. People holds 2_1
/// Ivy, 1_8 Erin, 1_7 Dave and 1_6 Carol, in that order. Carol's thread holds messages 4, 5 and 6.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class ShortcutTests
{
    private static readonly int[] CarolMessages = [4, 5, 6];

    private static readonly string[] DeleteCaps = ["Delete", "or", "#"];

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
    /// J and K move to the next and the previous conversation. N and P move between the messages of the open thread.
    /// U goes back to the list. In list mode, O and Enter open a thread page, Esc goes back, and J opens the next
    /// conversation while a thread page shows.
    /// </summary>
    [TestMethod]
    public void NavigationKeysMoveAndOpen()
    {
        FocusRow("Row_1_7");
        Press(VirtualKeyShort.KEY_J);
        WaitSelected("Row_1_6");
        App.Find("ReaderMessage_6");
        Press(VirtualKeyShort.KEY_K);
        WaitSelected("Row_1_7");
        App.Find("ReaderMessage_7");
        Press(VirtualKeyShort.KEY_J);
        WaitSelected("Row_1_6");

        // Messages of Carol's thread: the newest is current at the start.
        WaitCurrent("ReaderMessage_6");
        Press(VirtualKeyShort.KEY_P);
        WaitCurrent("ReaderMessage_5");
        App.Find("MailText_5");
        Press(VirtualKeyShort.KEY_P);
        WaitCurrent("ReaderMessage_4");
        Press(VirtualKeyShort.KEY_N);
        WaitCurrent("ReaderMessage_5");

        // U from a button of the reader puts the focus back on the row.
        App.Find("ReaderReply").Focus();
        Press(VirtualKeyShort.KEY_U);
        AppDriver.WaitUntil(() => FocusedId() == "Row_1_6", AppDriver.DefaultTimeout, () => $"The focus is on '{FocusedId()}'.");

        // List mode, from the command bar: the open thread becomes a thread page. Esc goes back to the list.
        Chord(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_K);
        App.Find("CommandBar.Input").AsTextBox().Text = "toggle view";
        App.Find("Command_ToggleView");
        Press(VirtualKeyShort.RETURN);
        App.WaitForGone("Main.ReaderColumn");
        WaitPage("Row_1_6");
        Press(VirtualKeyShort.ESCAPE);
        WaitPage(null);
        FocusRow("Row_1_7");
        Press(VirtualKeyShort.KEY_O);
        WaitPage("Row_1_7");
        Press(VirtualKeyShort.KEY_J);
        WaitPage("Row_1_6");
        Press(VirtualKeyShort.ESCAPE);
        WaitPage(null);
        Press(VirtualKeyShort.RETURN);
        WaitPage("Row_1_6");
        Press(VirtualKeyShort.KEY_U);
        WaitPage(null);
    }

    /// <summary>
    /// In list mode, U and Esc on a thread page go back to the list, with the row of the thread focused.
    /// </summary>
    [TestMethod]
    public void UAndEscGoBackFromThreadPage()
    {
        Chord(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_K);
        App.Find("CommandBar.Input").AsTextBox().Text = "toggle view";
        App.Find("Command_ToggleView");
        Press(VirtualKeyShort.RETURN);
        App.WaitForGone("Main.ReaderColumn");

        foreach (VirtualKeyShort key in (VirtualKeyShort[])[VirtualKeyShort.KEY_U, VirtualKeyShort.ESCAPE])
        {
            FocusRow("Row_1_6");
            Press(VirtualKeyShort.RETURN);
            WaitPage("Row_1_6");
            Press(key);
            WaitPage(null);
            AppDriver.WaitUntil(() => FocusedId() == "Row_1_6", AppDriver.DefaultTimeout, () => $"After {key} the focus is on '{FocusedId()}'.");
        }
    }

    /// <summary>
    /// E is Done, # is Trash, ! is Report spam, S is Pin, Shift+U and Shift+I mark unread and read, B opens the snooze
    /// picker, and Ctrl+Shift+E sweeps the card of the selected row.
    /// </summary>
    [TestMethod]
    public void ActionKeysRunTheirActions()
    {
        FocusRow("Row_1_7");
        Press(VirtualKeyShort.KEY_E);
        App.WaitForGone("Row_1_7");
        App.Find("UndoToast", "Marked as done");

        FocusRow("Row_1_8");
        Chord(VirtualKeyShort.SHIFT, VirtualKeyShort.KEY_3);
        App.WaitForGone("Row_1_8");
        App.Find("UndoToast", "Moved to trash");

        FocusRow("Row_2_1");
        Chord(VirtualKeyShort.SHIFT, VirtualKeyShort.KEY_1);
        App.WaitForGone("Row_2_1");
        App.Find("UndoToast", "Reported as spam");

        FocusRow("Row_1_6");
        Press(VirtualKeyShort.KEY_S);
        App.Find("UndoToast", "Pinned");
        Chord(VirtualKeyShort.SHIFT, VirtualKeyShort.KEY_U);
        AppDriver.WaitUntil(() => App.TryFind("Row_1_6")?.Name.StartsWith("Unread, ", StringComparison.Ordinal) == true, AppDriver.DefaultTimeout,
            () => "Shift+U did not mark Carol unread.");
        FocusRow("Row_1_6");
        Chord(VirtualKeyShort.SHIFT, VirtualKeyShort.KEY_I);
        AppDriver.WaitUntil(() => App.TryFind("Row_1_6")?.Name.StartsWith("Unread, ", StringComparison.Ordinal) == false, AppDriver.DefaultTimeout,
            () => "Shift+I did not mark Carol read.");

        FocusRow("Row_1_6");
        Press(VirtualKeyShort.KEY_B);
        App.Find("CommandBar");
        App.Find("Command_SnoozeTomorrow");
        Press(VirtualKeyShort.ESCAPE);
        App.WaitForGone("CommandBar");

        FocusRow("Row_1_3");
        Chord(VirtualKeyShort.CONTROL, VirtualKeyShort.SHIFT, VirtualKeyShort.KEY_E);
        App.WaitForGone("Row_1_3");
        StringAssert.StartsWith(App.WaitForText("UndoToast"), "Marked ");
    }

    /// <summary>
    /// X turns on the native multiple selection of the list and checks the row. J moves the focus only. An action then
    /// applies to every checked row, with one toast, and Undo brings all back.
    /// </summary>
    [TestMethod]
    public void XSelectsRowsForOneAction()
    {
        FocusRow("Row_1_7");
        Press(VirtualKeyShort.KEY_X);
        AppDriver.WaitUntil(() => HasCheck("Row_1_7"), AppDriver.DefaultTimeout, () => "Dave shows no check.");
        Press(VirtualKeyShort.KEY_J);
        AppDriver.WaitUntil(() => FocusedId() == "Row_1_6", AppDriver.DefaultTimeout, () => $"J moved the focus to '{FocusedId()}'.");
        Press(VirtualKeyShort.KEY_X);
        AppDriver.WaitUntil(() => HasCheck("Row_1_6"), AppDriver.DefaultTimeout, () => "Carol shows no check.");

        Press(VirtualKeyShort.KEY_E);
        App.WaitForGone("Row_1_7");
        App.WaitForGone("Row_1_6");
        Assert.IsNotNull(App.TryFind("Row_1_8"), "Done took Erin too.");
        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        App.Find("Row_1_7");
        App.Find("Row_1_6");
        Assert.IsFalse(HasCheck("Row_1_6"), "The check stays after the action.");

        // X twice clears the check.
        FocusRow("Row_1_8");
        Press(VirtualKeyShort.KEY_X);
        AppDriver.WaitUntil(() => HasCheck("Row_1_8"), AppDriver.DefaultTimeout, () => "Erin shows no check.");
        Press(VirtualKeyShort.KEY_X);
        AppDriver.WaitUntil(() => !HasCheck("Row_1_8"), AppDriver.DefaultTimeout, () => "Erin keeps the check.");
    }

    /// <summary>
    /// An action on a row that X did not select applies to that row only, and the selected rows stay.
    /// </summary>
    [TestMethod]
    public void ActionOnUncheckedRowSkipsTheSelection()
    {
        FocusRow("Row_1_7");
        Press(VirtualKeyShort.KEY_X);
        AppDriver.WaitUntil(() => HasCheck("Row_1_7"), AppDriver.DefaultTimeout, () => "Dave shows no check.");
        Press(VirtualKeyShort.KEY_K);
        AppDriver.WaitUntil(() => FocusedId() == "Row_1_8", AppDriver.DefaultTimeout, () => $"K moved the focus to '{FocusedId()}'.");
        Press(VirtualKeyShort.KEY_E);
        App.WaitForGone("Row_1_8");
        AppDriver.AssertHolds(() => App.TryFind("Row_1_7") is not null, TimeSpan.FromMilliseconds(500), () => "Done took the selected row too.");
    }

    /// <summary>
    /// R, A and F open the dock with reply, reply all and forward. C opens compose, and / puts the focus in the
    /// search box.
    /// </summary>
    [TestMethod]
    public void ReplyKeysOpenTheBoxes()
    {
        FocusRow("Row_1_6");
        App.WaitForText("ReaderSubject");

        Press(VirtualKeyShort.KEY_R);
        AppDriver.WaitUntil(() => App.TryFind("ComposeSubject")?.AsTextBox().Text == "Re: Trip photos", AppDriver.DefaultTimeout,
            () => "R did not open a reply.");
        CloseDock();

        Press(VirtualKeyShort.KEY_F);
        AppDriver.WaitUntil(() => App.TryFind("ComposeSubject")?.AsTextBox().Text == "Fwd: Re: Trip photos", AppDriver.DefaultTimeout,
            () => $"F did not open a forward. The focus is on '{FocusedId()}' ({App.Automation.FocusedElement()?.ControlType}).");
        CloseDock();

        Press(VirtualKeyShort.KEY_A);
        AppDriver.WaitUntil(() => App.TryFind("ComposeDock")?.Name == "Reply all", AppDriver.DefaultTimeout,
            () => $"A did not open reply all. The dock is '{App.TryFind("ComposeDock")?.Name}'.");
        CloseDock();

        Press(VirtualKeyShort.KEY_C);
        App.Find("ComposeTo");
        Press(VirtualKeyShort.ESCAPE);
        App.WaitForGone("ComposeTo");

        FocusRow("Row_1_6");
        Press(VirtualKeyShort.OEM_2);
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.ControlType == ControlType.Edit, AppDriver.DefaultTimeout,
            () => "/ did not focus the search box.");
    }

    /// <summary>
    /// G then I, S, T, D or N goes to Inbox, Pinned, Sent, Done or New Senders. A G older than 1.5 s is dropped.
    /// </summary>
    [TestMethod]
    public void GoToSequencesChangeTheView()
    {
        FocusRow("Row_1_6");
        GoTo(VirtualKeyShort.KEY_S, "Pinned");
        GoTo(VirtualKeyShort.KEY_T, "Sent");
        GoTo(VirtualKeyShort.KEY_D, "Done");
        GoTo(VirtualKeyShort.KEY_N, "New Senders");
        GoTo(VirtualKeyShort.KEY_I, "Smart Inbox");

        App.Find("Row_1_6");
        Press(VirtualKeyShort.KEY_G);

        // slopwatch-ignore: SW004 The claim is that G times out, so its wait for the second key must pass before D.
        Thread.Sleep(1800);
        Press(VirtualKeyShort.KEY_D);
        AppDriver.AssertHolds(() => App.Find("TopBar.Title").Name == "Smart Inbox", TimeSpan.FromMilliseconds(800), () => "G timed out, but D still went to Done.");
    }

    /// <summary>
    /// ? shows the list of the shortcuts. Esc closes it.
    /// </summary>
    [TestMethod]
    public void QuestionMarkShowsHelp()
    {
        FocusRow("Row_1_6");
        Chord(VirtualKeyShort.SHIFT, VirtualKeyShort.OEM_2);

        AutomationElement help = App.Find("ShortcutHelp");
        foreach (string text in new[] { "Report spam", "Ctrl+K", "g then i", "Mark as unread", "Undo the last action" })
        {
            Assert.IsNotNull(help.FindFirstDescendant(cf => cf.ByName(text)), $"The list has no '{text}'.");
        }

        Press(VirtualKeyShort.ESCAPE);
        App.WaitForGone("ShortcutHelp");
    }

    /// <summary>
    /// Z undoes the last action while its toast shows.
    /// </summary>
    [TestMethod]
    public void ZUndoesLastAction()
    {
        FocusRow("Row_1_7");
        Press(VirtualKeyShort.KEY_E);
        App.WaitForGone("Row_1_7");
        App.Find("UndoButton");

        Press(VirtualKeyShort.KEY_Z);

        App.Find("Row_1_7");
        App.WaitForGone("UndoToast");
    }

    /// <summary>
    /// E, # and J typed in the search box, compose and the command bar type text and run no action.
    /// </summary>
    [TestMethod]
    public void KeysIgnoredWhileTyping()
    {
        // Search box
        AutomationElement edit = App.Find("Main.Search").FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit))!;
        edit.Focus();
        TypeTrap();
        AppDriver.WaitUntil(() => edit.Patterns.Value.Pattern.Value.Value == "e#j", AppDriver.DefaultTimeout,
            () => $"The search box has '{edit.Patterns.Value.Pattern.Value.Value}'.");
        AssertNoAction();

        // Esc closes the suggestions, then clears the box, then leaves the search.
        string SearchState() => $"{edit.Patterns.Value.Pattern.Value.Value}|{App.TryFind("Row_1_7") is null}|{App.TryFind("SearchSuggestion_0") is null}";
        for (int press = 0; press < 3 && App.TryFind("Row_1_7") is null; press++)
        {
            string before = SearchState();
            Press(VirtualKeyShort.ESCAPE);
            AppDriver.TryWaitUntil(() => SearchState() != before, TimeSpan.FromSeconds(1));
        }

        App.Find("Row_1_7");

        // Compose
        FocusRow("Row_1_7");
        Press(VirtualKeyShort.KEY_C);
        AutomationElement compose = App.Find("ComposeBody");
        compose.Focus();
        TypeTrap();
        AppDriver.WaitUntil(() => AppDriver.BodyText(compose) == "e#j", AppDriver.DefaultTimeout, () => $"The compose body is '{AppDriver.BodyText(compose)}'.");
        AssertNoAction();
        AppDriver.SetBodyText(compose, "");
        App.Find("DiscardButton").AsButton().Invoke();
        App.WaitForGone("ComposeTo");

        // Command bar
        FocusRow("Row_1_7");
        Chord(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_K);
        AutomationElement input = App.Find("CommandBar.Input");
        TypeTrap();
        AppDriver.WaitUntil(() => input.AsTextBox().Text == "e#j", AppDriver.DefaultTimeout, () => $"The command bar has '{input.AsTextBox().Text}'.");
        AssertNoAction();
        Assert.IsNotNull(App.TryFind("Row_1_7"), "A key in the command bar ran an action.");
    }

    /// <summary>
    /// E, # and J, and Backspace, typed in the dock and in the pop-out window type text and run
    /// no action: no undo toast, the row stays, and Back does not run. A focused button of the dock also runs no key.
    /// </summary>
    [TestMethod]
    public void KeysIgnoredWhileTypingInDockAndPopOut()
    {
        _ = App.WindowHandle;

        // Done, then the Smart Inbox, so Backspace has a page to go back to.
        App.Navigate("NavDone");
        App.WaitForGone("Row_1_7");
        App.Navigate("NavSmart");
        FocusRow("Row_1_7");
        App.Find("ReaderReply").AsButton().Invoke();
        AutomationElement body = App.Find("ComposeBody");
        body.Focus();
        TypeTrap();
        Press(VirtualKeyShort.BACK);
        AppDriver.WaitUntil(() => AppDriver.BodyText(body) == "e#", AppDriver.DefaultTimeout, () => $"The dock body is '{AppDriver.BodyText(body)}'.");
        AssertNoAction();
        Assert.IsNotNull(App.TryFind("Row_1_7"), "A key in the dock ran an action.");

        App.Find("SendButton").Focus();
        Press(VirtualKeyShort.KEY_E);
        AssertNoAction();

        App.Find("ComposePopOut").AsButton().Invoke();
        AutomationElement window = App.Find("ComposeWindow");
        AutomationElement popped = window.FindFirstDescendant(cf => cf.ByAutomationId("ComposeBody"))!;
        popped.Focus();
        TypeTrap();
        Press(VirtualKeyShort.BACK);
        AppDriver.WaitUntil(() => AppDriver.BodyText(popped).Length == 4, AppDriver.DefaultTimeout, () => $"The pop-out body is '{AppDriver.BodyText(popped)}'.");
        AssertNoAction();
        Assert.IsNotNull(App.TryFind("Row_1_7"), "A key in the pop-out ran an action.");

        window.FindFirstDescendant(cf => cf.ByAutomationId("DiscardButton"))!.AsButton().Invoke();
        App.Find("DiscardDialog").FindFirstDescendant(cf => cf.ByName("Discard").And(cf.ByControlType(ControlType.Button)))!.AsButton().Invoke();
        App.WaitForGone("ComposeWindow");
    }

    /// <summary>
    /// The Delete key moves the selected conversation to the trash, with the undo toast. Undo brings it back.
    /// </summary>
    [TestMethod]
    public void DeleteKeyTrashesSelectedRow()
    {
        FocusRow("Row_1_7");
        Press(VirtualKeyShort.DELETE);
        App.WaitForGone("Row_1_7");
        Assert.AreEqual("Moved to trash", App.WaitForText("UndoToast"));

        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        App.Find("Row_1_7");
    }

    /// <summary>
    /// The Delete key in the search box deletes a character and runs no action.
    /// </summary>
    [TestMethod]
    public void DeleteKeyIgnoredWhileTyping()
    {
        AutomationElement edit = App.Find("Main.Search").FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit))!;
        edit.Focus();
        App.Type("ab");
        Press(VirtualKeyShort.HOME);
        Press(VirtualKeyShort.DELETE);
        AppDriver.WaitUntil(() => edit.Patterns.Value.Pattern.Value.Value == "b", AppDriver.DefaultTimeout,
            () => $"The search box has '{edit.Patterns.Value.Pattern.Value.Value}'.");
        AssertNoAction();
    }

    /// <summary>
    /// In Trash the Delete key does nothing: there is no permanent delete.
    /// </summary>
    [TestMethod]
    public void DeleteKeyDoesNothingInTrash()
    {
        FocusRow("Row_1_7");
        Press(VirtualKeyShort.DELETE);
        App.WaitForGone("Row_1_7");
        App.WaitForGone("UndoToast");

        App.Navigate("NavTrash");
        FocusRow("Row_1_7");
        Press(VirtualKeyShort.DELETE);
        AppDriver.AssertHolds(() => App.TryFind("Row_1_7") is not null && App.TryFind("UndoToast") is null, TimeSpan.FromSeconds(1), () => "Delete in Trash took the row.");
    }

    /// <summary>
    /// In Spam the Delete key does nothing: Not spam is the only action there.
    /// </summary>
    [TestMethod]
    public void DeleteKeyDoesNothingInSpam()
    {
        FocusRow("Row_1_7");
        Chord(VirtualKeyShort.SHIFT, VirtualKeyShort.KEY_1);
        App.WaitForGone("Row_1_7");
        App.WaitForGone("UndoToast");

        App.Navigate("NavSpam");
        FocusRow("Row_1_7");
        Press(VirtualKeyShort.DELETE);
        AppDriver.AssertHolds(() => App.TryFind("Row_1_7") is not null && App.TryFind("UndoToast") is null, TimeSpan.FromSeconds(1), () => "Delete in Spam took the row.");
    }

    /// <summary>
    /// Delete with two rows that X selected moves both to the trash with one toast. Undo brings both back.
    /// </summary>
    [TestMethod]
    public void DeleteKeyTrashesCheckedRows()
    {
        FocusRow("Row_1_7");
        Press(VirtualKeyShort.KEY_X);
        AppDriver.WaitUntil(() => HasCheck("Row_1_7"), AppDriver.DefaultTimeout, () => "Dave shows no check.");
        Press(VirtualKeyShort.KEY_J);
        AppDriver.WaitUntil(() => FocusedId() == "Row_1_6", AppDriver.DefaultTimeout, () => $"J moved the focus to '{FocusedId()}'.");
        Press(VirtualKeyShort.KEY_X);
        AppDriver.WaitUntil(() => HasCheck("Row_1_6"), AppDriver.DefaultTimeout, () => "Carol shows no check.");

        Press(VirtualKeyShort.DELETE);
        App.WaitForGone("Row_1_7");
        App.WaitForGone("Row_1_6");
        Assert.AreEqual("Moved to trash (2 conversations)", App.WaitForText("UndoToast"));
        Assert.IsNotNull(App.TryFind("Row_1_8"), "Delete took Erin too.");

        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        App.Find("Row_1_7");
        App.Find("Row_1_6");
    }

    /// <summary>
    /// With no list row focused, such as after a click on the empty reader, Down selects the first row and gives
    /// it the focus, without a ring.
    /// </summary>
    [TestMethod]
    public void ArrowDownWithNothingFocused()
    {
        string first = ThreadRows()[0];
        ClickEmptyReader();
        Press(VirtualKeyShort.DOWN);
        WaitSelected(first);
        AppDriver.WaitUntil(() => App.FocusStatus().StartsWith($"focus:{first}:", StringComparison.Ordinal) && !App.FocusStatus().EndsWith(":Keyboard", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"The focus status is '{App.FocusStatus()}', not focus without a ring on {first}.");
    }

    /// <summary>
    /// In the split view, Down after a click on the reader text (the subject) opens the next row.
    /// </summary>
    [TestMethod]
    public void ArrowKeysFromReader()
    {
        List<string> rows = ThreadRows();
        ClickAt(App.Find(rows[1]).BoundingRectangle, 0.5);
        App.Find("ReaderMessage_" + rows[1][(rows[1].LastIndexOf('_') + 1)..]);
        Rectangle text = Rectangle.Empty;
        AppDriver.WaitUntil(() => !(text = App.Find("ReaderSubject").BoundingRectangle).IsEmpty, AppDriver.DefaultTimeout,
            () => $"The subject has no bounds. Header {App.TryFind("ReaderHeader")?.BoundingRectangle}, reader {App.TryFind("ReaderScroller")?.BoundingRectangle}.");
        App.Click(new Point(text.X + 8, text.Y + (text.Height / 2)));

        Press(VirtualKeyShort.DOWN);
        WaitSelected(rows[2]);
        App.Find("ReaderMessage_" + rows[2][(rows[2].LastIndexOf('_') + 1)..]);
    }

    /// <summary>
    /// When a list row has the focus, the list keeps the arrow keys: one Down moves one row.
    /// </summary>
    [TestMethod]
    public void ArrowKeysOnRowStepOnce()
    {
        List<string> rows = ThreadRows();
        ClickEmptyReader();
        Press(VirtualKeyShort.DOWN);
        WaitSelected(rows[0]);
        Press(VirtualKeyShort.DOWN);
        WaitSelected(rows[1]);
        AppDriver.WaitUntil(() => FocusedId() == rows[1], AppDriver.DefaultTimeout, () => $"The focus is on '{FocusedId()}'.");

        Press(VirtualKeyShort.DOWN);
        WaitSelected(rows[2]);
        AppDriver.AssertHolds(() => App.Find(rows[2]).Patterns.SelectionItem.Pattern.IsSelected.Value, TimeSpan.FromMilliseconds(400), () => $"One Down moved past {rows[2]}.");
    }

    /// <summary>
    /// Down in the search box and in the compose body does not move the list selection.
    /// </summary>
    [TestMethod]
    public void ArrowKeysIgnoredWhileTyping()
    {
        FocusRow("Row_1_7");
        AutomationElement edit = App.Find("Main.Search").FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit))!;
        edit.Focus();
        Press(VirtualKeyShort.DOWN);
        AppDriver.AssertHolds(() => App.Find("Row_1_7").Patterns.SelectionItem.Pattern.IsSelected.Value, TimeSpan.FromMilliseconds(400), () => "Down in the search box moved the selection.");
        Press(VirtualKeyShort.ESCAPE);

        FocusRow("Row_1_7");
        Press(VirtualKeyShort.KEY_C);
        AutomationElement compose = App.Find("ComposeBody");
        compose.Focus();
        Press(VirtualKeyShort.DOWN);
        AppDriver.AssertHolds(() => App.Find("Row_1_7").Patterns.SelectionItem.Pattern.IsSelected.Value, TimeSpan.FromMilliseconds(400), () => "Down in compose moved the selection.");
    }

    /// <summary>
    /// The key column of the shortcut list fits its widest keys: the Backspace cap of "Alt+Left or Backspace" ends
    /// inside the column.
    /// </summary>
    [TestMethod]
    public void HelpKeyColumnFitsKeys()
    {
        FocusRow("Row_1_6");
        Chord(VirtualKeyShort.SHIFT, VirtualKeyShort.OEM_2);
        AutomationElement help = App.Find("ShortcutHelp");
        AutomationElement keys = help.FindFirstDescendant(cf => cf.ByName("Alt+Left or Backspace"))!;
        Assert.IsNotNull(keys, "The list has no 'Alt+Left or Backspace'.");
        // The cell clips to its column, so its own bounds never run past. The furthest cap content plus the cap's 8 DIP
        // padding must end at the column end: the description's left minus the 24 DIP column spacing.
        double scale   = App.Find("Minimize").BoundingRectangle.Width / 46.0;
        int right      = keys.FindAllDescendants().Where(element => !element.BoundingRectangle.IsEmpty).Max(element => element.BoundingRectangle.Right);
        Rectangle text = Description(keys).BoundingRectangle;
        Assert.IsTrue(right + (8 * scale) <= text.Left - (24 * scale) + 1, $"The caps end at {right} px plus the 8 DIP ({8 * scale} px) padding, past the key column, which ends 24 DIPs ({24 * scale} px) before the description at {text.Left} px.");
        Press(VirtualKeyShort.ESCAPE);
    }

    /// <summary>
    /// The command bar runs Enter on key up after a new key down: an Enter held down from before the bar opened runs
    /// nothing, as its repeats are no new press.
    /// </summary>
    [TestMethod]
    public void EnterRunsOnKeyUpOnly()
    {
        FocusRow("Row_1_7");
        App.Press(VirtualKeyShort.RETURN);
        try
        {
            Chord(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_K);
            App.Find("CommandBar");
            AppDriver.WaitUntil(() => FocusedId() == "CommandBar.Input", AppDriver.DefaultTimeout, () => "The input has no focus.");
            App.Type("pin");
            App.Find("Command_Pin");

            // A second key-down without a key-up is a repeat of the held key.
            App.Press(VirtualKeyShort.RETURN);
        }
        finally
        {
            AppDriver.Release(VirtualKeyShort.RETURN);
        }

        AppDriver.AssertHolds(() => App.TryFind("CommandBar") is not null, TimeSpan.FromMilliseconds(500), () => "The held Enter ran a command.");
        Assert.IsNull(App.TryFind("UndoToast"), "The held Enter pinned the conversation.");
    }

    /// <summary>
    /// The shortcut list names the Delete key.
    /// </summary>
    [TestMethod]
    public void HelpListsDeleteKey()
    {
        FocusRow("Row_1_6");
        Chord(VirtualKeyShort.SHIFT, VirtualKeyShort.OEM_2);
        AutomationElement help = App.Find("ShortcutHelp");
        AutomationElement keys = help.FindFirstDescendant(cf => cf.ByName("Delete or #"))!;
        Assert.IsNotNull(keys, "The list has no 'Delete or #'.");
        CollectionAssert.AreEqual(DeleteCaps, keys.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(text => text.Name).ToArray(),
            "'Delete or #' is not one cap per key with 'or' between.");
        Assert.AreEqual("Delete", Description(keys).Name, "The 'Delete or #' row does not say 'Delete'.");
        Assert.IsNull(help.FindFirstDescendant(cf => cf.ByName("Trash")), "The list still says 'Trash'.");
        Press(VirtualKeyShort.ESCAPE);

        // The screenshots of the report: the shortcut list and the row menu, in the light and the dark theme, only when
        // a report asks for them.
        if (Environment.GetEnvironmentVariable("MAIL_SCREENSHOT_DIR") is not { Length: > 0 })
        {
            return;
        }

        foreach (string theme in (string[])["light", "dark"])
        {
            App.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _app = AppDriver.Start(true, null, "--theme", theme);
            App.Find("Row_1_6");
            App.ResizeWindow(1280, 820);
            FocusRow("Row_1_6");
            Chord(VirtualKeyShort.SHIFT, VirtualKeyShort.OEM_2);
            App.Find("ShortcutHelp");
            App.Screenshot($"ShortcutTests-help-{theme}.png");
            Press(VirtualKeyShort.ESCAPE);
            App.WaitForGone("ShortcutHelp");

            Rectangle row = App.Find("Row_2_1").BoundingRectangle;
            Mouse.RightClick(new Point(row.X + (row.Width / 2), row.Y + (row.Height / 2)));
            App.Find("MenuTrash");
            App.Screenshot($"ShortcutTests-menu-{theme}.png");
            Press(VirtualKeyShort.ESCAPE);
        }
    }

    // The description of a help row: the last text of the list item that holds its keys.
    /// <summary>
    /// In the split view J never stops on a bundle row, and Left and Right do not change the thread.
    /// </summary>
    [TestMethod]
    public void JSkipsBundleRowsAndArrowsDoNothingInSplit()
    {
        List<string> rows = [.. App.Find("SmartInboxList").FindAllDescendants()
            .Select(element => element.Properties.AutomationId.ValueOrDefault ?? "")
            .Where(id => id.StartsWith("Row_", StringComparison.Ordinal) || id.StartsWith("Bundle_", StringComparison.Ordinal))
            .Distinct()];
        int bundle = rows.FindIndex(id => id.StartsWith("Bundle_", StringComparison.Ordinal));
        Assert.IsTrue(bundle > 0, "The seed has no bundle row under a thread row.");
        string next = rows.Skip(bundle + 1).First(id => id.StartsWith("Row_", StringComparison.Ordinal));
        FocusRow(rows[bundle - 1]);
        WaitSelected(rows[bundle - 1]);

        Press(VirtualKeyShort.KEY_J);
        WaitSelected(next);

        App.Find("TopBar.Done").Focus();
        Press(VirtualKeyShort.RIGHT);
        AppDriver.AssertHolds(() => App.TryFind("Page.Thread") is null && App.TryFind(next)?.Patterns.SelectionItem.Pattern.IsSelected.Value == true, TimeSpan.FromMilliseconds(500), () => "Right opened a thread page in the split view or moved the selection.");
    }

    /// <summary>
    /// Right in the search box moves the caret and leaves the thread alone.
    /// </summary>
    [TestMethod]
    public void ArrowsIgnoredWhileTyping()
    {
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        App.Find("Row_1_7").Focus();
        Press(VirtualKeyShort.RETURN);
        App.Find("Page.Thread");
        App.Find("Main.Search").Focus();
        Press(VirtualKeyShort.RIGHT);
        AppDriver.AssertHolds(() => App.TryFind("ReaderMessage_7") is not null, TimeSpan.FromMilliseconds(500), () => "Right in the search box changed the thread.");
    }

    private static AutomationElement Description(AutomationElement keys)
    {
        AutomationElement item = keys.Parent;
        while (item.ControlType != ControlType.ListItem)
        {
            item = item.Parent;
        }

        return item.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Last();
    }

    // The thread rows of the list from top to bottom, without bundle rows.
    private List<string> ThreadRows() =>
        [.. App.Find("SmartInboxList").FindAllDescendants()
            .Select(element => element.Properties.AutomationId.ValueOrDefault ?? "")
            .Where(id => id.StartsWith("Row_", StringComparison.Ordinal))];

    // Clicks the empty reader of the split view with the real mouse, under its "Select a conversation" text.
    private void ClickEmptyReader()
    {
        Rectangle reader = App.Find("Main.ReaderColumn").BoundingRectangle;
        App.Click(new Point(reader.X + (reader.Width / 2), reader.Bottom - 60));
    }

    // Clicks a point of a box with the real mouse: the middle in X, a part of the height in Y.
    private void ClickAt(Rectangle box, double y)
    {
        App.Click(new Point(box.X + (box.Width / 2), box.Y + (int)(box.Height * y)));
    }

    // E, # and J as keys.
    private void TypeTrap()
    {
        Press(VirtualKeyShort.KEY_E);
        Chord(VirtualKeyShort.SHIFT, VirtualKeyShort.KEY_3);
        Press(VirtualKeyShort.KEY_J);
    }

    // The span is the time an action would need to show its toast.
    private void AssertNoAction() =>
        AppDriver.AssertHolds(() => App.TryFind("UndoToast") is null, TimeSpan.FromMilliseconds(600), () => "A key ran an action.");

    private void GoTo(VirtualKeyShort key, string title)
    {
        Press(VirtualKeyShort.KEY_G);
        Press(key);
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == title, AppDriver.DefaultTimeout,
            () => $"The title is '{App.TryFind("TopBar.Title")?.Name}', not '{title}'.");
    }

    // Esc in the dock closes an unchanged draft at once.
    private void CloseDock()
    {
        App.Find("ComposeBody").Focus();
        Press(VirtualKeyShort.ESCAPE);
        AppDriver.WaitUntil(() => App.TryFind("ComposeDock") is null || App.TryFind("DiscardDialog") is not null, AppDriver.DefaultTimeout, () => "Esc did not close the dock.");
        if (App.TryFind("DiscardDialog") is { } dialog)
        {
            dialog.FindFirstDescendant(cf => cf.ByName("Discard").And(cf.ByControlType(ControlType.Button)))!.AsButton().Invoke();
        }

        App.WaitForGone("ComposeDock");
    }

    /// <summary>
    /// Ctrl+C in the search box stays with the box, also while the reader has a selection: the mail copies
    /// nothing. The box is empty, so its own copy does not touch the clipboard.
    /// </summary>
    [TestMethod]
    public void CtrlCIgnoredWhileTyping()
    {
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.Find("Row_1_3").Patterns.SelectionItem.Pattern.Select();
        AppDriver.WaitUntil(() => (App.TryFind("MailCanvas_3")?.Properties.ItemStatus.ValueOrDefault ?? "").Contains(";colors:", StringComparison.Ordinal),
            AppDriver.DefaultTimeout, () => "The mail of Bob is not drawn.");
        App.WaitForSteadyBounds("MailScroll_3");
        App.EnsureForeground();
        Rectangle mail = App.Find("MailScroll_3").BoundingRectangle;
        Mouse.DoubleClick(new Point(mail.Left + (int)(20 * scale), mail.Top + (int)(86 * scale)));
        AppDriver.WaitUntil(() => App.TryFind("Selection_3")?.Properties.ItemStatus.ValueOrDefault is "rects:1", AppDriver.DefaultTimeout,
            () => "The double-click selected no word.");

        AutomationElement edit = App.Find("Main.Search").FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit))!;
        edit.Focus();
        AppDriver.WaitUntil(() => edit.Properties.HasKeyboardFocus.Value, AppDriver.DefaultTimeout, () => "The search box has no focus.");
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
        AppDriver.AssertHolds(() => !File.Exists(Path.Combine(App.DataDir, "copied-text.txt")), TimeSpan.FromSeconds(1), () => "Ctrl+C in the search box copied the mail.");

        // The same key with the focus out of the box copies the word.
        Rectangle row = App.Find("Row_1_3").BoundingRectangle;
        App.Click(new Point(row.X + (row.Width / 2), row.Y + (row.Height / 2)));
        AppDriver.WaitUntil(() => App.FocusStatus().StartsWith("focus:Row_1_3:", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"The click did not focus the row: '{App.FocusStatus()}'.");
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
        string file = Path.Combine(App.DataDir, "copied-text.txt");
        AppDriver.WaitUntil(() => File.Exists(file), AppDriver.DefaultTimeout, () => "Ctrl+C with a selection in the reader copied nothing.");
        Assert.AreEqual("Design", File.ReadAllText(file));
    }

    // Selects a row and puts the keyboard focus on it.
    private void FocusRow(string rowId)
    {
        AutomationElement row = App.Find(rowId);
        row.Patterns.ScrollItem.Pattern.ScrollIntoView();
        row.Patterns.SelectionItem.Pattern.Select();
        row.Focus();
        AppDriver.WaitUntil(() => FocusedId() == rowId, AppDriver.DefaultTimeout, () => $"The focus is on '{FocusedId()}', not {rowId}.");
    }

    private void WaitSelected(string rowId) =>
        AppDriver.WaitUntil(() => App.TryFind(rowId)?.Patterns.SelectionItem.Pattern.IsSelected.Value == true, AppDriver.DefaultTimeout,
            () => $"{rowId} is not selected.");

    // The reader marks the current message of the thread.
    private void WaitCurrent(string messageId) =>
        AppDriver.WaitUntil(() => App.TryFind(messageId)?.Properties.ItemStatus.ValueOrDefault == "Current message", AppDriver.DefaultTimeout,
            () => $"{messageId} is not the current message. The statuses are " +
                string.Join(", ", CarolMessages.Select(id => $"{id}: '{App.TryFind($"ReaderMessage_{id}")?.Properties.ItemStatus.ValueOrDefault}'")) +
                $", the focus is on '{FocusedId()}'.");

    // The list shows its native check boxes (multiple selection), and the row is selected.
    private bool HasCheck(string rowId) =>
        App.Find("SmartInboxList").Patterns.Selection.Pattern.CanSelectMultiple.Value && App.TryFind(rowId)?.Patterns.SelectionItem.Pattern.IsSelected.Value == true;

    private string FocusedId() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault ?? "";

    private void Press(VirtualKeyShort key) => App.Type(key);

    // Waits until the thread page shows the thread of a row, or until no thread page shows for null. The reader
    // marks the newest message of the thread as current.
    private void WaitPage(string? rowId)
    {
        if (rowId is null)
        {
            App.WaitForGone("Page.Thread");
            App.Find("SmartInboxList");
            return;
        }

        string id = "ReaderMessage_" + rowId[(rowId.LastIndexOf('_') + 1)..];
        AppDriver.WaitUntil(() => App.TryFind("Page.Thread") is not null && App.TryFind(id) is not null, AppDriver.DefaultTimeout,
            () => $"No thread page of {rowId}.");
    }

    private void Chord(params VirtualKeyShort[] keys) => App.TypeSimultaneously(keys);
}
