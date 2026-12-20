using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The command bar (Ctrl+K), driven in the real app on the seeded mailbox.
/// </summary>
/// <remarks>
/// Each command row has the AutomationId <c>Command_&lt;name&gt;</c> and the title as its Name. The seed has the user
/// labels "Blocked" and "Work/Clients". People holds 2_1 Ivy, 1_8 Erin, 1_7 Dave and 1_6 Carol.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class CommandBarTests
{
    private static readonly string[] GoToSmartCaps = ["G", "then", "I"];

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

        // The keys need the window in front. The search box takes the focus, and Ctrl+K works from it.
        App.Find("Main.Search").FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit))!.Focus();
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
    /// Ctrl+K opens the bar with the focus in its input. Esc closes it. MenuIs640WideAndCentered checks the place.
    /// </summary>
    [TestMethod]
    public void CtrlKOpensCommandBar()
    {
        // Ctrl+K also works from a text box.
        App.Find("Main.Search").FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit))!.Focus();
        Open();

        Assert.AreEqual("CommandBar.Input", App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault, "The input has no focus.");
        App.Find("Command_Compose");

        Press(VirtualKeyShort.ESCAPE);
        App.WaitForGone("CommandBar");
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.ControlType == ControlType.Edit, TimeSpan.FromSeconds(2),
            () => $"Esc did not give the focus back to the search box: {App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault} {App.Automation.FocusedElement()?.Name}.");
    }

    /// <summary>
    /// Ctrl+K and Esc give the focus back to the row without a ring.
    /// </summary>
    [TestMethod]
    public void CommandBarReturnLeavesNoRing()
    {
        App.EnsureForeground();
        Rectangle row = App.Find("Row_1_3").BoundingRectangle;
        App.Click(new Point(row.X + (row.Width / 2), row.Y + (row.Height / 2)));
        App.WaitForText("ReaderSubject");
        Open();
        Press(VirtualKeyShort.ESCAPE);
        App.WaitForGone("CommandBar");
        string status = "";
        AppDriver.WaitUntil(() => (status = App.FocusStatus()).StartsWith("focus:", StringComparison.Ordinal), AppDriver.DefaultTimeout, () => "No focus status.");
        AppDriver.AssertHolds(() => !(status = App.FocusStatus()).EndsWith(":Keyboard", StringComparison.Ordinal), TimeSpan.FromSeconds(1),
            () => $"After Esc the focus has the Keyboard state: '{status}'.");
    }

    /// <summary>
    /// A search matches the name in any case, then the aliases: "star" lists Pin, "archive" lists Done. Commands of a
    /// thread show only while a conversation is selected.
    /// </summary>
    [TestMethod]
    public void ContainsMatchAndAliases()
    {
        App.Navigate("NavDone");
        App.WaitForGone("Row_1_6");
        Open();
        Type("pin");
        App.Find("Command_GoTo_pinned");
        Assert.IsNull(App.TryFind("Command_Pin"), "Pin shows with no conversation.");
        Press(VirtualKeyShort.ESCAPE);

        App.Navigate("NavSmart");
        SelectRow("Row_1_6");
        Open();
        Type("STAR");
        Assert.AreEqual("Pin", App.Find("Command_Pin").Name);

        SetInput("archive");
        App.Find("Command_Done");
        SetInput("delete");
        App.Find("Command_Trash");
        SetInput("go to");
        App.Find("Command_GoTo_done");
        App.Find("Command_GoTo_label:Work/Clients");
        Assert.IsNull(App.TryFind("Command_Pin"), "Pin matches 'go to'.");

        // Name matches come before alias matches.
        SetInput("done");
        AppDriver.WaitUntil(() => Rows().FirstOrDefault() == "Command_Done", AppDriver.DefaultTimeout, () => $"The rows are {string.Join(", ", Rows())}.");

        SetInput("zzzz");
        Assert.AreEqual("No commands match.", App.WaitForText("CommandBar.Message"));
    }

    /// <summary>
    /// Expand all emails and Collapse all emails show only while a conversation of two or more messages is open,
    /// match their aliases, and come after Open conversation and Back to the list.
    /// </summary>
    [TestMethod]
    public void ExpandAndCollapseAllNeedTwoMessages()
    {
        SelectRow("Row_1_3");
        Open();
        SetInput("all emails");
        App.Find("CommandBar.Message");
        Assert.IsNull(App.TryFind("Command_ExpandAll"), "Expand all shows for one message.");
        Assert.IsNull(App.TryFind("Command_CollapseAll"), "Collapse all shows for one message.");
        CloseBar();

        SelectRow("Row_1_6");
        App.Find("MailText_6");
        Open();
        SetInput("open all");
        Assert.AreEqual("Expand all emails", App.Find("Command_ExpandAll").Name);
        SetInput("minimize");
        Assert.AreEqual("Collapse all emails", App.Find("Command_CollapseAll").Name);

        // The older command comes first: "expand" is Open conversation, "collapse" is Back to the list.
        foreach ((string word, string first, string second) in (ValueTuple<string, string, string>[])[("expand", "Command_Open", "Command_ExpandAll"), ("collapse", "Command_Back", "Command_CollapseAll")])
        {
            SetInput(word);
            App.Find(second);
            List<string> rows = Rows();
            Assert.IsTrue(rows.IndexOf(first) >= 0 && rows.IndexOf(first) < rows.IndexOf(second), $"'{word}' lists {string.Join(", ", rows)}.");
        }
    }

    /// <summary>
    /// With an empty box, a command that ran more often comes first in its section, also after a restart: Go to Sent
    /// leads Go to after two runs.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task UsageBreaksTies()
    {
        Open();
        Assert.AreNotEqual("Command_GoTo_sent", FirstOf("go-to"));
        CloseBar();

        for (int i = 0; i < 2; i++)
        {
            Open();
            Type("sent");
            WaitSelected("Command_GoTo_sent");
            Press(VirtualKeyShort.RETURN);
            int run = i + 1;
            AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == "Sent", AppDriver.DefaultTimeout,
                () => $"Go to Sent did not run {run}: the title is '{App.TryFind("TopBar.Title")?.Name}', the bar {(App.TryFind("CommandBar") is null ? "closed" : $"open on {Selected()} with '{App.TryFind("CommandBar.Input")?.AsTextBox().Text}'")}.");
            App.WaitForGone("CommandBar");
            App.Navigate("NavSmart");
            App.Find("Row_1_6");
        }

        Open();
        AppDriver.WaitUntil(() => FirstOf("go-to") == "Command_GoTo_sent", AppDriver.DefaultTimeout, () => $"The rows are {string.Join(", ", AllRows())}.");
        Press(VirtualKeyShort.ESCAPE);

        _app = await App.RestartAsync();
        App.Find("Row_1_6");
        App.Find("Main.Search").FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit))!.Focus();
        Open();
        AppDriver.WaitUntil(() => FirstOf("go-to") == "Command_GoTo_sent", AppDriver.DefaultTimeout, () => $"After the restart the rows are {string.Join(", ", AllRows())}.");
    }

    /// <summary>
    /// Snooze opens a picker with the presets. A typed date shows its time, and Enter snoozes the conversation. A text
    /// that is no date shows a message and does nothing.
    /// </summary>
    [TestMethod]
    public void SnoozePickerAcceptsTypedDate()
    {
        SelectRow("Row_1_7");
        Open();
        Type("snooze");
        WaitSelected("Command_Snooze");
        Press(VirtualKeyShort.RETURN);
        App.Find("Command_SnoozeTomorrow");
        App.Find("Command_SnoozeWeekend");
        App.Find("Command_SnoozeNextWeek");

        Type("tomorrow 9am");
        AutomationElement typed = App.Find("Command_SnoozeAt");
        StringAssert.StartsWith(typed.Name, "Snooze until ");
        StringAssert.Contains(typed.Name, DateTime.Today.AddDays(1).ToString("MMM d", System.Globalization.CultureInfo.CurrentCulture));

        SetInput("someday maybe");
        Assert.AreEqual("Can't read that date. Try “tomorrow 9am” or “in 2 hours”.", App.WaitForText("CommandBar.Message"));
        Assert.IsNull(App.TryFind("Command_SnoozeAt"), "A bad date still offers a snooze.");
        Press(VirtualKeyShort.RETURN);
        AppDriver.AssertHolds(() => App.TryFind("Row_1_7") is not null, TimeSpan.FromMilliseconds(500), () => "Enter on a bad date snoozed.");

        SetInput("2020-01-01 8:00");
        Assert.AreEqual("That time has passed.", App.WaitForText("CommandBar.Message"));

        SetInput("in 2 hours");
        App.Find("Command_SnoozeAt");
        Press(VirtualKeyShort.RETURN);
        App.WaitForGone("Row_1_7");
        App.Find("UndoToast", "Snoozed");
        App.WaitForGone("CommandBar");
        App.Navigate("NavSnoozed");
        App.Find("Row_1_7");
    }

    /// <summary>
    /// Move to opens a picker with the labels. Enter on a label takes the conversation out of the inbox and into the
    /// label, with an undo toast.
    /// </summary>
    [TestMethod]
    public void MoveToLabelPicker()
    {
        SelectRow("Row_1_7");
        Open();
        Type("move");
        Press(VirtualKeyShort.RETURN);
        App.Find("Command_Label_Blocked");
        App.Find("Command_Label_Work/Clients");

        Type("clie");
        AppDriver.WaitUntil(() => Rows().SequenceEqual(["Command_Label_Work/Clients"]), AppDriver.DefaultTimeout, () => $"The rows are {string.Join(", ", Rows())}.");
        Press(VirtualKeyShort.RETURN);

        App.WaitForGone("Row_1_7");
        App.Find("UndoToast", "Moved to Work/Clients");
        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        App.Find("Row_1_7");

        // The second move stays, and the label view lists the conversation.
        SelectRow("Row_1_7");
        Open();
        Type("move");
        Press(VirtualKeyShort.RETURN);
        App.Find("Command_Label_Work/Clients").Patterns.SelectionItem.Pattern.Select();
        Press(VirtualKeyShort.RETURN);
        App.WaitForGone("Row_1_7");
        App.Navigate("NavLabel_Work/Clients");
        App.Find("Row_1_7");
        App.Find("Row_1_14");
    }

    /// <summary>
    /// With rows of two accounts selected, Move to lists only the labels that both accounts have: Work/Clients, not
    /// Blocked, which only the first account has.
    /// </summary>
    [TestMethod]
    public void MoveToListsCommonLabels()
    {
        SelectRow("Row_2_1");
        App.Type(VirtualKeyShort.KEY_X);
        WaitForChecked(1);
        App.Type(VirtualKeyShort.KEY_J);
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault is { } id && id.StartsWith("Row_", StringComparison.Ordinal) && id != "Row_2_1",
            AppDriver.DefaultTimeout, () => "J did not move the focus on from Row_2_1.");
        App.Type(VirtualKeyShort.KEY_X);
        WaitForChecked(2);
        Open();
        Type("move");
        Press(VirtualKeyShort.RETURN);
        AppDriver.WaitUntil(() => Rows().SequenceEqual(["Command_Label_Work/Clients"]), AppDriver.DefaultTimeout, () => $"The rows are {string.Join(", ", Rows())}.");
        Assert.IsNull(App.TryFind("Command_Label_Blocked"), "A label of one account shows.");
    }

    /// <summary>
    /// The dock covers only a corner of the island, so in list mode the bar keeps the thread commands of the selected
    /// row while compose is open.
    /// </summary>
    [TestMethod]
    public void ComposeDockKeepsThreadCommands()
    {
        SelectRow("Row_1_7");
        RunToggleView();
        Press(VirtualKeyShort.KEY_C);
        App.Find("ComposeDock");
        Open();
        Type("pin");
        App.Find("Command_GoTo_pinned");
        App.Find("Command_Pin");
    }

    /// <summary>
    /// Toggle view from the command bar keeps the open conversation on screen, from split to list (as a thread page)
    /// and back, and the dock keeps its draft.
    /// </summary>
    [TestMethod]
    public void ToggleViewKeepsDraft()
    {
        SelectRow("Row_1_7");
        App.Find("ReaderReply").AsButton().Invoke();
        App.SetBodyText("Draft");

        RunToggleView();
        App.WaitForGone("Main.ReaderColumn");
        App.Find("Page.Thread");
        AssertDraftShows();

        RunToggleView();
        App.Find("Main.ReaderColumn");
        AssertDraftShows();
    }

    private void RunToggleView()
    {
        Open();
        Type("toggle view");
        App.Find("Command_ToggleView");
        Press(VirtualKeyShort.RETURN);
        App.WaitForGone("CommandBar");
    }

    // Waits until the draft is on screen in the island, then checks its text.
    private void AssertDraftShows()
    {
        AppDriver.WaitUntil(() => App.TryFind("ComposeBody") is { } body && !body.BoundingRectangle.IsEmpty
                && App.Find("Main.Island").BoundingRectangle.Contains(body.BoundingRectangle.Location),
            AppDriver.DefaultTimeout, () => "The draft is not on screen in the island.");
        Assert.AreEqual("Draft", App.BodyText());
    }

    /// <summary>
    /// Enter runs a command without typing into the control that gets the focus back: a draft keeps its text.
    /// </summary>
    [TestMethod]
    public void EnterDoesNotTypeIntoTheFocus()
    {
        SelectRow("Row_1_7");
        App.Find("ReaderReply").AsButton().Invoke();
        AutomationElement body = App.Find("ComposeBody");
        AppDriver.SetBodyText(body, "Draft");
        body.Focus();
        App.Type(VirtualKeyShort.END);
        for (int i = 0; i < 3; i++)
        {
            Open();
            Type("pin");
            WaitSelected("Command_Pin");
            Press(VirtualKeyShort.RETURN);
            App.WaitForGone("CommandBar");
            AppDriver.AssertHolds(() => App.BodyText().TrimEnd(' ') == "Draft", TimeSpan.FromMilliseconds(500), () => $"Run {i + 1} typed into the draft: '{App.BodyText()}'.");
        }
    }

    /// <summary>
    /// The bar is 640 wide and centered on the window, with Leaf Calendar's top: a full bar (513 DIPs) centered in the
    /// window, at least 8 from the top.
    /// </summary>
    [TestMethod]
    public void MenuIs640WideAndCentered()
    {
        App.ResizeWindow(1280, 820);
        App.WaitForSteadyBounds("Main.Root");
        SelectRow("Row_1_7");
        Open();
        App.WaitForSteadyBounds("CommandBar.Input");

        // Read per-monitor DPI aware. UI Automation gives the bar itself too low in its popup, so its top comes from the
        // box, 12 under the top of the bar.
        (Rectangle bar, Rectangle input, Rectangle root) = Aware(() =>
            (App.Find("CommandBar").BoundingRectangle, App.Find("CommandBar.Input").BoundingRectangle, App.Find("Main.Root").BoundingRectangle));
        double scale  = GetDpiForWindow(App.WindowHandle) / 96.0;
        double top    = Math.Max(8, ((root.Height / scale) - 513) / 2);
        double barTop = ((input.Top - root.Top) / scale) - 12;
        Assert.IsTrue(Math.Abs((bar.Width / scale) - 640) <= 1, $"The bar is {bar.Width / scale} DIPs wide.");
        Assert.IsTrue(Math.Abs(bar.Left + (bar.Width / 2.0) - (root.Left + (root.Width / 2.0))) <= 2 * scale, $"The bar {bar} is not centered on the window {root}.");
        Assert.IsTrue(Math.Abs(barTop - top) <= 4, $"The bar top is {barTop} DIPs, not {top}.");
        Press(VirtualKeyShort.ESCAPE);
    }

    /// <summary>
    /// Takes the screenshots of the report, only when MAIL_SCREENSHOT_DIR names a folder: the bar in the light and the
    /// dark theme, the empty state and the Snooze picker.
    /// </summary>
    [TestMethod]
    public void CaptureTask6Screenshots()
    {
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
            SelectRow("Row_1_7");
            Open();
            App.Screenshot($"CommandBarTests-menu-{theme}.png");
            if (theme == "light")
            {
                Type("zzz");
                App.Find("Command_SearchMail");
                App.Screenshot("CommandBarTests-empty.png");
                SetInput("snooze");
                WaitSelected("Command_Snooze");
                Press(VirtualKeyShort.RETURN);
                App.Find("CommandBar.ModeChip");
                App.Screenshot("CommandBarTests-snooze-mode.png");
            }

            Press(VirtualKeyShort.ESCAPE);
        }
    }

    /// <summary>
    /// The dim covers the whole window, title bar included, while the bar is open, and is gone at once after Esc.
    /// </summary>
    [TestMethod]
    public void BackdropDimsWholeWindow()
    {
        Open();
        double scale   = Scale();
        Rectangle dim  = App.Find("CommandBar.Dim").BoundingRectangle;
        Rectangle root = App.Find("Main.Root").BoundingRectangle;
        foreach ((int a, int b) in new[] { (dim.Left, root.Left), (dim.Top, root.Top), (dim.Right, root.Right), (dim.Bottom, root.Bottom) })
        {
            Assert.IsTrue(Math.Abs(a - b) <= scale + 1, $"The dim {dim} does not cover the window {root}.");
        }

        Press(VirtualKeyShort.ESCAPE);
        App.WaitForGone("CommandBar");
        Assert.IsNull(App.TryFind("CommandBar.Dim"), "The dim stayed after Esc.");
    }

    /// <summary>
    /// The search row: a 16 px box with no border or focus line, its text starting where the row titles start.
    /// </summary>
    [TestMethod]
    public void SearchRowLooksLikeLeafCalendar()
    {
        Open();
        double scale             = Scale();
        AutomationElement input  = App.Find("CommandBar.Input");
        double size              = Convert.ToDouble(input.Patterns.Text.Pattern.DocumentRange.GetAttributeValue(App.Automation.TextAttributeLibrary.FontSize), System.Globalization.CultureInfo.InvariantCulture);
        Assert.IsTrue(Math.Abs(size - 16) < 0.1 || Math.Abs(size - 12) < 0.1, $"The box font is {size} (16 px is 12 pt).");

        // The bottom strip of the box, read in physical pixels inside the DPI-aware context of HasMark.
        Assert.IsFalse(AppDriver.HasMark(() =>
            {
                Rectangle box = input.BoundingRectangle;
                int line      = (int)(3 * GetDpiForWindow(App.WindowHandle) / 96.0);
                return new Rectangle(box.Left + (8 * line), box.Bottom - line, box.Width - (10 * line), line);
            }),
            "The box draws a border or a focus line.");

        Type("toggle");
        AutomationElement title = App.Find("Command_ToggleView").FindFirstDescendant(cf => cf.ByName("Toggle view"))!;
        Rectangle text          = input.Patterns.Text.Pattern.DocumentRange.GetBoundingRectangles()[0];
        Assert.IsTrue(Math.Abs(text.Left - title.BoundingRectangle.Left) <= 2 * scale, $"The typed text starts at {text.Left}, the row title at {title.BoundingRectangle.Left}.");
    }

    /// <summary>
    /// The sections go Conversation, Go to, General. Without a conversation there is no Conversation header.
    /// </summary>
    [TestMethod]
    public void SectionsInOrder()
    {
        SelectRow("Row_1_7");
        Open();
        List<string> all = AllRows();
        int conversation = all.IndexOf("CommandHeader_conversation");
        int goTo         = all.IndexOf("CommandHeader_go-to");
        int general      = all.IndexOf("CommandHeader_general");
        Assert.IsTrue(conversation == 0 && goTo > conversation && general > goTo, $"The rows are {string.Join(", ", all)}.");
        CloseBar();

        App.Navigate("NavDone");
        App.WaitForGone("Row_1_6");
        Open();
        all = AllRows();
        Assert.IsFalse(all.Contains("CommandHeader_conversation"), $"The rows are {string.Join(", ", all)}.");
        Assert.AreEqual("CommandHeader_go-to", all[0]);
    }

    /// <summary>
    /// Rows are 44 high. Down from the last row of a section lands on the first row of the next, never on a header.
    /// Up at the first row stays.
    /// </summary>
    [TestMethod]
    public void RowsAre44AndHeadersSkip()
    {
        SelectRow("Row_1_7");
        Open();
        double scale     = Scale();
        List<string> all = AllRows();
        foreach (string id in all.Skip(1).Take(4))
        {
            Assert.IsTrue(Math.Abs((App.Find(id).BoundingRectangle.Height / scale) - 44) <= 1, $"{id} is {App.Find(id).BoundingRectangle.Height / scale} DIPs high.");
        }

        int goTo = all.IndexOf("CommandHeader_go-to");
        Assert.AreEqual(all[1], Selected());
        for (int i = 1; i < goTo - 1; i++)
        {
            Press(VirtualKeyShort.DOWN);
        }

        Assert.AreEqual(all[goTo - 1], Selected());
        Press(VirtualKeyShort.DOWN);
        Assert.AreEqual(all[goTo + 1], Selected());
        Press(VirtualKeyShort.UP);
        Assert.AreEqual(all[goTo - 1], Selected());
        for (int i = 1; i < goTo; i++)
        {
            Press(VirtualKeyShort.UP);
        }

        Assert.AreEqual(all[1], Selected());
    }

    /// <summary>
    /// Each key of a shortcut has its own cap, with "then" as text between the keys of a sequence.
    /// </summary>
    [TestMethod]
    public void KeyCapsShowShortcut()
    {
        SelectRow("Row_1_7");
        Open();
        Assert.AreEqual("E", Texts("Command_Done").Last());
        CollectionAssert.AreEqual(GoToSmartCaps, Texts("Command_GoTo_smart").TakeLast(3).ToArray());
    }

    /// <summary>
    /// Leaf Calendar's word score: a title that starts with the word comes before a title word that starts with it,
    /// and that before a title that contains it or an alias. Nothing matched: the empty state and a mail search row.
    /// </summary>
    [TestMethod]
    public void TypedWordsScoreLikeLeafCalendar()
    {
        SelectRow("Row_1_7");
        Open();
        Type("mark");
        App.Find("Command_MarkRead");
        App.Find("Command_MarkUnread");
        List<string> rows = Rows();
        Assert.IsTrue(rows.IndexOf("Command_MarkRead") < rows.IndexOf("Command_Done") && rows.IndexOf("Command_MarkUnread") < rows.IndexOf("Command_Done"),
            $"The rows are {string.Join(", ", rows)}.");

        // "re": Reply starts with it (3), "Mark as read" has a word that does (2), "Mark as unread" contains it (1).
        SetInput("re");
        AppDriver.WaitUntil(() => (rows = Rows()).Contains("Command_Reply"), AppDriver.DefaultTimeout, () => $"The rows are {string.Join(", ", rows)}.");
        Assert.IsTrue(rows.IndexOf("Command_Reply") >= 0 && rows.IndexOf("Command_Reply") < rows.IndexOf("Command_MarkRead") && rows.IndexOf("Command_MarkRead") < rows.IndexOf("Command_MarkUnread"),
            $"The rows are {string.Join(", ", rows)}.");

        SetInput("zzz");
        AppDriver.WaitUntil(() => AllRows().SequenceEqual(["Command_SearchMail"]), AppDriver.DefaultTimeout, () => $"The rows are {string.Join(", ", AllRows())}.");
        Assert.AreEqual("Search mail for \u201Czzz\u201D", App.Find("Command_SearchMail").Name);
        Assert.AreEqual("No commands match.", App.WaitForText("CommandBar.Message"));
    }

    /// <summary>
    /// Enter on the search row runs the search of the title bar with the typed text.
    /// </summary>
    [TestMethod]
    public void SearchRowRunsSearch()
    {
        Open();
        Type("zzz");
        App.Find("Command_SearchMail");
        Press(VirtualKeyShort.RETURN);
        App.WaitForGone("CommandBar");
        AutomationElement search = App.Find("Main.Search").FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit))!;
        AppDriver.WaitUntil(() => search.AsTextBox().Text == "zzz", AppDriver.DefaultTimeout, () => $"The search box has '{search.AsTextBox().Text}'.");
        AppDriver.WaitUntil(() => App.TryFind("TopBar.Title")?.Name == "Search", AppDriver.DefaultTimeout, () => $"The title is '{App.TryFind("TopBar.Title")?.Name}'.");
    }

    /// <summary>
    /// The footer names the kind of the selected row and what Enter does: Action and Run, Go to and Go.
    /// </summary>
    [TestMethod]
    public void FooterShowsKindAndVerb()
    {
        SelectRow("Row_1_7");
        Open();
        Assert.AreEqual("Command_Done", Selected());
        Assert.AreEqual("Action", App.Find("CommandBar.FooterKind").Name);
        Assert.AreEqual("Run", App.Find("CommandBar.FooterVerb").Name);

        Type("sent");
        AppDriver.WaitUntil(() => Selected() == "Command_GoTo_sent", AppDriver.DefaultTimeout, () => $"The selected row is {Selected()}.");
        Assert.AreEqual("Go to", App.Find("CommandBar.FooterKind").Name);
        Assert.AreEqual("Go", App.Find("CommandBar.FooterVerb").Name);
    }

    /// <summary>
    /// Snooze shows its picker in the bar with a mode chip and its own hint. A typed time comes first. Backspace on the
    /// empty box goes back to the commands.
    /// </summary>
    [TestMethod]
    public void SnoozePickerShowsModeChip()
    {
        SelectRow("Row_1_7");
        Open();
        Type("snooze");
        Press(VirtualKeyShort.RETURN);
        Assert.AreEqual("Snooze", App.Find("CommandBar.ModeChip").Name);
        Assert.AreEqual("Snooze until\u2026 such as \u201Cfri 9am\u201D", App.Find("CommandBar.Input").Properties.HelpText.ValueOrDefault);
        Assert.AreEqual("Snooze", App.Find("CommandBar.FooterKind").Name);

        Type("fri 9am");
        AppDriver.WaitUntil(() => Rows().FirstOrDefault() == "Command_SnoozeAt", AppDriver.DefaultTimeout, () => $"The rows are {string.Join(", ", Rows())}.");
        LeavePicker();
        App.Find("Command_Done");
    }

    /// <summary>
    /// Move to shows its picker in the bar with a mode chip and the labels. Backspace on the empty box goes back to the
    /// commands.
    /// </summary>
    [TestMethod]
    public void MoveToPickerShowsModeChip()
    {
        SelectRow("Row_1_7");
        Open();
        Type("move");
        Press(VirtualKeyShort.RETURN);
        Assert.AreEqual("Move to", App.Find("CommandBar.ModeChip").Name);
        Assert.AreEqual("Move to label", App.Find("CommandBar.Input").Properties.HelpText.ValueOrDefault);
        App.Find("Command_Label_Blocked");
        Assert.AreEqual("Label", App.Find("CommandBar.FooterKind").Name);
        Assert.AreEqual("Move", App.Find("CommandBar.FooterVerb").Name);

        Type("clie");
        AppDriver.WaitUntil(() => Rows().FirstOrDefault() == "Command_Label_Work/Clients", AppDriver.DefaultTimeout, () => $"The rows are {string.Join(", ", Rows())}.");
        LeavePicker();
        App.Find("Command_MoveTo");
    }

    /// <summary>
    /// The Undo row stays after its toast hides (Undo works any time in the session), and the selected row
    /// stays selected.
    /// </summary>
    [TestMethod]
    public void UndoCommandAfterToastHides()
    {
        SelectRow("Row_1_7");
        Press(VirtualKeyShort.KEY_E);
        App.Find("UndoToast");
        Open();
        App.Find("Command_Undo");
        Press(VirtualKeyShort.DOWN);
        Press(VirtualKeyShort.DOWN);
        string third = Selected();
        Assert.AreEqual(AllRows()[3], third);
        App.WaitForGone("UndoToast");
        AppDriver.AssertHolds(() => App.TryFind("Command_Undo") is not null && Selected() == third, TimeSpan.FromMilliseconds(500),
            () => $"After the toast hid, Undo shows {App.TryFind("Command_Undo") is not null} and {Selected()} is selected, not {third}.");
    }

    /// <summary>
    /// The selected row stays selected when a row comes while the bar is open: the Undo row comes with a slow toast.
    /// </summary>
    [TestMethod]
    public void SelectionKeptWhenRowComes()
    {
        // The toast comes 3 s after E and goes when the 4.5 s undo window ends, so the Undo row shows for about 1.5 s.
        // A slow machine can let the toast come before the last row is selected; then the try starts again.
        for (int attempt = 1; ; attempt++)
        {
            App.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _app = AppDriver.Start(true, null, "--action-delay", "3000");
            App.Find("Row_1_6");
            SelectRow("Row_1_7");
            Press(VirtualKeyShort.KEY_E);
            Open();

            // "u" keeps the list short, so the last row is selected before the toast. The last row, Keyboard
            // shortcuts (its "u" is inside a word), sits under the place of Undo (which starts with "u"), so Undo
            // moves it down one.
            Type("u");
            AppDriver.WaitUntil(() => App.TryFind("Command_Compose") is null, AppDriver.DefaultTimeout, () => "The rows did not filter.");
            int rows = AllRows().Count;
            for (int press = 0; press < rows && Selected() != "Command_Help"; press++)
            {
                Press(VirtualKeyShort.DOWN);
            }

            Assert.AreEqual("Command_Help", Selected());
            if (App.TryFind("Command_Undo") is null)
            {
                break;
            }

            Assert.IsTrue(attempt < 3, "The toast came before the last row was selected, 3 times.");
        }

        App.Find("Command_Undo");
        Assert.AreEqual("Command_Help", Selected());
    }

    /// <summary>
    /// After Esc the focus goes back with the state it had: no Keyboard state after a click, the Keyboard state after J.
    /// </summary>
    [TestMethod]
    public void FocusReturnsAfterRun()
    {
        App.EnsureForeground();
        App.Find("Row_1_6").Patterns.ScrollItem.Pattern.ScrollIntoView();
        Rectangle row = Rectangle.Empty;
        AppDriver.WaitUntil(() => !(row = App.Find("Row_1_6").BoundingRectangle).IsEmpty, AppDriver.DefaultTimeout, () => "Row_1_6 has no bounds.");
        row = App.WaitForSteadyBounds("Row_1_6");
        App.Click(new Point(row.X + (row.Width / 2), row.Y + (row.Height / 2)));
        AppDriver.WaitUntil(() => App.FocusStatus().StartsWith("focus:Row_1_6:", StringComparison.Ordinal), AppDriver.DefaultTimeout, () => $"The focus is {App.FocusStatus()}.");
        Open();
        Press(VirtualKeyShort.ESCAPE);
        App.WaitForGone("CommandBar");
        AppDriver.WaitUntil(() => App.FocusStatus().StartsWith("focus:Row_1_6:", StringComparison.Ordinal), AppDriver.DefaultTimeout, () => $"The focus is {App.FocusStatus()}.");
        AppDriver.AssertHolds(() => !App.FocusStatus().EndsWith(":Keyboard", StringComparison.Ordinal), TimeSpan.FromMilliseconds(300), () => $"The focus is {App.FocusStatus()} after a click.");

        // J leaves the focus on a row without a ring. Carol is the last row, so it stays on her.
        Press(VirtualKeyShort.KEY_J);
        string status = "";
        AppDriver.AssertHolds(() => (status = App.FocusStatus()).StartsWith("focus:Row_", StringComparison.Ordinal) && !status.EndsWith(":Keyboard", StringComparison.Ordinal),
            TimeSpan.FromMilliseconds(500), () => $"The focus is {status} after J.");
        Open();
        Press(VirtualKeyShort.ESCAPE);
        App.WaitForGone("CommandBar");
        AppDriver.WaitUntil(() => App.FocusStatus() == status, AppDriver.DefaultTimeout, () => $"The focus is {App.FocusStatus()} after Esc, not {status}.");

        // After J, a mouse click on the dim closes the bar: the row gets the focus back without a ring.
        Open();
        Rectangle dim = App.Find("CommandBar.Dim").BoundingRectangle;
        App.Click(new Point(dim.Left + 40, dim.Bottom - 40));
        App.WaitForGone("CommandBar");
        string rowId = status[..status.LastIndexOf(':')];
        AppDriver.WaitUntil(() => App.FocusStatus().StartsWith(rowId + ":", StringComparison.Ordinal), AppDriver.DefaultTimeout, () => $"The focus is {App.FocusStatus()} after the click, not on {rowId}.");
        AppDriver.AssertHolds(() => !App.FocusStatus().EndsWith(":Keyboard", StringComparison.Ordinal), TimeSpan.FromMilliseconds(300), () => $"The focus is {App.FocusStatus()} after a click on the dim.");
    }

    // Clears the box, then Backspace on the empty box leaves the picker: the chip goes and the commands come back.
    private void LeavePicker()
    {
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
        Press(VirtualKeyShort.BACK);
        AppDriver.WaitUntil(() => App.Find("CommandBar.Input").AsTextBox().Text.Length == 0, AppDriver.DefaultTimeout, () => "The box did not clear.");
        Assert.IsNotNull(App.TryFind("CommandBar.ModeChip"), "Backspace on text left the picker.");
        Press(VirtualKeyShort.BACK);
        App.WaitForGone("CommandBar.ModeChip");
        Assert.AreEqual("Type a command", App.Find("CommandBar.Input").Properties.HelpText.ValueOrDefault);
    }

    // The pixels per DIP of the UI Automation bounds that the test reads: the 46 DIP wide Minimize button.
    private double Scale() => App.Find("Minimize").BoundingRectangle.Width / 46.0;

    // The AutomationIds of all rows of the bar, headers included, from top to bottom.
    private List<string> AllRows() =>
        [.. App.Find("CommandBar.List").FindAllChildren().Select(element => element.Properties.AutomationId.ValueOrDefault ?? "")];

    // The first row of a section.
    private string? FirstOf(string section)
    {
        List<string> all = AllRows();
        int header       = all.IndexOf("CommandHeader_" + section);
        return header >= 0 && header + 1 < all.Count ? all[header + 1] : null;
    }

    // The AutomationId of the selected row.
    private string Selected() =>
        App.Find("CommandBar.List").FindAllChildren()
            .FirstOrDefault(element => element.Patterns.SelectionItem.PatternOrDefault?.IsSelected.ValueOrDefault == true)?
            .Properties.AutomationId.ValueOrDefault ?? "";

    // The texts in a row, from left to right: the title, then the keys and the words between them.
    private List<string> Texts(string rowId) =>
        [.. App.Find(rowId).FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
            .Select(element => element.Name)
            .Where(name => name.Length > 0)];

    // Runs a read per-monitor DPI aware, so UI Automation gives physical pixels.
    private static T Aware<T>(Func<T> read)
    {
        nint old = SetThreadDpiAwarenessContext(-4);
        try
        {
            return read();
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(old);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    // Opens the bar with Ctrl+K from the list.
    private void Open()
    {
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_K);
        App.Find("CommandBar");
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "CommandBar.Input", AppDriver.DefaultTimeout,
            () => "The input has no focus.");
    }

    // Esc, then the wait until the bar is gone and the focus is back outside it, so a bar opened next does not meet the
    // end of this close.
    private void CloseBar()
    {
        Press(VirtualKeyShort.ESCAPE);
        App.WaitForGone("CommandBar");
        AppDriver.WaitUntil(() => App.FocusStatus() is { Length: > 0 } status && !status.Contains("CommandBar", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"The focus did not come back from the bar: '{App.FocusStatus()}'.");
    }

    private void Type(string text)
    {
        App.Type(text);
        WaitForFilter(input => input.EndsWith(text, StringComparison.Ordinal));
    }

    private void SetInput(string text)
    {
        App.Find("CommandBar.Input").AsTextBox().Text = text;
        WaitForFilter(input => input == text);
    }

    // The bar filters its rows after each change of the text, so the wait is for the text, then for rows that hold
    // still.
    private void WaitForFilter(Func<string, bool> hasText)
    {
        AppDriver.WaitUntil(() => hasText(App.Find("CommandBar.Input").AsTextBox().Text), AppDriver.DefaultTimeout,
            () => $"The box has '{App.Find("CommandBar.Input").AsTextBox().Text}'.");
        // A text that matches nothing, such as a bad date, leaves no list.
        AppDriver.WaitForSteady(() => App.TryFind("CommandBar.List") is { } list ? string.Join(",", list.FindAllChildren().Select(element => element.Properties.AutomationId.ValueOrDefault)) : "",
            "The rows of the bar", TimeSpan.FromMilliseconds(150));
    }

    // Waits until the list is in check mode with the given count of checked rows.
    private void WaitForChecked(int count)
    {
        FlaUI.Core.Patterns.ISelectionPattern selection = App.Find("SmartInboxList").Patterns.Selection.Pattern;
        AppDriver.WaitUntil(() => selection.CanSelectMultiple.Value && selection.Selection.Value.Length == count, AppDriver.DefaultTimeout,
            () => $"{selection.Selection.Value.Length} rows are checked, not {count}.");
    }

    private void WaitSelected(string rowId) =>
        AppDriver.WaitUntil(() => Selected() == rowId, AppDriver.DefaultTimeout, () => $"The selected row is {Selected()}, not {rowId}.");

    // The AutomationIds of the rows of the bar, from top to bottom.
    private List<string> Rows() =>
        [.. App.Find("CommandBar.List").FindAllChildren()
            .Select(element => element.Properties.AutomationId.ValueOrDefault ?? "")
            .Where(id => id.StartsWith("Command_", StringComparison.Ordinal))];

    private void SelectRow(string rowId)
    {
        AutomationElement row = App.Find(rowId);
        row.Patterns.SelectionItem.Pattern.Select();
        row.Focus();
        App.WaitForText("ReaderSubject");
    }

    // Presses a key. Up and Down wait until the selection moved, or a moment at the end of the list, where it stays.
    private void Press(VirtualKeyShort key)
    {
        string before = key is VirtualKeyShort.UP or VirtualKeyShort.DOWN ? Selected() : "";
        App.Type(key);
        if (key is VirtualKeyShort.UP or VirtualKeyShort.DOWN)
        {
            AppDriver.TryWaitUntil(() => Selected() != before, TimeSpan.FromMilliseconds(250));
        }
    }
}
