using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The compose pane in the dock at the bottom right of the island, and in its pop-out window, driven in the real app on the seeded mailbox. A send closes the
/// compose at once and the core holds the message for 300 ms in test runs (<c>--send-hold-ms</c>). Offline mode has no
/// SMTP, so the held message then fails with a <c>network</c> error, unless <c>--send-ok</c> writes it to <c>sent.eml</c>.
/// </summary>
/// <remarks>
/// Row 6 is the thread of Carol White (<c>carol@example.com</c>), "Trip photos". Its newest message is from Carol.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class ComposeTests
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
    /// C on the list opens an empty compose pane in the dock. The dock covers only a corner, so the top bar keeps the
    /// thread actions. Esc and Discard close an empty draft at once.
    /// </summary>
    [TestMethod]
    public void ComposeOpensWithShortcutC()
    {
        AutomationElement row = App.Find("Row_1_6");
        row.Patterns.SelectionItem.Pattern.Select();
        row.Focus();

        App.Type(VirtualKeyShort.KEY_C);

        Assert.AreEqual("", App.Find("ComposeTo").AsTextBox().Text);
        App.Find("ComposeDock");
        App.Find("ComposeSubject");
        App.Find("ComposeBody");
        App.Find("SendButton");
        App.Find("ReaderSubject");
        App.Find("TopBar.Reply");
        App.Find("TopBar.Done");

        // Esc works also while To has the focus.
        App.Find("ComposeTo").Focus();
        App.Type(VirtualKeyShort.ESCAPE);
        App.WaitForGone("ComposeDock");
        App.Find("ReaderSubject");

        // Compose shows in the top bar while no thread is open.
        App.Navigate("NavDone");
        App.WaitForGone("ReaderSubject");
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("DiscardButton").AsButton().Invoke();
        App.WaitForGone("ComposeDock");
    }

    /// <summary>
    /// Reply on the thread of Carol fills her address and the subject with "Re: ", in the dock.
    /// </summary>
    [TestMethod]
    public void ReplyPrefillsRecipientAndSubject()
    {
        OpenReply("Row_1_6", "carol@example.com");

        Assert.AreEqual("Re: Trip photos", App.Find("ComposeSubject").AsTextBox().Text);
        Assert.AreEqual("Reply", App.Find("ComposeDock").Name);
    }

    /// <summary>
    /// The reply opens in the dock at the bottom right of the island: 16 epx from its right and bottom edges, 560 x 600
    /// epx, or the island size less 32 when the island is smaller.
    /// </summary>
    [TestMethod]
    public void ReplyOpensDockedPaneBottomRight()
    {
        OpenReply("Row_1_6", "carol@example.com");

        string state = "";
        AppDriver.WaitUntil(() => (state = PlacedFull()).Length == 0,
            AppDriver.DefaultTimeout, () => state);
        App.Screenshot("ComposeTests-dock-light.png");
    }

    /// <summary>
    /// In a small window (1100 x 600) the dock still fits: under the top bar, inside the reader column or the island.
    /// </summary>
    [TestMethod]
    public void DockFitsSmallWindow()
    {
        App.ResizeWindow(1100, 600);
        OpenReply("Row_1_6", "carol@example.com");

        string state = "";
        AppDriver.WaitUntil(() => (state = PlacedFull()).Length == 0, AppDriver.DefaultTimeout, () => state);
        Rectangle dock = App.Find("ComposeDock").BoundingRectangle;
        Rectangle done = App.Find("TopBar.Done").BoundingRectangle;
        Assert.IsTrue(dock.Top > done.Bottom, $"The dock {dock} covers the top bar {done}.");
        App.Find("SendButton");
    }

    /// <summary>
    /// The undo toast of Done does not go under the dock: it shows beside it, and its Undo button takes a click.
    /// </summary>
    [TestMethod]
    public void UndoToastStaysClearOfDock()
    {
        OpenReply("Row_1_6", "carol@example.com");
        App.Find("TopBar.Done").AsButton().Invoke();

        AutomationElement toast = App.Find("UndoToast");
        Rectangle dock          = App.Find("ComposeDock").BoundingRectangle;
        Rectangle bounds        = toast.BoundingRectangle;
        Assert.IsFalse(bounds.IntersectsWith(dock), $"The toast {bounds} is under the dock {dock}.");
        Rectangle undo = App.Find("UndoButton").BoundingRectangle;
        var middle     = new Point(undo.X + (undo.Width / 2), undo.Y + (undo.Height / 2));
        Assert.IsTrue(App.Hits(middle, "UndoButton"), "The Undo button does not take a click.");
        Mouse.Click(middle);
        App.WaitForGone("UndoToast");
        App.Find("Row_1_6");
    }

    /// <summary>
    /// A reply keeps the message it answers, also after the user goes to another view: the send has the same
    /// reply_to_id. The test hook writes the last send to send.txt.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ReplyAfterNavigatingKeepsReplyToId()
    {
        // Undo of the send opens the reply again, so the test can send it a second time.
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-hold-ms", "8000");
        App.Find("Row_1_6");
        OpenReply("Row_1_6", "carol@example.com");
        App.SetBodyText("Thanks");
        App.Find("SendButton").AsButton().Invoke();
        AppDriver.WaitUntil(() => LastSend().Contains("reply_to_id=", StringComparison.Ordinal), AppDriver.DefaultTimeout, () => $"send.txt has '{LastSend()}'.");
        string first = LastSend();
        StringAssert.DoesNotMatch(first, new System.Text.RegularExpressions.Regex("reply_to_id=$"), "The reply has no reply_to_id.");
        File.Delete(Path.Combine(App.DataDir, "send.txt"));
        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();
        AppDriver.WaitUntil(() => App.BodyText() == "Thanks", AppDriver.DefaultTimeout, () => "Undo did not open the reply again.");

        App.Navigate("NavDone");
        App.WaitForGone("ReaderSubject");
        App.Find("SendButton").AsButton().Invoke();
        AppDriver.WaitUntil(() => LastSend().Length > 0, AppDriver.DefaultTimeout, () => "No second send.");
        string second = LastSend();
        Assert.AreEqual(first, second, "The reply lost the message it answers.");
    }

    /// <summary>
    /// Discard of an unchanged draft in the pop-out window closes the window.
    /// </summary>
    [TestMethod]
    public void PopOutDiscardClosesWindow()
    {
        _ = App.WindowHandle;
        OpenReply("Row_1_6", "carol@example.com");
        App.Find("ComposePopOut").AsButton().Invoke();
        AutomationElement window = App.Find("ComposeWindow");

        window.FindFirstDescendant(cf => cf.ByAutomationId("DiscardButton"))!.AsButton().Invoke();
        App.WaitForGone("ComposeWindow");
        App.Find("Row_1_6");
    }

    // The last send that the app asked for, from send.txt, or "".
    private string LastSend()
    {
        try
        {
            string file = Path.Combine(App.DataDir, "send.txt");
            return File.Exists(file) ? File.ReadAllText(file).Trim() : "";
        }
        catch (IOException)
        {
            return "";
        }
    }

    /// <summary>
    /// Minimize makes the dock a 320 x 40 strip at the same corner. Restore shows the full pane with its text.
    /// </summary>
    [TestMethod]
    public void MinimizeShowsStripAndRestores()
    {
        OpenReply("Row_1_6", "carol@example.com");
        App.SetBodyText("Half a thought");

        App.Find("ComposeMinimize").AsButton().Invoke();

        string state = "";
        AppDriver.WaitUntil(() => (state = Placed(320, 40)).Length == 0, AppDriver.DefaultTimeout, () => state);
        App.WaitForGone("ComposeBody");
        App.Find("ComposePopOut");
        App.Find("ComposeClose");
        App.Screenshot("ComposeTests-minimized.png");

        App.Find("ComposeRestore").AsButton().Invoke();
        AppDriver.WaitUntil(() => (state = PlacedFull()).Length == 0,
            AppDriver.DefaultTimeout, () => state);
        Assert.AreEqual("Half a thought", App.BodyText());
        Assert.AreEqual("Re: Trip photos", App.Find("ComposeSubject").AsTextBox().Text);
    }

    /// <summary>
    /// Pop out moves the draft into its own window with every field: To, Cc, Subject and the body. The quote has its
    /// own test, <see cref="PopOutKeepsQuoteState"/>.
    /// The dock goes. Ctrl+Enter in the pop-out sends and closes the window.
    /// </summary>
    [TestMethod]
    public void PopOutKeepsContentAndState()
    {
        _ = App.WindowHandle;
        OpenReply("Row_1_6", "carol@example.com");
        App.Find("ComposeTo").AsTextBox().Text = "carol@example.com, dave@example.com";
        App.Find("ComposeCcBccLink").AsButton().Invoke();
        App.Find("ComposeCc").AsTextBox().Text      = "erin@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Re: Trip photos (all)";
        App.SetBodyText("Lovely.");
        string body = App.BodyText();

        App.Find("ComposePopOut").AsButton().Invoke();

        AutomationElement window = App.Find("ComposeWindow");
        App.WaitForGone("ComposeDock");
        Assert.AreEqual("", window.Properties.ItemStatus.ValueOrDefault ?? "", "The pop-out lost a part of the state.");
        Assert.AreEqual("carol@example.com, dave@example.com", Field(window, "ComposeTo"));
        Assert.AreEqual("erin@example.com", Field(window, "ComposeCc"));
        Assert.AreEqual("Re: Trip photos (all)", Field(window, "ComposeSubject"));
        Assert.AreEqual(body, Field(window, "ComposeBody"));
        Assert.IsNull(window.FindFirstDescendant(cf => cf.ByAutomationId("Main.MenuButton")), "The pop-out has the menu button.");
        Assert.IsNull(window.FindFirstDescendant(cf => cf.ByAutomationId("Main.Search")), "The pop-out has the search box.");
        App.Screenshot("ComposeTests-popout.png", window);

        window.FindFirstDescendant(cf => cf.ByAutomationId("ComposeBody"))!.Focus();
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.RETURN);
        App.WaitForGone("ComposeWindow");
    }

    /// <summary>
    /// The pop-out's title is the subject in the Caption style. A long subject ends in "…" 8 px before the caption
    /// buttons.
    /// </summary>
    [TestMethod]
    public void PopOutLongSubjectTrims()
    {
        _ = App.WindowHandle;
        OpenReply("Row_1_6", "carol@example.com");
        string subject = "Re: Trip photos " + string.Concat(Enumerable.Repeat("and a much longer subject line ", 8));
        App.Find("ComposeSubject").AsTextBox().Text = subject;
        App.Find("ComposePopOut").AsButton().Invoke();

        AutomationElement window = App.Find("ComposeWindow");
        AutomationElement title  = window.FindFirstDescendant(cf => cf.ByAutomationId("TitleBar.Caption"))!;
        AppDriver.WaitUntil(() => title.Name.StartsWith("Re: Trip photos and", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"The title is '{title.Name}'.");
        AppDriver.WaitForSteadyBounds(title);
        double scale       = window.FindFirstDescendant(cf => cf.ByAutomationId("Minimize"))!.BoundingRectangle.Width / 46.0;
        Rectangle box      = title.BoundingRectangle;
        Rectangle minimize = window.FindFirstDescendant(cf => cf.ByAutomationId("Minimize"))!.BoundingRectangle;
        Assert.IsTrue(box.Width > 0 && box.Right <= minimize.Left - (8 * scale) + 1, $"The title {box} runs past 8 px before Minimize {minimize}.");
        Assert.IsTrue(box.Height < 18 * scale, $"The title {box} is not in the Caption style (16 px lines).");
        App.Screenshot("ComposeTests-popout-long-subject.png", window);
    }

    /// <summary>
    /// The quote of a reply starts rolled up under the "..." button, apart from the body. The button shows it in its own
    /// box and is then named "Hide quoted text"; pressed again, it rolls the quote back up and stays. In the light
    /// theme, for the screenshot.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task HideQuoteAgain()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--theme", "light");
        OpenReply("Row_1_6", "carol@example.com");
        Assert.IsFalse(App.BodyText().Contains("wrote:", StringComparison.Ordinal), "The quote is in the body.");
        Assert.IsNull(App.TryFind("ComposeQuote"), "The quote shows at first.");
        AutomationElement toggle = App.Find("ComposeQuoteToggle");
        Assert.AreEqual("Show quoted text", toggle.Name);

        toggle.AsButton().Invoke();

        string quote = QuoteText().Replace("\r", "\n", StringComparison.Ordinal);
        StringAssert.Contains(quote, " wrote:\n> ");
        Assert.IsFalse(App.BodyText().Contains("wrote:", StringComparison.Ordinal), "The quote went into the body.");
        AppDriver.WaitUntil(() => App.Find("ComposeQuoteToggle").Name == "Hide quoted text", AppDriver.DefaultTimeout,
            () => $"The toggle is '{App.Find("ComposeQuoteToggle").Name}'.");
        App.Screenshot("ComposeTests-quote-shown-light.png");

        App.Find("ComposeQuoteToggle").AsButton().Invoke();

        App.WaitForGone("ComposeQuote");
        AppDriver.WaitUntil(() => App.TryFind("ComposeQuoteToggle")?.Name == "Show quoted text", AppDriver.DefaultTimeout,
            () => $"The toggle is '{App.TryFind("ComposeQuoteToggle")?.Name}'.");
    }

    /// <summary>
    /// A forward rolls the forwarded message up under "...", as a reply does: the body is empty. In the dark theme, for
    /// the screenshot.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ForwardQuoteRolledUp()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--theme", "dark");
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");

        App.Find("TopBar.Forward").AsButton().Invoke();

        AppDriver.WaitUntil(() => (App.TryFind("ComposeSubject")?.AsTextBox().Text ?? "").StartsWith("Fwd: ", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"Subject is '{App.TryFind("ComposeSubject")?.AsTextBox().Text}'.");
        AppDriver.WaitUntil(() => App.TryFind("ComposeQuoteToggle")?.Name == "Show quoted text", AppDriver.DefaultTimeout,
            () => "The forward has no rolled-up quote.");
        Assert.AreEqual("", App.BodyText());
        Assert.IsNull(App.TryFind("ComposeQuote"), "The forwarded message shows at first.");
        App.Screenshot("ComposeTests-quote-hidden-dark.png");

        App.Find("ComposeQuoteToggle").AsButton().Invoke();
        StringAssert.StartsWith(QuoteText(), "---------- Forwarded message ----------");
    }

    /// <summary>
    /// Show the quote, change it, roll it up again and send: the sent text has the body, the signature, then the changed
    /// quote, once. <c>--send-ok</c> makes the core write the message that SMTP would get to <c>sent.eml</c>.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task HideQuoteAgainKeepsItInSend()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok");
        App.Find("Row_1_6");
        SetSignature("Signed Me");
        OpenReply("Row_1_6", "carol@example.com");

        // The signature shows below the body until Edit, so it goes out unchanged.
        App.Find("ComposeBody").Focus();
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.HOME);
        Keyboard.Type("Thanks");
        App.Find("ComposeQuoteToggle").AsButton().Invoke();
        TextBox quote = App.Find("ComposeQuote").AsTextBox();
        quote.Text    = quote.Text + "\redited";
        App.Find("ComposeQuoteToggle").AsButton().Invoke();
        App.WaitForGone("ComposeQuote");

        App.Find("SendButton").AsButton().Invoke();

        string text = SentText();
        int body    = text.IndexOf("Thanks", StringComparison.Ordinal);
        int sig     = text.IndexOf("-- \r\nSigned Me", StringComparison.Ordinal);
        int wrote   = text.IndexOf(" wrote:", StringComparison.Ordinal);
        int edited  = text.IndexOf("edited", StringComparison.Ordinal);
        Assert.IsTrue(body >= 0 && body < sig && sig < wrote && wrote < edited, $"The text part is:\n{text}");
        Assert.AreEqual(1, text.Split(" wrote:").Length - 1, $"The quote is not there once:\n{text}");

        // The HTML part has the same order: the Gmail signature block, then the quote with the change.
        string html   = SentHtml();
        int htmlSig   = html.IndexOf("gmail_signature", StringComparison.Ordinal);
        int htmlWrote = html.IndexOf(" wrote:", StringComparison.Ordinal);
        int htmlEdit  = html.IndexOf("edited", StringComparison.Ordinal);
        Assert.IsTrue(htmlSig >= 0 && htmlSig < htmlWrote && htmlWrote < htmlEdit, $"The HTML part is:\n{html}");
    }

    /// <summary>
    /// The format bar sits at the top of the body, under Subject, with the ten
    /// buttons of the rich editor, named as their tooltips. It stays in place while a long body scrolls.
    /// </summary>
    [TestMethod]
    public void FormatBarHasTooltips()
    {
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeDock");

        string[] ids      = ["FormatBold", "FormatItalic", "FormatUnderline", "FormatStrikethrough", "FormatBullets", "FormatNumbers", "FormatLink", "FormatQuote", "FormatColor", "FormatClear"];
        string[] names    = ["Bold", "Italic", "Underline", "Strikethrough", "Bulleted list", "Numbered list", "Link", "Quote", "Text color", "Clear formatting"];
        Rectangle body    = App.Find("ComposeBody").BoundingRectangle;
        Rectangle subject = App.Find("ComposeSubject").BoundingRectangle;
        for (int i = 0; i < ids.Length; i++)
        {
            AutomationElement button = App.Find(ids[i]);
            Rectangle shown          = button.BoundingRectangle;
            Assert.AreEqual(names[i], button.Name, $"{ids[i]} has the wrong name.");
            Assert.IsTrue(shown.Top >= subject.Bottom && shown.Bottom <= body.Top + 1, $"{ids[i]} at {shown} is not between Subject {subject} and the body {body}.");
        }

        // Sticky: a body longer than the pane scrolls under the bar, which stays where it was.
        Rectangle bold = App.Find("FormatBold").BoundingRectangle;
        App.SetBodyText(string.Concat(Enumerable.Repeat("Line\r", 60)) + "End");
        App.Find("ComposeBody").Focus();
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.END);
        AppDriver.AssertHolds(() => App.Find("FormatBold").BoundingRectangle == bold, TimeSpan.FromMilliseconds(500),
            () => $"The format bar moved with the body: {App.Find("FormatBold").BoundingRectangle}, not {bold}.");
        App.SetBodyText("");

        // In a small window the format bar scrolls under its own column, clear of Discard and Send.
        App.ResizeWindow(1100, 600);
        App.WaitForSteadyBounds("SendButton");
        Rectangle send    = App.Find("SendButton").BoundingRectangle;
        Rectangle discard = App.Find("DiscardButton").BoundingRectangle;
        foreach (string id in ids)
        {
            Rectangle shown = App.Find(id).BoundingRectangle;
            Assert.IsFalse(shown.IntersectsWith(send) || shown.IntersectsWith(discard), $"{id} at {shown} is under Send {send} or Discard {discard}.");
        }
    }

    /// <summary>
    /// The rich body goes out as HTML with a text/plain part. Bold, a bulleted list and a link from the
    /// format bar are in the HTML part, and the text part has the plain text.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task RichBodySendsHtml()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok");
        App.Find("Row_1_6");
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Rich";

        // Bold on, "Strong", bold off, then a list item and a link.
        App.Find("ComposeBody").Focus();
        App.Find("FormatBold").AsButton().Invoke();
        Keyboard.Type("Strong");
        App.Find("FormatBold").AsButton().Invoke();
        Keyboard.Type(" plain\r");
        App.Find("FormatBullets").AsButton().Invoke();
        Keyboard.Type("Item\r");
        App.Find("FormatBullets").AsButton().Invoke();
        Keyboard.Type("Site");
        App.TypeSimultaneously(VirtualKeyShort.SHIFT, VirtualKeyShort.HOME);
        App.Find("FormatLink").AsButton().Invoke();
        TextBox link = App.Find("FormatLinkBox").AsTextBox();
        link.Text    = "https://example.com/";
        link.Focus();
        App.Type(VirtualKeyShort.RETURN);
        App.WaitForGone("FormatLinkBox");

        App.Find("SendButton").AsButton().Invoke();

        string html = SentHtml().Replace("=3D", "=", StringComparison.Ordinal);
        StringAssert.Contains(html, "<b>Strong</b> plain");
        StringAssert.Contains(html, "<ul><li>Item</li></ul>");
        // The allowlist of the core adds rel="noopener noreferrer" to each link.
        StringAssert.Contains(html, "href=\"https://example.com/\"");
        StringAssert.Contains(html, ">Site</a>");
        string text = SentText();
        StringAssert.Contains(text, "Strong plain");
        StringAssert.Contains(text, "- Item");
        StringAssert.Contains(text, "Site <https://example.com/>");
        Assert.IsFalse(text.Contains("<b>", StringComparison.Ordinal), $"The text part has HTML:\n{text}");
    }

    /// <summary>
    /// A quote and a list next to each other nest in the HTML: the quote closes before the list opens,
    /// and the list closes before the next quote opens. The text part marks the quote lines with "&gt; ".
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task QuoteAndListNest()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok");
        App.Find("Row_1_6");
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Nest";

        // Quote, then a bulleted item, then a quote again.
        App.Find("ComposeBody").Focus();
        App.Find("FormatQuote").AsButton().Invoke();
        Keyboard.Type("Said\r");
        App.Find("FormatBullets").AsButton().Invoke();
        Keyboard.Type("Point\r");
        App.Find("FormatBullets").AsButton().Invoke();
        App.Find("FormatQuote").AsButton().Invoke();
        Keyboard.Type("Again");

        App.Find("SendButton").AsButton().Invoke();

        string html = SentHtml().Replace("=3D", "=", StringComparison.Ordinal);
        int said    = html.IndexOf("Said", StringComparison.Ordinal);
        int close   = html.IndexOf("</blockquote>", said, StringComparison.Ordinal);
        int list    = html.IndexOf("<ul>", said, StringComparison.Ordinal);
        int point   = html.IndexOf("<li>Point</li></ul>", said, StringComparison.Ordinal);
        int again   = html.IndexOf("<blockquote", point, StringComparison.Ordinal);
        Assert.IsTrue(said >= 0 && close > said && list > close && point > list && again > point, $"The HTML part is:\n{html}");
        string text = SentText();
        StringAssert.Contains(text, "> Said");
        StringAssert.Contains(text, "- Point");
        StringAssert.Contains(text, "> Again");
    }

    /// <summary>
    /// Compose feedback: in a bulleted list, Tab moves an item one level in, and Enter in an empty item goes one level
    /// out, then out of the list. The HTML part nests the lists as Gmail does, and the text part indents the inner item.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task BulletedListNestsAndEnds()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok");
        App.Find("Row_1_6");
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Bullets";

        App.Find("ComposeBody").Focus();
        App.Find("FormatBullets").AsButton().Invoke();
        Keyboard.Type("One");
        App.Type(VirtualKeyShort.RETURN);
        App.Type(VirtualKeyShort.TAB);
        Keyboard.Type("Two");
        App.Type(VirtualKeyShort.RETURN);
        App.Type(VirtualKeyShort.RETURN);
        Keyboard.Type("Three");
        App.Type(VirtualKeyShort.RETURN);
        App.Type(VirtualKeyShort.RETURN);
        Keyboard.Type("After");
        Assert.AreEqual("ComposeBody", App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault, "Tab left the list item.");

        App.Find("SendButton").AsButton().Invoke();

        string html = SentHtml().Replace("=3D", "=", StringComparison.Ordinal);
        StringAssert.Contains(html, "<ul><li>One</li><ul><li>Two</li></ul><li>Three</li></ul><div>After</div>");
        string text = SentText();
        int one   = text.IndexOf("- One", StringComparison.Ordinal);
        int two   = text.IndexOf("  - Two", StringComparison.Ordinal);
        int three = text.IndexOf("- Three", StringComparison.Ordinal);
        int after = text.IndexOf("After", StringComparison.Ordinal);
        Assert.IsTrue(one >= 0 && one < two && two < three && three < after, $"The text part is:\n{text}");
    }

    /// <summary>
    /// Compose feedback: in a numbered list, Tab moves an item one level in and Shift+Tab one level out again. Each level
    /// counts on its own.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task NumberedListIndentsAndOutdents()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok");
        App.Find("Row_1_6");
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Numbers";

        App.Find("ComposeBody").Focus();
        App.Find("FormatNumbers").AsButton().Invoke();
        Keyboard.Type("A");
        App.Type(VirtualKeyShort.RETURN);
        App.Type(VirtualKeyShort.TAB);
        Keyboard.Type("B");
        App.Type(VirtualKeyShort.RETURN);
        App.TypeSimultaneously(VirtualKeyShort.SHIFT, VirtualKeyShort.TAB);
        Keyboard.Type("C");

        App.Find("SendButton").AsButton().Invoke();

        string html = SentHtml().Replace("=3D", "=", StringComparison.Ordinal);
        StringAssert.Contains(html, "<ol><li>A</li><ol><li>B</li></ol><li>C</li></ol>");
        string text = SentText();
        int a     = text.IndexOf("1. A", StringComparison.Ordinal);
        int b     = text.IndexOf("  1. B", StringComparison.Ordinal);
        int c     = text.IndexOf("2. C", StringComparison.Ordinal);
        Assert.IsTrue(a >= 0 && a < b && b < c, $"The text part is:\n{text}");
    }

    /// <summary>
    /// Compose feedback: under the format bar, the body is one scroll region. Many typed lines grow the editor inside
    /// it: the dock shows one vertical scroll bar, the one of the body, and it follows the caret down to the last line.
    /// </summary>
    [TestMethod]
    public void BodyIsOneScrollRegion()
    {
        App.Find("TopBar.Compose").AsButton().Invoke();
        AutomationElement dock = App.Find("ComposeDock");
        App.Find("ComposeBody").Focus();
        for (int i = 0; i < 40; i++)
        {
            Keyboard.Type("Line " + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            App.Type(VirtualKeyShort.RETURN);
        }

        Keyboard.Type("Last line");
        AutomationElement scroll = App.Find("ComposeBodyScroll");
        AppDriver.WaitUntil(() => App.BodyText().EndsWith("Last line", StringComparison.Ordinal) && scroll.Patterns.Scroll.Pattern.VerticalScrollPercent.Value > 95,
            AppDriver.DefaultTimeout, () => $"The caret line is out of view: the body is at {scroll.Patterns.Scroll.Pattern.VerticalScrollPercent.Value}%, text '{App.BodyText()}'.");

        AutomationElement[] bars = [.. dock.FindAllDescendants(cf => cf.ByControlType(ControlType.ScrollBar))
            .Where(bar => !bar.IsOffscreen && bar.BoundingRectangle.Height > bar.BoundingRectangle.Width)];
        Assert.AreEqual(1, bars.Length, $"The dock shows {bars.Length} vertical scroll bars.");
        Assert.IsTrue(scroll.Patterns.Scroll.Pattern.VerticallyScrollable.Value, "The body region does not scroll.");
        App.SetBodyText("");
    }

    /// <summary>
    /// Tab in the body moves the focus out of it, as from a text box, and types no tab.
    /// </summary>
    [TestMethod]
    public void TabLeavesBody()
    {
        App.Find("TopBar.Compose").AsButton().Invoke();
        AutomationElement body = App.Find("ComposeBody");
        body.Focus();
        Keyboard.Type("Hi");

        App.Type(VirtualKeyShort.TAB);

        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault != "ComposeBody",
            AppDriver.DefaultTimeout, () => "The focus stayed in the body.");
        Assert.AreEqual("Hi", App.BodyText(), "Tab typed into the body.");
    }

    /// <summary>
    /// A quote box that the user emptied (only white space is left) and rolled up has no toggle anymore, and the send
    /// has no quote.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task EmptyQuoteHidesToggle()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok");
        OpenReply("Row_1_6", "carol@example.com");
        App.SetBodyText("Thanks");
        App.Find("ComposeQuoteToggle").AsButton().Invoke();
        App.Find("ComposeQuote").AsTextBox().Text = "  \r ";

        App.Find("ComposeQuoteToggle").AsButton().Invoke();

        App.WaitForGone("ComposeQuoteToggle");
        Assert.IsNull(App.TryFind("ComposeQuote"), "The empty quote box shows.");
        App.Find("SendButton").AsButton().Invoke();
        string text = SentText();
        Assert.IsFalse(text.Contains(" wrote:", StringComparison.Ordinal), $"The send has a quote:\n{text}");
    }

    /// <summary>
    /// Pop out keeps the quote: rolled up stays rolled up, and a shown, changed quote shows with the change.
    /// </summary>
    [TestMethod]
    public void PopOutKeepsQuoteState()
    {
        _ = App.WindowHandle;
        OpenReply("Row_1_6", "carol@example.com");
        App.Find("ComposePopOut").AsButton().Invoke();
        AutomationElement window = App.Find("ComposeWindow");
        AppDriver.WaitUntil(() => window.FindFirstDescendant(cf => cf.ByAutomationId("ComposeQuoteToggle"))?.Name == "Show quoted text",
            AppDriver.DefaultTimeout, () => "The pop-out lost the rolled-up quote.");
        Assert.IsNull(window.FindFirstDescendant(cf => cf.ByAutomationId("ComposeQuote")), "The quote shows in the pop-out.");
        window.FindFirstDescendant(cf => cf.ByAutomationId("DiscardButton"))!.AsButton().Invoke();
        App.WaitForGone("ComposeWindow");

        OpenReply("Row_1_6", "carol@example.com");
        App.Find("ComposeQuoteToggle").AsButton().Invoke();
        TextBox quote = App.Find("ComposeQuote").AsTextBox();
        quote.Text    = quote.Text + "\rchanged";
        string shown  = quote.Text;
        App.Find("ComposePopOut").AsButton().Invoke();

        window = App.Find("ComposeWindow");
        Assert.AreEqual(shown, Field(window, "ComposeQuote"));
        Assert.AreEqual("Hide quoted text", window.FindFirstDescendant(cf => cf.ByAutomationId("ComposeQuoteToggle"))!.Name);
    }

    /// <summary>
    /// The edge of the dock shows against the reader in each theme: a pixel of its bottom border differs from the reader
    /// 4 px under it by at least 16 (sum of the channels). The border is <c>SurfaceStrokeColorDefaultBrush</c>, which the
    /// item status of the dock names in test runs.
    /// </summary>
    /// <param name="theme">The app theme.</param>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    [DataRow("light")]
    [DataRow("dark")]
    public async Task DockBorderIsVisible(string theme)
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--theme", theme);
        OpenReply("Row_1_6", "carol@example.com");
        string state = "";
        AppDriver.WaitUntil(() => (state = PlacedFull()).Length == 0, AppDriver.DefaultTimeout, () => state);
        App.WaitForSteadyBounds("ComposeDock");

        AutomationElement dock = App.Find("ComposeDock");
        Assert.AreEqual("Border SurfaceStrokeColorDefaultBrush", dock.Properties.ItemStatus.ValueOrDefault);
        int contrast = EdgeContrast(dock, (int)Math.Round(4 * Scale()));
        Assert.IsTrue(contrast >= 16, $"The edge differs from the reader by {contrast}.");
        App.Screenshot($"ComposeTests-dock-border-{theme}.png");
    }

    // Waits until the quote box shows text, and gives it.
    private string QuoteText()
    {
        string text = "";
        AppDriver.WaitUntil(() => (text = App.TryFind("ComposeQuote")?.AsTextBox().Text ?? "").Length > 0, AppDriver.DefaultTimeout,
            () => "The quote box shows no text.");
        return text;
    }

    // Sets the signature of account 1 in Settings, then goes back to the mail.
    private void SetSignature(string text)
    {
        App.Navigate("NavSettings");
        App.ExpandSetting("AccountExpander_1");
        AutomationElement box = App.Find("SignatureBox_1");
        box.Focus();
        box.AsTextBox().Text = text;
        App.Find("AddAccountButton").Focus();
        App.Navigate("NavSmart");
        App.WaitForGone("Settings.Scroller");
    }

    /// <summary>
    /// "Send emails by default from" set to <c>work@example.com</c> gives a new message from that account, in All
    /// accounts and with the filter on <c>me@example.com</c>.
    /// </summary>
    [TestMethod]
    public void NewMessageUsesChosenAccount()
    {
        PickDefaultFrom("work@example.com");

        App.Navigate("NavAccountAll");
        NewMessageFrom("work@example.com");

        App.Navigate("NavAccount_1");
        App.WaitForGone("Row_2_1");
        NewMessageFrom("work@example.com");
    }

    /// <summary>
    /// With "Last used" (the default), a new message comes from the filtered account while nothing was sent, then
    /// from the account of the last send.
    /// </summary>
    [TestMethod]
    public void NewMessageUsesLastUsed()
    {
        App.Navigate("NavAccount_1");
        App.WaitForGone("Row_2_1");
        NewMessageFrom("me@example.com", discard: false);

        App.Find("ComposeFrom").AsComboBox().Select("work@example.com");
        WaitForFrom("work@example.com");
        App.Find("ComposeTo").AsTextBox().Text = "carol@example.com";
        App.Find("SendButton").AsButton().Invoke();
        App.WaitForGone("ComposeDock");

        NewMessageFrom("work@example.com");
    }

    /// <summary>
    /// A reply keeps the account that got the mail, whatever "Send emails by default from" says.
    /// </summary>
    [TestMethod]
    public void ReplyKeepsReceivingAccount()
    {
        PickDefaultFrom("work@example.com");

        OpenReply("Row_1_6", "carol@example.com");

        WaitForFrom("me@example.com");
    }

    // Picks an account in "Send emails by default from", waits until app.json keeps it, and goes back to the mail.
    private void PickDefaultFrom(string email)
    {
        App.Navigate("NavSettings");
        AutomationElement from = App.Find("DefaultFrom");
        AppDriver.WaitUntil(() => from.IsEnabled, AppDriver.DefaultTimeout, () => "The setting did not load.");
        from.AsComboBox().Select(email);
        AppDriver.WaitUntil(() => App.AppJson().Contains($"\"default_from\":\"{email}\"", StringComparison.Ordinal),
            AppDriver.DefaultTimeout, () => "app.json does not keep the account.");
        App.Navigate("NavSmart");
        App.WaitForGone("Settings.Scroller");
    }

    // Opens a new message with New message and checks its From. Then Discard closes the empty draft.
    private void NewMessageFrom(string email, bool discard = true)
    {
        App.Find("TopBar.Compose").AsButton().Invoke();
        WaitForFrom(email);
        if (discard)
        {
            App.Find("DiscardButton").AsButton().Invoke();
            App.WaitForGone("ComposeDock");
        }
    }

    // The selected item of the From picker.
    private void WaitForFrom(string email)
    {
        string shown = "";
        AppDriver.WaitUntil(() =>
        {
            AutomationElement[] selected = App.Find("ComposeFrom").Patterns.Selection.Pattern.Selection.ValueOrDefault ?? [];
            shown                        = selected.Length > 0 ? selected[0].Name : "";
            return shown == email;
        }, AppDriver.DefaultTimeout, () => $"From shows '{shown}', not '{email}'.");
    }

    // The text part of the message that the last send would give to SMTP, from accounts/1/sent.eml: the text before the
    // HTML part.
    private string SentText()
    {
        string raw = SentMessage();
        return raw[..raw.IndexOf("text/html", StringComparison.Ordinal)];
    }

    // The HTML part of the last send, from accounts/1/sent.eml.
    private string SentHtml()
    {
        string raw = SentMessage();
        return raw[raw.IndexOf("text/html", StringComparison.Ordinal)..];
    }

    // The whole message of the last send, with the soft line breaks of quoted-printable taken out.
    private string SentMessage()
    {
        string file = Path.Combine(App.DataDir, "accounts", "1", "sent.eml");
        AppDriver.WaitUntil(() => File.Exists(file), AppDriver.DefaultTimeout, () => "No send.");
        string raw = "";
        AppDriver.WaitUntil(() =>
        {
            try
            {
                raw = File.ReadAllText(file);
                return raw.Contains("text/html", StringComparison.Ordinal);
            }
            catch (IOException)
            {
                return false;
            }
        }, AppDriver.DefaultTimeout, () => "sent.eml is not complete.");
        return raw.Replace("=\r\n", "", StringComparison.Ordinal);
    }

    // The largest difference (sum of the channels) between a pixel of the bottom border of the dock and the reader
    // `outside` pixels under the border, at the middle of the dock. The thread reads the bounds per monitor DPI aware,
    // so they match the capture.
    private static int EdgeContrast(AutomationElement element, int outside)
    {
        nint old = SetThreadDpiAwarenessContext(-4);
        try
        {
            Rectangle dock = element.BoundingRectangle;
            int x          = dock.Left + (dock.Width / 2);
            using FlaUI.Core.Capturing.CaptureImage image = FlaUI.Core.Capturing.Capture.Rectangle(new Rectangle(x, dock.Bottom - 3, 1, outside + 4));
            Bitmap pixels = image.Bitmap;
            Color reader  = pixels.GetPixel(0, pixels.Height - 1);
            int best      = 0;
            for (int y = 0; y < 4; y++)
            {
                Color pixel = pixels.GetPixel(0, y);
                best = Math.Max(best, Math.Abs(pixel.R - reader.R) + Math.Abs(pixel.G - reader.G) + Math.Abs(pixel.B - reader.B));
            }

            return best;
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(old);
        }
    }

    /// <summary>
    /// The From value lines up with the values of To and Subject: the same left edge and the same height. It shows the
    /// address only, with no account dot. In the dark theme, for the screenshot.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task FromValueAlignsWithToAndSubject()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--theme", "dark");
        OpenReply("Row_1_6", "carol@example.com");
        App.Screenshot("ComposeTests-dock.png");

        // The bounds of a ComboBox in UI Automation include its template margins, so the test reads the drawn text: the
        // left edge of the first glyph, and the middle of each row.
        Rectangle from    = App.Find("ComposeFrom").BoundingRectangle;
        Rectangle to      = App.Find("ComposeTo").BoundingRectangle;
        Rectangle subject = App.Find("ComposeSubject").BoundingRectangle;
        int fromInk       = InkLeft("ComposeFrom");
        int toInk         = InkLeft("ComposeTo");
        int subjectInk    = InkLeft("ComposeSubject");
        Assert.AreEqual(toInk, fromInk, 2, $"From text at {fromInk}, To text at {toInk}.");
        Assert.AreEqual(subjectInk, fromInk, 2, $"From text at {fromInk}, Subject text at {subjectInk}.");
        double Middle(Rectangle r) => r.Top + (r.Height / 2.0);
        Assert.AreEqual(Middle(subject) - Middle(to), Middle(to) - Middle(from), 1.5, $"From {from}, To {to}, Subject {subject}: the rows differ.");
        Assert.IsFalse(App.Find("ComposeFrom").FindAllDescendants().Any(e => (e.Properties.Name.ValueOrDefault ?? "").Contains('\uE91F', StringComparison.Ordinal)),
            "The From box has the account dot.");
    }

    /// <summary>
    /// One compose at a time: New message over a changed reply saves the reply without a question and opens the new
    /// message. Drafts then lists the reply.
    /// </summary>
    [TestMethod]
    public void OneComposeAtATime()
    {
        OpenReply("Row_1_6", "carol@example.com");
        App.SetBodyText("Half a thought");
        App.Navigate("NavDone");
        App.WaitForGone("ReaderSubject");

        App.Find("TopBar.Compose").AsButton().Invoke();

        AppDriver.WaitUntil(() => App.TryFind("ComposeDock")?.Name == "New message", AppDriver.DefaultTimeout,
            () => $"The dock is '{App.TryFind("ComposeDock")?.Name}'.");
        Assert.IsNull(App.TryFind("DiscardDialog"), "The new message asked about the reply.");
        Assert.AreEqual("", App.Find("ComposeSubject").AsTextBox().Text);
        App.Navigate("NavDrafts");
        AppDriver.WaitUntil(() => App.MainWindow.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem))
                .Any(row => (row.Properties.Name.ValueOrDefault ?? "").StartsWith("To: Carol White, Re: Trip photos", StringComparison.Ordinal)),
            AppDriver.DefaultTimeout, () => "Drafts does not list the reply.");
    }

    /// <summary>
    /// Esc in the dock closes it.
    /// </summary>
    [TestMethod]
    public void EscClosesDock()
    {
        OpenReply("Row_1_6", "carol@example.com");
        App.Find("ComposeBody").Focus();

        App.Type(VirtualKeyShort.ESCAPE);

        App.WaitForGone("ComposeDock");
        App.Find("ReaderSubject");
    }

    /// <summary>
    /// A Send that waits for a slow save sends nothing when a sign-out closes its draft. The next compose has Send and
    /// Discard on.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task SendClosedDuringSaveKeepsButtons()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--save-delay", "15000");
        App.Find("Row_1_6");
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Slow save";

        // The autosave starts 2 s after the last change, then waits 15 s.
        // slopwatch-ignore: SW004 The 2 s autosave delay must pass so the Send waits on a running save; the app exposes no started signal.
        Thread.Sleep(3500);
        App.Find("SendButton").AsButton().Invoke();
        DateTime sent = DateTime.UtcNow;

        App.Navigate("NavSettings");
        App.ExpandSetting("AccountExpander_1");
        App.Find("SignOutButton_1").AsButton().Invoke();
        AutomationElement dialog  = App.Find("SignOutDialog");
        AutomationElement? button = null;
        AppDriver.WaitUntil(() => (button = dialog.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByName("Sign out")))) is not null,
            AppDriver.DefaultTimeout, () => "The dialog has no Sign out button.");
        button!.AsButton().Invoke();
        App.WaitForGone("AccountEmail_1");
        Assert.IsTrue(DateTime.UtcNow - sent < TimeSpan.FromSeconds(13), "The sign-out came after the save.");

        // The save and the Send end: a send of the closed draft would come with the end of the save.
        string sendFile = Path.Combine(App.DataDir, "send.txt");
        AppDriver.AssertHolds(() => !File.Exists(sendFile), TimeSpan.FromSeconds(17) - (DateTime.UtcNow - sent), () => "The closed draft was sent.");
        App.Navigate("NavSmart");
        App.Find("TopBar.Compose").AsButton().Invoke();

        Assert.IsTrue(App.Find("SendButton").IsEnabled, "Send stays off.");
        Assert.IsTrue(App.Find("DiscardButton").IsEnabled, "Discard stays off.");
        Assert.IsFalse(File.Exists(sendFile), "The closed draft was sent.");
    }

    /// <summary>
    /// Pop out and From are off while a send runs, so a click on Pop out does nothing: no pop-out window opens and the
    /// message goes once.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task PopOutDuringSendDoesNotSendTwice()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok", "--action-delay", "4000");
        App.Find("Row_1_6");
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Once";
        App.Find("SendButton").AsButton().Invoke();

        AutomationElement popOut = App.Find("ComposePopOut");
        AppDriver.WaitUntil(() => !popOut.IsEnabled, AppDriver.DefaultTimeout, () => "Pop out stays on during the send.");
        Assert.IsFalse(App.Find("ComposeFrom").IsEnabled, "From stays on during the send.");
        Rectangle box = popOut.BoundingRectangle;
        App.Click(new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2)));

        App.WaitForGone("ComposeDock");
        AppDriver.AssertHolds(() => App.TryFind("ComposeWindow") is null, TimeSpan.FromSeconds(1), () => "Pop out opened a window during the send.");
        string[] sends = File.ReadAllLines(Path.Combine(App.DataDir, "send.txt"));
        Assert.AreEqual(1, sends.Length, $"send.txt has {string.Join(" | ", sends)}.");
    }

    /// <summary>
    /// A bad address shows an error that names it, and nothing goes to the core.
    /// </summary>
    [TestMethod]
    public void InvalidAddressBlocksSend()
    {
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com; not-an-address";
        App.Find("ComposeSubject").AsTextBox().Text = "Hello";

        App.Find("SendButton").AsButton().Invoke();

        string error = App.WaitForText("ComposeError");
        StringAssert.Contains(error, "not-an-address");
        Assert.IsFalse(error.Contains("Gmail", StringComparison.Ordinal), $"The send reached the core: {error}");
        Assert.AreEqual("carol@example.com; not-an-address", App.Find("ComposeTo").AsTextBox().Text);
        DiscardChangedDraft();
    }

    /// <summary>
    /// Ctrl+Enter in the body runs Send: a bad address gives its error, so the test can see the run, and the key adds
    /// no new line to the text. With a good address Ctrl+Enter sends, and the dock closes.
    /// </summary>
    [TestMethod]
    public void CtrlEnterRunsSend()
    {
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text   = "bad";
        App.SetBodyText("See you at noon.");
        App.Find("ComposeBody").Focus();
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.RETURN);

        AppDriver.WaitUntil(() => App.TryFind("ComposeError")?.Name == "Check this address: bad", AppDriver.DefaultTimeout,
            () => $"The error is '{App.TryFind("ComposeError")?.Name}'.");
        Assert.AreEqual("See you at noon.", App.BodyText());

        App.Find("ComposeTo").AsTextBox().Text = "Carol White <carol@example.com>";
        App.Find("ComposeBody").Focus();
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.RETURN);
        App.WaitForGone("ComposeDock");
    }

    /// <summary>
    /// Send closes the dock at once, and the toast "Message Sent" shows with the countdown ring and Undo, in the
    /// light and the dark theme. It stays for the whole hold (4 s here, longer than the 3 s of other toasts), then the
    /// message goes (<c>sent.eml</c>) and the toast closes.
    /// </summary>
    /// <param name="theme">The app theme.</param>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    [DataRow("light")]
    [DataRow("dark")]
    public async Task SendClosesAtOnceAndShowsToast(string theme)
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok", "--send-hold-ms", "4500", "--theme", theme);
        App.Find("Row_1_6");
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text      = "carol@example.com";
        App.Find("ComposeSubject").AsTextBox().Text = "Lunch";
        App.SetBodyText("Noon?");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        App.Find("SendButton").AsButton().Invoke();

        App.WaitForGone("ComposeDock");
        Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(2), $"The dock closed after {clock.Elapsed.TotalSeconds:0.0} s.");
        Assert.AreEqual("Message Sent", App.WaitForText("UndoToast"));
        AutomationElement undo = App.Find("UndoButton");
        Assert.AreEqual("Undo", undo.Name);
        App.Find("UndoCountdown");
        Assert.IsFalse(File.Exists(SentFile()), "The message went before the hold ended.");
        App.Screenshot($"ComposeTests-send-toast-{theme}.png");

        AppDriver.AssertHolds(() => App.TryFind("UndoToast") is not null, TimeSpan.FromSeconds(Math.Max(0, 3.6 - clock.Elapsed.TotalSeconds)),
            () => $"The send toast closed after {clock.Elapsed.TotalSeconds:0.0} s, within the 3 s of other toasts.");
        AppDriver.WaitUntil(() => File.Exists(SentFile()), AppDriver.DefaultTimeout, () => "The message did not go.");
        App.WaitForGone("UndoToast");
    }

    /// <summary>
    /// Offline, the held message cannot go: the toast says it waits, with no Undo.
    /// </summary>
    [TestMethod]
    public void SendFailedNetworkToast()
    {
        App.Find("TopBar.Compose").AsButton().Invoke();
        App.Find("ComposeTo").AsTextBox().Text   = "Carol White <carol@example.com>";
        App.SetBodyText("See you at noon.");

        App.Find("SendButton").AsButton().Invoke();

        App.WaitForGone("ComposeDock");
        AppDriver.WaitUntil(() => App.TryFind("UndoToast")?.Name == "Not sent yet. Leaf Mail will send it when you're back online.", AppDriver.DefaultTimeout,
            () => $"The toast is '{App.TryFind("UndoToast")?.Name}'.");
        Assert.IsNull(App.TryFind("UndoButton"), "The toast has Undo.");
        Assert.IsNull(App.TryFind("UndoCountdown"), "The toast has the countdown.");
    }

    /// <summary>
    /// Send in the pop-out window closes the window, and the main window shows the send toast.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task PopOutSendShowsToast()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-hold-ms", "6000");
        App.Find("Row_1_6");
        OpenReply("Row_1_6", "carol@example.com");
        App.SetBodyText("From the window");
        App.Find("ComposePopOut").AsButton().Invoke();
        AutomationElement window = App.Find("ComposeWindow");

        window.FindFirstDescendant(cf => cf.ByAutomationId("SendButton"))!.AsButton().Invoke();

        App.WaitForGone("ComposeWindow");
        Assert.AreEqual("Message Sent", App.WaitForText("UndoToast"));
        App.Find("UndoCountdown");
    }

    // The message that SMTP would get from account 1.
    private string SentFile() => Path.Combine(App.DataDir, "accounts", "1", "sent.eml");

    /// <summary>
    /// A forward of the mail of Dave shows its file as a chip with the name and the size, with no note, and the sent
    /// forward has the file. A reply has no chip. Takes the screenshots of the chips in light and dark.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ForwardShowsAttachmentChips()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app         = AppDriver.Start(true, null, "--send-ok", "--theme", theme);
            double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
            App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
            ForwardDave();
            AutomationElement chip = App.Find("ComposeAttachment_0");
            StringAssert.StartsWith(chip.Name, "report.pdf, ");
            Assert.IsNull(App.TryFind("ForwardNote"), "The forward note still shows.");
            App.Screenshot($"task-6-forward-chips-{theme}.png");
        }

        App.Find("ComposeTo").AsTextBox().Text = "bob@example.com";
        App.Find("SendButton").AsButton().Invoke();
        string sent = SentMessage();
        StringAssert.Contains(sent, "filename=\"report.pdf\"");
        StringAssert.Contains(sent, "multipart/mixed");

        await App.DisposeAsync();
        _app = AppDriver.Start(true, null);
        App.Find("Row_1_7").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        App.Find("TopBar.Reply").AsButton().Invoke();
        AppDriver.WaitUntil(() => App.TryFind("ComposeTo")?.AsTextBox().Text == "dave@example.com", AppDriver.DefaultTimeout,
            () => $"To is '{App.TryFind("ComposeTo")?.AsTextBox().Text}'.");
        Assert.IsNull(App.TryFind("ComposeAttachment_0"), "A reply has the file.");
    }

    /// <summary>
    /// The remove button of a chip drops the file, and the sent forward has no file.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task RemoveAttachmentDropsIt()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-ok");
        ForwardDave();
        App.Find("RemoveAttachment_0").AsButton().Invoke();
        App.WaitForGone("ComposeAttachment_0");

        App.Find("ComposeTo").AsTextBox().Text = "bob@example.com";
        App.Find("SendButton").AsButton().Invoke();
        Assert.IsFalse(SentMessage().Contains("report.pdf", StringComparison.Ordinal), "The removed file was sent.");
    }

    // Opens the mail of Dave (row 1_7, with report.pdf) and forwards it.
    private void ForwardDave()
    {
        App.Find("Row_1_7").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        App.Find("TopBar.Forward").AsButton().Invoke();
        App.Find("ComposeAttachment_0");
    }

    // Discards a changed draft through its dialog, so the cleanup closes the app the normal way.
    private void DiscardChangedDraft()
    {
        App.Find("DiscardButton").AsButton().Invoke();
        DialogButton("DiscardDialog", "Discard").Invoke();
        App.WaitForGone("ComposeTo");
    }

    // Opens a row in the reader, then Reply, and waits for the prefilled To.
    private void OpenReply(string rowId, string to)
    {
        App.Find(rowId).Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        App.Find("ReaderReply").AsButton().Invoke();
        AppDriver.WaitUntil(() => App.TryFind("ComposeTo")?.AsTextBox().Text == to, AppDriver.DefaultTimeout,
            () => $"To is '{App.TryFind("ComposeTo")?.AsTextBox().Text}'.");
    }

    // Effective pixels per physical pixel: the top bar buttons are 32 epx wide.
    private double Scale() => App.Find("TopBar.Reply").BoundingRectangle.Width / 32.0;

    // Checks the full dock. Height: 600 epx, or less so that it stays 16 epx under the 56 epx top bar. Width in the
    // split view: 560 epx, or the reader column less 32 while that is at least 360; there the dock stays 120 epx
    // under the top bar. Else 560, or the island less 32.
    private string PlacedFull()
    {
        double scale  = Scale();
        SizeF island  = IslandEpx();
        double height = Math.Min(600, island.Height - 56 - 32);
        double width  = Math.Min(560, island.Width - 32);
        if (App.TryFind("Main.ReaderColumn") is { } column && (column.BoundingRectangle.Width / scale) - 32 >= 360)
        {
            width  = Math.Min(560, (column.BoundingRectangle.Width / scale) - 32);
            height = Math.Min(600, island.Height - 56 - 136);
        }

        return Placed(width, height);
    }

    // The size of the island in effective pixels.
    private SizeF IslandEpx()
    {
        Rectangle island = App.Find("Main.Island").BoundingRectangle;
        return new SizeF((float)(island.Width / Scale()), (float)(island.Height / Scale()));
    }

    // Checks the dock: at the bottom right of the island, 16 epx in, with the given size in effective pixels. Gives
    // "" when it holds, or what is wrong.
    private string Placed(double width, double height)
    {
        double scale     = Scale();
        Rectangle island = App.Find("Main.Island").BoundingRectangle;
        Rectangle dock   = App.Find("ComposeDock").BoundingRectangle;
        bool right       = Math.Abs((island.Right - dock.Right) / scale - 16) <= 2;
        bool bottom      = Math.Abs((island.Bottom - dock.Bottom) / scale - 16) <= 2;
        bool size        = Math.Abs(dock.Width / scale - width) <= 3 && Math.Abs(dock.Height / scale - height) <= 3;
        return right && bottom && size ? "" : $"The dock is {dock}, the island {island}, the scale {scale}; expected {width} x {height} epx.";
    }

    // The x of the leftmost drawn pixel of the text in a field, in physical screen pixels. The thread reads the bounds
    // per monitor DPI aware, so they match the capture.
    private int InkLeft(string automationId)
    {
        nint old = SetThreadDpiAwarenessContext(-4);
        try
        {
            Rectangle field = App.Find(automationId).BoundingRectangle;
            using FlaUI.Core.Capturing.CaptureImage image = FlaUI.Core.Capturing.Capture.Rectangle(field);
            Bitmap pixels = image.Bitmap;
            int y0        = pixels.Height / 4;
            int y1        = pixels.Height * 3 / 4;
            Color fill    = pixels.GetPixel(pixels.Width - 1, pixels.Height / 2);
            for (int x = 0; x < pixels.Width; x++)
            {
                for (int y = y0; y < y1; y++)
                {
                    Color pixel = pixels.GetPixel(x, y);
                    if (Math.Abs(pixel.R - fill.R) + Math.Abs(pixel.G - fill.G) + Math.Abs(pixel.B - fill.B) > 120)
                    {
                        return field.Left + x;
                    }
                }
            }

            return -1;
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(old);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    private static string Field(AutomationElement window, string automationId) =>
        automationId == "ComposeBody"
            ? AppDriver.BodyText(window.FindFirstDescendant(cf => cf.ByAutomationId(automationId))!)
            : window.FindFirstDescendant(cf => cf.ByAutomationId(automationId))!.AsTextBox().Text;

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
