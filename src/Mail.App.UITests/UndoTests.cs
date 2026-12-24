using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The undo toast at the bottom of the island, driven in the real app on the seeded mailboxes.
/// </summary>
/// <remarks>
/// People holds 2_1 Ivy, 1_8 Erin, 1_7 Dave and 1_6 Carol. Every action of the list, the top bar and a row gives a
/// toast until 4.5 s after the action started. A new action replaces the toast.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class UndoTests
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
    /// Done shows a toast. Undo brings the row back and closes the toast.
    /// </summary>
    [TestMethod]
    public void DoneShowsToastAndUndoRestores()
    {
        App.DoneRow("Row_1_7");
        App.WaitForGone("Row_1_7");

        Assert.AreEqual("Marked as done", App.WaitForText("UndoToast"));
        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();

        App.Find("Row_1_7");
        App.WaitForGone("UndoToast");
    }

    /// <summary>
    /// Delete of the hover strip moves the row to the trash with a toast. Undo brings the row back.
    /// </summary>
    [TestMethod]
    public void HoverDeleteTrashesWithUndo()
    {
        InvokeRowButton("Row_1_7", "DeleteButton");
        App.WaitForGone("Row_1_7");

        Assert.AreEqual("Moved to trash", App.WaitForText("UndoToast"));
        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();

        App.Find("Row_1_7");
        App.WaitForGone("UndoToast");
    }

    /// <summary>
    /// An action that takes longer than the undo window still has Undo, which works after the change went.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task SlowActionStillUndoes()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--action-delay", "5000"]);
        App.Find("Row_1_7");

        App.DoneRow("Row_1_7");

        Assert.AreEqual("Marked as done", App.WaitForText("UndoToast"));
        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        App.Find("Row_1_7");
    }

    /// <summary>
    /// The toast closes by itself before the core sends the change to the server, 5 s after the action started.
    /// </summary>
    [TestMethod]
    public void ToastClosesBeforeUndoDeadline()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        InvokeRowButton("Row_1_7", "DeleteButton");
        App.Find("UndoToast");

        AppDriver.WaitUntil(() => App.TryFind("UndoToast") is null, TimeSpan.FromSeconds(8), () => "The toast stays.");
        Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(5), $"The toast closed after {clock.Elapsed.TotalSeconds:0.0} s.");
    }

    /// <summary>
    /// The keyboard focus on Undo keeps the toast open past its usual 3 s, but it still closes before the deadline.
    /// The pointer on the toast does the same; the test pointer does not reach the island, so only focus is tested.
    /// </summary>
    [TestMethod]
    public void FocusOnToastKeepsItOpenUntilDeadline()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        InvokeRowButton("Row_1_7", "DeleteButton");
        App.Find("UndoButton").Focus();

        AppDriver.AssertHolds(() => App.TryFind("UndoToast") is { IsOffscreen: false }, TimeSpan.FromSeconds(3.8) - clock.Elapsed,
            () => $"The toast closed with the focus on it after {clock.Elapsed.TotalSeconds:0.0} s.");

        TimeSpan lastSeen = clock.Elapsed;
        AppDriver.WaitUntil(() =>
        {
            TimeSpan probe = clock.Elapsed;
            if (App.TryFind("UndoToast") is null)
            {
                return true;
            }

            lastSeen = probe;
            return false;
        }, TimeSpan.FromSeconds(8) - clock.Elapsed, () => "The toast stays.");
        Assert.IsTrue(lastSeen < TimeSpan.FromSeconds(5), $"The toast still showed after {lastSeen.TotalSeconds:0.0} s.");
    }

    /// <summary>
    /// Mark as unread and Mark as read show a toast, and Undo restores the state.
    /// </summary>
    [TestMethod]
    public void MarkUnreadShowsToastAndUndoRestores()
    {
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        App.Find("TopBar.More").Patterns.Invoke.Pattern.Invoke();
        App.Find("MenuMarkUnread").Patterns.Invoke.Pattern.Invoke();

        AppDriver.WaitUntil(() => App.TryFind("Row_1_6")?.Name.StartsWith("Unread, ", StringComparison.Ordinal) == true, AppDriver.DefaultTimeout,
            () => "Carol did not become unread.");
        Assert.AreEqual("Marked as unread", App.WaitForText("UndoToast"));
        App.Screenshot("task-6-read-toast.png");
        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        AppDriver.WaitUntil(() => App.TryFind("Row_1_6")?.Name.StartsWith("Unread, ", StringComparison.Ordinal) == false, AppDriver.DefaultTimeout,
            () => "Undo did not make Carol read.");

        // Unread again, then Mark as read says so.
        App.Find("TopBar.More").Patterns.Invoke.Pattern.Invoke();
        App.Find("MenuMarkUnread").Patterns.Invoke.Pattern.Invoke();
        AppDriver.WaitUntil(() => App.TryFind("Row_1_6")?.Name.StartsWith("Unread, ", StringComparison.Ordinal) == true, AppDriver.DefaultTimeout,
            () => "Carol did not become unread again.");
        App.Find("TopBar.More").Patterns.Invoke.Pattern.Invoke();
        App.Find("MenuMarkRead").Patterns.Invoke.Pattern.Invoke();
        AppDriver.WaitUntil(() => App.TryFind("UndoToast")?.Properties.Name.ValueOrDefault == "Marked as read", AppDriver.DefaultTimeout,
            () => "Mark as read did not say Marked as read.");
    }

    /// <summary>
    /// Z undoes the last action after its toast closed, at any time in the session.
    /// </summary>
    [TestMethod]
    public void ZUndoesAfterToastHides()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        InvokeRowButton("Row_1_7", "DeleteButton");
        App.WaitForGone("Row_1_7");
        App.Find("UndoToast");
        App.WaitForGone("UndoToast");

        // slopwatch-ignore: SW004 The claim is that Z still undoes long after the toast closed, so 8 s must pass.
        Thread.Sleep(TimeSpan.FromSeconds(8) - clock.Elapsed is { Ticks: > 0 } rest ? rest : TimeSpan.Zero);

        App.Find("Row_1_6").Focus();
        App.Press(VirtualKeyShort.KEY_Z);

        App.Find("Row_1_7");
    }

    /// <summary>
    /// Ctrl+Z undoes the last action after its toast closed, as Z does. In the search box Ctrl+Z belongs to
    /// the box and undoes no action.
    /// </summary>
    [TestMethod]
    public void CtrlZUndoesButNotInSearchBox()
    {
        InvokeRowButton("Row_1_7", "DeleteButton");
        App.WaitForGone("Row_1_7");
        App.WaitForGone("UndoToast");

        AutomationElement box = App.Find("Main.Search");
        (box.FindFirstDescendant(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Edit)) ?? box).Focus();
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_Z);
        AppDriver.AssertHolds(() => App.TryFind("Row_1_7") is null, TimeSpan.FromSeconds(1), () => "Ctrl+Z in the search box undid the delete.");

        App.Find("Row_1_6").Focus();
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_Z);

        App.Find("Row_1_7");
    }

    /// <summary>
    /// A toast with only text during the hold of a send keeps the send's Undo: Z reopens the compose and nothing goes.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task TextToastDuringSendHoldKeepsUndo()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok", "--send-hold-ms", "15000");
        App.Find("Row_1_6");
        SendNew("Held on", "Still mine");
        Assert.AreEqual("Message Sent", App.WaitForText("UndoToast"));

        // "Email copied" from the contact card of Carol: a test run writes the copy to a file, not the clipboard.
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        Mouse.Click(App.Find("MessageSender_6").GetClickablePoint());
        App.Find("ContactCardAddress").Patterns.Invoke.Pattern.Invoke();
        AppDriver.WaitUntil(() => App.TryFind("UndoToast")?.Properties.Name.ValueOrDefault == "Email copied", AppDriver.DefaultTimeout,
            () => "The copy toast did not show.");

        App.Find("Row_1_6").Focus();
        App.Press(VirtualKeyShort.KEY_Z);

        CheckReopened("Held on", "Still mine");
        Assert.IsFalse(File.Exists(SentFile()), "The message went.");
    }

    /// <summary>
    /// A send can't be undone after its hold. Z then reopens nothing, and the message went.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ZAfterSendHoldDoesNothing()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok", "--send-hold-ms", "1500");
        App.Find("Row_1_6");
        SendNew("Gone for good", "Sent");
        AppDriver.WaitUntil(() => File.Exists(SentFile()), AppDriver.DefaultTimeout, () => "The message did not go after the hold.");

        App.Find("Row_1_6").Focus();
        App.Press(VirtualKeyShort.KEY_Z);

        Assert.IsNull(App.TryFind("ComposeDock"), "Z reopened the sent message.");
        Assert.IsTrue(File.Exists(SentFile()), "The message did not go.");
    }

    /// <summary>
    /// A new action replaces the toast. Undo then undoes only the newest action.
    /// </summary>
    [TestMethod]
    public void NewActionReplacesToast()
    {
        App.DoneRow("Row_1_7");
        App.WaitForGone("Row_1_7");
        App.Find("UndoToast");

        InvokeRowButton("Row_1_6", "PinButton");

        AppDriver.WaitUntil(() => App.TryFind("UndoToast")?.Properties.Name.ValueOrDefault == "Pinned", AppDriver.DefaultTimeout,
            () => "The toast does not show the pin.");
        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();

        AppDriver.WaitUntil(() => IsUnpinned("Row_1_6"), AppDriver.DefaultTimeout,
            () => "Undo did not unpin Carol.");
        Assert.IsNull(App.TryFind("Row_1_7"), "Undo brought back Dave too.");
    }

    /// <summary>
    /// Complete all marks the rows of its date group as done. Undo brings them back. A second sweep puts them in Done.
    /// </summary>
    [TestMethod]
    public void SweepCardMovesToDoneAndUndoRestores()
    {
        // Yesterday: Notifications (Bank, Build failed), Erin, Dave, Carol. The seed puts them on the day before the seed day.
        AutomationElement sweep = App.Find("Sweep_Yesterday");
        Assert.AreEqual("Mark all as done: Yesterday", sweep.Properties.Name.ValueOrDefault);
        Assert.AreEqual(FlaUI.Core.Definitions.ControlType.Button, sweep.ControlType);

        sweep.Patterns.Invoke.Pattern.Invoke();

        App.WaitForGone("Row_1_6");
        App.WaitForGone("Bundle_notifications");
        Assert.AreEqual("Marked as done (5 conversations)", App.WaitForText("UndoToast"));
        App.Find("Row_1_3");
        App.Find("Row_2_1");

        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();

        App.Find("Row_1_6");
        App.Find("Bundle_notifications");

        App.Find("Sweep_Yesterday").Patterns.Invoke.Pattern.Invoke();
        App.WaitForGone("Row_1_6");
        App.Navigate("NavDone");
        App.Find("Row_1_6");
        App.Find("Row_1_7");
        App.Find("Row_1_9");
    }

    /// <summary>
    /// Issue 6: in list mode, Delete on the thread page of the second row opens the third. Undo shows the deleted thread
    /// on the page again, and brings back only that thread to the list.
    /// </summary>
    [TestMethod]
    public void UndoAfterDeleteRestoresOnlyThatThread()
    {
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        List<string> rows = ThreadRows();
        Rectangle box     = App.Find(rows[1]).BoundingRectangle;
        App.Click(new Point(box.X + (box.Width / 2), box.Y + (box.Height / 2)));
        WaitPage(rows[1]);

        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.DELETE);
        WaitPage(rows[2]);
        Assert.AreEqual("Moved to trash", App.WaitForText("UndoToast"));
        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        WaitPage(rows[1]);
        string deleted = "ReaderMessage_" + rows[1][(rows[1].LastIndexOf('_') + 1)..];
        AppDriver.AssertHolds(() => App.TryFind("Page.Thread") is not null && App.TryFind(deleted) is not null, TimeSpan.FromMilliseconds(500),
            () => $"The page left {rows[1]} after the Undo.");

        // J and K go on from the shown thread.
        App.Press(VirtualKeyShort.KEY_J);
        WaitPage(rows[2]);
        App.Press(VirtualKeyShort.KEY_K);
        WaitPage(rows[1]);

        App.GoBack();
        App.WaitForGone("Page.Thread");
        App.Find(rows[1]);
        CollectionAssert.AreEqual(rows, ThreadRows(), "Undo did not bring back exactly the deleted thread.");
        WaitSelected(rows[1]);
    }

    /// <summary>
    /// Issue 6: after two deletes, Undo brings both emails back, the last one first. The reader shows each one again, and
    /// the toast offers the next undo until none is left.
    /// </summary>
    [TestMethod]
    public void UndoGoesOnAndReopensEachDeletedEmail()
    {
        DeleteDaveAndCarol();

        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        App.Find("ReaderMessage_6");
        WaitSelected("Row_1_6");
        Assert.IsNull(App.TryFind("Row_1_7"), "The first Undo brought back Dave too.");
        AppDriver.WaitUntil(() => App.TryFind("UndoToast")?.Properties.Name.ValueOrDefault == "Undone. Next: Moved to trash", AppDriver.DefaultTimeout,
            () => "The toast does not offer the next undo.");

        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        App.Find("ReaderMessage_7");
        WaitSelected("Row_1_7");
        App.WaitForGone("UndoToast");
    }

    /// <summary>
    /// Issue 6: Z pressed twice at once undoes two deletes, also after the toast closed.
    /// </summary>
    [TestMethod]
    public void ZTwiceUndoesTwoDeletes()
    {
        DeleteDaveAndCarol();
        App.WaitForGone("UndoToast");

        App.Press(VirtualKeyShort.KEY_Z);
        App.Press(VirtualKeyShort.KEY_Z);

        App.Find("Row_1_6");
        App.Find("Row_1_7");
        App.Find("ReaderMessage_7");
        WaitSelected("Row_1_7");
    }

    // Opens Dave and deletes it with the key, which opens Carol, and deletes Carol the same way.
    private void DeleteDaveAndCarol()
    {
        App.Find("Row_1_7").Patterns.SelectionItem.Pattern.Select();
        App.Find("ReaderMessage_7");
        App.Find("Row_1_7").Focus();
        App.Press(VirtualKeyShort.DELETE);
        App.WaitForGone("Row_1_7");
        App.Find("ReaderMessage_6");
        WaitSelected("Row_1_6");
        App.Press(VirtualKeyShort.DELETE);
        App.WaitForGone("Row_1_6");
    }

    private void WaitSelected(string rowId) =>
        AppDriver.WaitUntil(() => App.TryFind(rowId)?.Patterns.SelectionItem.Pattern.IsSelected.Value == true, AppDriver.DefaultTimeout,
            () => $"{rowId} is not selected.");

    // The thread rows of the list from top to bottom, without bundle rows.
    private List<string> ThreadRows() =>
        [.. App.Find("SmartInboxList").FindAllDescendants()
            .Select(element => element.Properties.AutomationId.ValueOrDefault ?? "")
            .Where(id => id.StartsWith("Row_", StringComparison.Ordinal))];

    // Waits for the thread page of a row: the page shows the newest message of the row.
    private void WaitPage(string rowId)
    {
        string message = "ReaderMessage_" + rowId[(rowId.LastIndexOf('_') + 1)..];
        AppDriver.WaitUntil(() => App.TryFind("Page.Thread") is not null && App.TryFind(message) is not null, AppDriver.DefaultTimeout,
            () => $"No thread page of {rowId}.");
    }

    /// <summary>
    /// Undo on the send toast takes the message back: nothing goes, and the compose opens again in the dock with
    /// its text, the focus in the body and no draft error.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task UndoReopensComposeAndSendsNothing()
    {
        await RestartHeldAsync();
        SendNew("Take back", "Wait");

        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();

        App.WaitForGone("UndoToast");
        CheckReopened("Take back", "Wait");
        AppDriver.AssertHolds(() => !File.Exists(SentFile()), TimeSpan.FromSeconds(5.5), () => "The message went after Undo.");
    }

    /// <summary>
    /// Undo of a sent forward opens it again with its file chip.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task UndoKeepsChips()
    {
        await RestartHeldAsync();
        App.Find("Row_1_7").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        App.Find("TopBar.Forward").AsButton().Invoke();
        App.Find("ComposeAttachment_0");
        App.Find("ComposeTo").AsTextBox().Text = "carol@example.com";
        App.Find("SendButton").AsButton().Invoke();
        App.WaitForGone("ComposeDock");

        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();

        StringAssert.StartsWith(App.Find("ComposeAttachment_0").Name, "report.pdf, ");
    }

    /// <summary>
    /// A click with the real mouse anywhere on the send toast, here on its text, undoes the send.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ClickAnywhereOnSendToastUndoes()
    {
        await RestartHeldAsync();
        SendNew("Click back", "Hold on");
        App.WaitForText("UndoToast");
        Rectangle box = App.Find("UndoCountdown").BoundingRectangle;

        App.Click(new Point(box.Right + 30, box.Top + (box.Height / 2)));

        App.WaitForGone("UndoToast");
        CheckReopened("Click back", "Hold on");
        AppDriver.AssertHolds(() => !File.Exists(SentFile()), TimeSpan.FromSeconds(5.5), () => "The message went after the click.");
    }

    /// <summary>
    /// After a send toast, the toast of a list action is the usual one: no ring, and it closes after about 3 s.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task OtherToastsStillThreeSeconds()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok");
        App.Find("Row_1_6");
        SendNew("Quick", "Done");
        AppDriver.WaitUntil(() => File.Exists(SentFile()), AppDriver.DefaultTimeout, () => "The message did not go.");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        InvokeRowButton("Row_1_7", "DeleteButton");
        AppDriver.WaitUntil(() => App.TryFind("UndoToast")?.Name == "Moved to trash", AppDriver.DefaultTimeout,
            () => $"The toast is '{App.TryFind("UndoToast")?.Name}'.");
        Assert.IsNull(App.TryFind("UndoCountdown"), "The toast of an action has the ring.");
        App.Find("UndoButton");

        AppDriver.WaitUntil(() => App.TryFind("UndoToast") is null, TimeSpan.FromSeconds(8), () => "The toast stays.");
        Assert.IsTrue(clock.Elapsed > TimeSpan.FromSeconds(2.5) && clock.Elapsed < TimeSpan.FromSeconds(5),
            $"The toast closed after {clock.Elapsed.TotalSeconds:0.0} s.");
    }

    /// <summary>
    /// The edge of every toast kind shows in light and dark. A pixel just inside the left and the top edge of
    /// the toast differs from the toast fill 4 px inside by at least 158 in light and 61 in dark (sum of the
    /// channels), which the old SurfaceStrokeColorFlyoutBrush does not reach. Takes the light and
    /// dark screenshots of the toast.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ToastEdgeIsVisible()
    {
        string failure = "";
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app         = AppDriver.Start(true, null, "--theme", theme, "--send-ok", "--send-hold-ms", "8000");
            App.Find("Row_1_6");
            double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
            App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));

            App.DoneRow("Row_1_7");
            App.WaitForText("UndoToast");
            AppDriver.TryWaitUntil(() => EdgeFailure($"{theme} Done toast", theme == "dark" ? 61 : 158) == "", TimeSpan.FromSeconds(2));
            failure += EdgeFailure($"{theme} Done toast", theme == "dark" ? 61 : 158);
            App.Screenshot($"UndoTests-toast-{theme}.png");

            SendNew("Edge", "Check");
            App.Find("UndoCountdown");
            AppDriver.TryWaitUntil(() => EdgeFailure($"{theme} send toast", theme == "dark" ? 61 : 158) == "", TimeSpan.FromSeconds(2));
            failure += EdgeFailure($"{theme} send toast", theme == "dark" ? 61 : 158);
            App.Screenshot($"UndoTests-toast-send-{theme}.png");
        }

        Assert.AreEqual("", failure, $"The toast edge (1 px SurfaceStrokeColorDefaultBrush) does not show:{failure}");
    }

    // Checks the left and the top edge of the toast against its own fill 4 epx inside. The thread reads the bounds
    // per monitor DPI aware, so they match the capture. Gives "" when the edge shows, else what is wrong.
    private string EdgeFailure(string place, int least) => AppDriver.DpiAware(() =>
    {
        double scale   = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        int away       = (int)Math.Round(4 * scale);
        Rectangle box  = App.Find("UndoToast").BoundingRectangle;
        var area       = Rectangle.FromLTRB(box.Left - away - 2, box.Top - away - 2, box.Right, box.Bottom);
        using FlaUI.Core.Capturing.CaptureImage image = FlaUI.Core.Capturing.Capture.Rectangle(area);
        Bitmap pixels  = image.Bitmap;
        int left       = box.Left - area.Left;
        int top        = box.Top - area.Top;
        int middleY    = top + (box.Height / 2);
        int middleX    = left + (box.Width / 2);

        // The edge pixel: the one of the first two inside the bounds that differs the most from the fill of the
        // toast 4 epx inside. The toast fill is not touched by the shadow outside. Measured at 125 %, the old
        // SurfaceStrokeColorFlyoutBrush gives 140/70 (left/top) in light and 51/32 in dark, and
        // SurfaceStrokeColorDefaultBrush 220/175 and 72/86, so the least value is the middle of the gap: 158 in
        // light, 61 in dark.
        Color inLeft   = pixels.GetPixel(left + away, middleY);
        Color inTop    = pixels.GetPixel(middleX, top + away);
        int leftDiff   = Math.Max(Diff(pixels.GetPixel(left, middleY), inLeft), Diff(pixels.GetPixel(left + 1, middleY), inLeft));
        int topDiff    = Math.Max(Diff(pixels.GetPixel(middleX, top), inTop), Diff(pixels.GetPixel(middleX, top + 1), inTop));
        Console.WriteLine($"{place}: left edge {leftDiff}, top edge {topDiff}.");
        return leftDiff >= least && topDiff >= least ? "" : $" {place}: left edge differs by {leftDiff}, top edge by {topDiff}.";
    });

    private static int Diff(Color a, Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

    // Starts the app again with a hold of 8 s, so the test has time for Undo.
    private async Task RestartHeldAsync()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok", "--send-hold-ms", "8000");
        App.Find("Row_1_6");
    }

    // Sends a new message to Carol, and waits until the dock closes.
    private void SendNew(string subject, string body)
    {
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = subject;
        App.SetBodyText(body);
        App.Find("SendButton").AsButton().Invoke();
        App.WaitForGone("ComposeDock");
    }

    // The dock shows the message again, with the focus in the body and no draft error.
    private void CheckReopened(string subject, string body)
    {
        AppDriver.WaitUntil(() => App.BodyText() == body, AppDriver.DefaultTimeout, () => "Undo did not open the compose again.");
        Assert.AreEqual("carol@example.com", App.Find("ComposeTo").AsTextBox().Text);
        Assert.AreEqual(subject, App.Find("ComposeSubject").AsTextBox().Text);
        AppDriver.WaitUntil(() => App.TryFind("ComposeBody")?.Properties.HasKeyboardFocus.Value == true, AppDriver.DefaultTimeout,
            () => "The body has no focus.");
        Assert.IsNull(App.TryFind("ComposeDraftStatus"), "The compose shows a draft error.");
    }

    // The message that SMTP would get from account 1.
    private string SentFile() => Path.Combine(App.DataDir, "accounts", "1", "sent.eml");

    // A pinned row has Unpin as its pin action.
    private bool IsUnpinned(string rowId) =>
        App.TryFind(rowId)?.FindFirstDescendant(cf => cf.ByAutomationId("PinButton"))?.Name == "Pin";

    // Invokes a quick action of a row. The buttons are in the tree also while the pointer is not on the row.
    private void InvokeRowButton(string rowId, string buttonId)
    {
        AutomationElement row = App.Find(rowId);
        AutomationElement? button = null;
        AppDriver.WaitUntil(() => (button = row.FindFirstDescendant(cf => cf.ByAutomationId(buttonId))) is not null, AppDriver.DefaultTimeout,
            () => $"{rowId} has no {buttonId}.");
        button!.Patterns.Invoke.Pattern.Invoke();
    }
}
