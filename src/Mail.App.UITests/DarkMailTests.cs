using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// Dark mode for emails: in the dark theme, HTML mail shows with dark colors on the dark paper. A sun/moon button in
/// the toolbar switches the open conversation to its original colors, and Settings turns the feature off.
/// </summary>
/// <remarks>
/// Message IDs of the seed: 3 Bob (HTML with a table), 10 Weekly News (HTML newsletter). Account 2 message 3 "Site
/// launch" (label Work/Clients) is HTML mail that is dark by itself. With <c>--seed-reader</c>, Row_1_20 "Design
/// review" is a thread of two light HTML messages, 19 and 20.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class DarkMailTests
{
    // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
    private const nint PerMonitorAwareV2 = -4;

    private AppDriver? _app;

    private AppDriver App => _app!;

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
    /// In the dark theme, the HTML mail of Bob shows dark colors. It has no background of its own, so its paper is
    /// transparent and shows the card.
    /// Takes the screenshots of dark mail: Bob, the newsletter and mail that is dark by itself.
    /// </summary>
    [TestMethod]
    public void DarkThemeShowsDarkPaper()
    {
        Start("dark");
        Open("Row_1_3");

        WaitForColors("MailCanvas_3", "dark");
        string failure = "";
        AppDriver.WaitUntil(() => (failure = DpiAware(() => CheckPaperIsCard("MailCanvas_3", "MessageCard_3"))).Length == 0, AppDriver.DefaultTimeout, () => failure);
        App.Find("TopBar.DarkToggle");
        App.Screenshot("DarkMailTests-dark-mail.png");
        App.Screenshot("DarkMailTests-dark-logo.png");

        OpenNewsletter();
        WaitForColors("MailCanvas_10", "dark");
        App.Screenshot("DarkMailTests-dark-newsletter.png");
    }

    /// <summary>
    /// Mail that is dark by itself keeps its colors in the dark theme, and has no sun/moon button.
    /// </summary>
    [TestMethod]
    public void AlreadyDarkMailKeepsItsColors()
    {
        Start("dark");
        App.Navigate("NavLabel_Work/Clients");
        Open("Row_2_3");

        WaitForColors("MailCanvas_3", "original");
        Assert.IsFalse(Shows("TopBar.DarkToggle"), "Mail that is dark by itself has the sun/moon button.");
        App.Screenshot("DarkMailTests-already-dark.png");
    }

    /// <summary>
    /// The sun/moon button switches the open conversation to original colors and back. Another conversation stays
    /// dark, and the choice ends when the conversation closes.
    /// </summary>
    [TestMethod]
    public void ShowOriginalColorsEndsWithConversation()
    {
        Start("dark");
        Open("Row_1_3");
        WaitForColors("MailCanvas_3", "dark");

        AutomationElement toggle = App.Find("TopBar.DarkToggle");
        Assert.AreEqual("Show original colors", toggle.Name);
        toggle.Patterns.Invoke.Pattern.Invoke();

        WaitForColors("MailCanvas_3", "original");
        AppDriver.WaitUntil(() => App.TryFind("TopBar.DarkToggle")?.Name == "Show dark colors", AppDriver.DefaultTimeout,
            () => $"The button is '{App.TryFind("TopBar.DarkToggle")?.Name}'.");
        string failure = "";
        AppDriver.WaitUntil(() => (failure = DpiAware(() => CheckPaper("MailCanvas_3", Color.White))).Length == 0, AppDriver.DefaultTimeout, () => failure);
        App.Screenshot("DarkMailTests-original.png");

        App.Find("TopBar.DarkToggle").Patterns.Invoke.Pattern.Invoke();
        WaitForColors("MailCanvas_3", "dark");
        App.Find("TopBar.DarkToggle").Patterns.Invoke.Pattern.Invoke();
        WaitForColors("MailCanvas_3", "original");

        // Another message is still dark. Bob opens again with dark colors.
        OpenNewsletter();
        WaitForColors("MailCanvas_10", "dark");
        App.Find("Main.Search").FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit))!.Patterns.Value.Pattern.SetValue("Contract review");
        App.WaitForGone("Row_1_10");
        Open("Row_1_3");
        WaitForColors("MailCanvas_3", "dark");
    }

    /// <summary>
    /// With "Dark mode for emails" off, the mail shows original colors and the sun/moon button hides.
    /// </summary>
    [TestMethod]
    public void SettingOffKeepsOriginal()
    {
        Start("dark");
        Open("Row_1_3");
        WaitForColors("MailCanvas_3", "dark");

        App.Navigate("NavSettings");
        AutomationElement setting = App.Find("Settings.DarkMail");
        AppDriver.WaitUntil(() => setting.IsEnabled && setting.Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.On, AppDriver.DefaultTimeout,
            () => "The setting is not on by default.");
        setting.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
        App.Screenshot("DarkMailTests-settings-dark.png");
        setting.Patterns.Toggle.Pattern.Toggle();
        App.GoBack();

        // Back shows the Smart Inbox with no open conversation, and Bob's row still selected.
        Open("Row_1_6");
        App.Find("MailText_6");
        Open("Row_1_3");
        WaitForColors("MailCanvas_3", "original");
        Assert.IsFalse(Shows("TopBar.DarkToggle"), "The sun/moon button shows with the setting off.");
        Assert.AreEqual(false, JsonBool(App.AppJson(), "dark_mail"));
    }

    /// <summary>
    /// In the light theme, HTML mail has its original colors on transparent paper that shows the card, and no sun/moon
    /// button.
    /// </summary>
    [TestMethod]
    public void LightThemeHasNoToggle()
    {
        Start("light");
        Open("Row_1_3");

        WaitForColors("MailCanvas_3", "original");
        Assert.IsFalse(Shows("TopBar.DarkToggle"), "The sun/moon button shows in the light theme.");
        string failure = "";
        AppDriver.WaitUntil(() => (failure = DpiAware(() => CheckPaperIsCard("MailCanvas_3", "MessageCard_3"))).Length == 0, AppDriver.DefaultTimeout, () => failure);

        App.Navigate("NavSettings");
        AutomationElement setting = App.Find("Settings.DarkMail");
        AppDriver.WaitUntil(() => setting.IsEnabled, AppDriver.DefaultTimeout, () => "The setting does not load.");
        setting.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
        App.Screenshot("DarkMailTests-settings-light.png");
    }

    /// <summary>
    /// The setting turns off while a mail is open: the open mail shows its original colors at once and the sun/moon
    /// button hides. On again, the mail is dark again.
    /// </summary>
    [TestMethod]
    public void SettingChangeRedrawsOpenMail()
    {
        Start("dark");
        Open("Row_1_3");
        WaitForColors("MailCanvas_3", "dark");

        // Test hook: Ctrl+Shift+F11 sets the setting off or on in the app, as the switch in Settings does.
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.SHIFT, VirtualKeyShort.F11);
        WaitForColors("MailCanvas_3", "original");
        AppDriver.WaitUntil(() => !Shows("TopBar.DarkToggle"), AppDriver.DefaultTimeout, () => "The sun/moon button still shows.");

        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.SHIFT, VirtualKeyShort.F11);
        WaitForColors("MailCanvas_3", "dark");
        App.Find("TopBar.DarkToggle");
    }

    /// <summary>
    /// The sun/moon button sits in the toolbar between Report spam and More, and the message header has none.
    /// </summary>
    [TestMethod]
    public void DarkToggleIsInToolbar()
    {
        Start("dark");
        Open("Row_1_3");
        WaitForColors("MailCanvas_3", "dark");

        AutomationElement toggle = App.Find("TopBar.DarkToggle");
        Rectangle box            = toggle.BoundingRectangle;
        Rectangle spam           = App.Find("TopBar.Spam").BoundingRectangle;
        Rectangle more           = App.Find("TopBar.More").BoundingRectangle;
        Assert.IsTrue(box.Left > spam.Right - 1 && box.Right < more.Left + 1, $"The button {box} is not between Spam {spam} and More {more}.");
        Assert.AreEqual("Show original colors", toggle.Name);
        Assert.IsFalse(App.MainWindow.FindAllDescendants().Any(element => (element.Properties.AutomationId.ValueOrDefault ?? "").StartsWith("DarkToggle_", StringComparison.Ordinal)),
            "A message header still has its own sun/moon button.");
    }

    /// <summary>
    /// One click on the sun/moon button switches every open message of the conversation to its original colors,
    /// and the next click switches them all back to dark.
    /// </summary>
    [TestMethod]
    public void DarkToggleSwitchesWholeThread()
    {
        Start("dark", "--seed-reader");
        Open("Row_1_20");
        WaitForColors("MailCanvas_20", "dark");
        App.Find("MessageExpand_19").Patterns.Invoke.Pattern.Invoke();
        WaitForColors("MailCanvas_19", "dark");

        ClickToggle();
        WaitForColors("MailCanvas_19", "original");
        WaitForColors("MailCanvas_20", "original");
        string failure = "";
        AppDriver.WaitUntil(() => (failure = DpiAware(() => CheckPaper("MailCanvas_19", Color.White, 6) + CheckPaper("MailCanvas_20", Color.White, 6))).Length == 0,
            AppDriver.DefaultTimeout, () => failure);
        AppDriver.WaitUntil(() => App.TryFind("TopBar.DarkToggle")?.Name == "Show dark colors", AppDriver.DefaultTimeout,
            () => $"The button is '{App.TryFind("TopBar.DarkToggle")?.Name}'.");

        ClickToggle();
        WaitForColors("MailCanvas_19", "dark");
        WaitForColors("MailCanvas_20", "dark");
        AppDriver.WaitUntil(() => (failure = DpiAware(() => CheckPaperIsCard("MailCanvas_19", "MessageCard_19") + CheckPaperIsCard("MailCanvas_20", "MessageCard_20"))).Length == 0,
            AppDriver.DefaultTimeout, () => failure);
    }

    /// <summary>
    /// With the roll-up: a message that expands after a click on the sun/moon button takes the colors of the
    /// button. A collapsed message does not count, so the button hides when no open message can switch.
    /// </summary>
    [TestMethod]
    public void MessageExpandedAfterToggleTakesItsColors()
    {
        Start("dark", "--seed-reader");
        Open("Row_1_20");
        WaitForColors("MailCanvas_20", "dark");
        App.Find("MessageExpand_19");

        ClickToggle();
        WaitForColors("MailCanvas_20", "original");
        App.Find("MessageExpand_19").Patterns.Invoke.Pattern.Invoke();
        WaitForColors("MailCanvas_19", "original");

        // Enter on a header collapses its message. With both collapsed, nothing can switch.
        foreach (string id in (string[])["19", "20"])
        {
            App.Find("MessageHeader_" + id).Focus();
            App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.RETURN);
            App.Find("MessageExpand_" + id);
        }

        AppDriver.WaitUntil(() => !Shows("TopBar.DarkToggle"), AppDriver.DefaultTimeout, () => "The sun/moon button shows with every message collapsed.");
    }

    /// <summary>
    /// A selection stays over the mail when the sun/moon button switches its colors, and the button still works
    /// both ways. Takes the dark screenshot of a selection.
    /// </summary>
    [TestMethod]
    public void SelectionKeepsDarkToggle()
    {
        Start("dark", "--seed-reader");
        SelectFirstLine("dark");
        App.Screenshot("DarkMailTests-selection-dark.png");

        ClickToggle();
        WaitForColors("MailCanvas_20", "original");
        WaitForRects(count => count >= 1);
        ClickToggle();
        WaitForColors("MailCanvas_20", "dark");
        WaitForRects(count => count >= 1);

    }

    /// <summary>
    /// In the light theme: a drag selects the first line of Erin's HTML mail. Gives the light screenshot.
    /// </summary>
    [TestMethod]
    public void SelectionShowsInLightTheme()
    {
        Start("light", "--seed-reader");
        SelectFirstLine("original");
        App.Screenshot("DarkMailTests-selection-light.png");
    }

    // Opens Erin's HTML mail (message 20) and drags across its first line, about 26 DIPs down.
    private void SelectFirstLine(string colors)
    {
        Open("Row_1_20");
        WaitForColors("MailCanvas_20", colors);
        AppDriver.WaitForSteadyPixels(() => App.Find("MailScroll_20").BoundingRectangle);
        App.EnsureForeground();
        double scale   = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        Rectangle mail = App.Find("MailScroll_20").BoundingRectangle;
        var start      = new Point(mail.Left + (int)scale, mail.Top + (int)(26 * scale));
        AppDriver.Drag(start, new Point(start.X + (int)(500 * scale), start.Y));
        WaitForRects(count => count >= 1);
    }

    // Waits until the selection of message 20 has a count of rectangles that passes the check.
    private void WaitForRects(Func<int, bool> check)
    {
        string status = "";
        AppDriver.WaitUntil(() => (status = App.TryFind("Selection_20")?.Properties.ItemStatus.ValueOrDefault ?? "").StartsWith("rects:", StringComparison.Ordinal)
            && check(int.Parse(status["rects:".Length..], System.Globalization.CultureInfo.InvariantCulture)),
            AppDriver.DefaultTimeout, () => $"The selection has the status '{status}'.");
    }

    // A real-mouse click on the sun/moon button, as a person does.
    private void ClickToggle()
    {
        Rectangle box = App.Find("TopBar.DarkToggle").BoundingRectangle;
        App.Click(new Point(box.X + (box.Width / 2), box.Y + (box.Height / 2)));
    }

    /// <summary>
    /// The sun/moon button shows only while an open message can switch colors: not in the light theme, and not
    /// for plain-text mail in the dark theme.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task DarkToggleHiddenWhenNothingCanSwitch()
    {
        Start("light");
        Open("Row_1_3");
        WaitForColors("MailCanvas_3", "original");
        AppDriver.AssertHolds(() => !Shows("TopBar.DarkToggle"), TimeSpan.FromMilliseconds(500), () => "The sun/moon button shows in the light theme.");

        await App.DisposeAsync();
        Start("dark");
        Open("Row_1_3");
        WaitForColors("MailCanvas_3", "dark");
        App.Find("TopBar.DarkToggle");
        Open("Row_1_6");
        App.Find("MailText_6");
        AppDriver.WaitUntil(() => !Shows("TopBar.DarkToggle"), AppDriver.DefaultTimeout, () => "The sun/moon button shows for plain-text mail.");
    }

    // True while the element is in the tree and on screen.
    private bool Shows(string automationId) =>
        App.TryFind(automationId) is { } element && !element.IsOffscreen && !element.BoundingRectangle.IsEmpty;

    private void Start(string theme, params string[] args)
    {
        _app = AppDriver.Start(true, null, ["--theme", theme, .. args]);
        App.Find("Row_1_6");

        // The screenshots are 1280 x 820 effective pixels. The resize takes physical pixels.
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
    }

    private void Open(string rowId) => App.Find(rowId).Patterns.SelectionItem.Pattern.Select();

    /// <summary>
    /// The paper of the HTML mail of Bob sits in the card of its message and has no edge of its own: in the light
    /// theme, left of the paper is the card, with no darker 1 px line between them. Bob's mail has no background of its
    /// own, so in the light theme its paper is clear and shows the card (see <c>MailCanvas.ShowPaper</c>): then the
    /// first edge to the left is the stroke of the card itself.
    /// </summary>
    [TestMethod]
    public void HtmlPaperHasNoOwnBorder()
    {
        Start("light");
        Open("Row_1_3");
        AppDriver.WaitUntil(() => (App.TryFind("MailCanvas_3")?.Properties.ItemStatus.ValueOrDefault ?? "").Contains(";colors:", StringComparison.Ordinal),
            AppDriver.DefaultTimeout, () => "The mail of Bob is not drawn.");

        Rectangle mail = App.Find("MailScroll_3").BoundingRectangle;
        Rectangle card = App.Find("MessageCard_3").BoundingRectangle;
        Assert.IsTrue(card.Contains(mail), $"The mail {mail} is not in the card {card}.");

        string failure = "";
        AppDriver.WaitUntil(() => (failure = DpiAware(CheckEdge)).Length == 0, AppDriver.DefaultTimeout, () => failure);

        // From the padding of the paper to the left: paper, then at once the card. An edge of the paper is a pixel
        // darker than both. In light the card is almost white, so only the exact paper color counts as paper. The
        // stroke of the card at its left edge is no edge of the paper. The rectangles come inside DpiAware, in the pixels
        // of the screenshot.
        string CheckEdge()
        {
            Rectangle canvas  = App.Find("MailCanvas_3").BoundingRectangle;
            Rectangle edge    = App.Find("MessageCard_3").BoundingRectangle;
            Rectangle window  = App.MainWindow.BoundingRectangle;
            using Bitmap shot = Capture.Rectangle(window).Bitmap;
            int y             = canvas.Top + (canvas.Height / 2) - window.Top;
            int x             = canvas.Left - 4 - window.Left;
            Color paper       = shot.GetPixel(x, y);
            while (x > 0 && shot.GetPixel(x, y) == paper)
            {
                x--;
            }

            if (x + window.Left <= edge.Left + 1)
            {
                return "";
            }

            Color first = shot.GetPixel(x, y);
            Color next  = shot.GetPixel(x - 2, y);
            return first.GetBrightness() < next.GetBrightness() - 0.02
                ? $"The paper has an edge {first} at x {x + window.Left}; the card is {next}."
                : "";
        }

    }

    // The newsletter sits in a closed card, so a search shows its row.
    private void OpenNewsletter()
    {
        AutomationElement box  = App.Find("Main.Search");
        AutomationElement edit = box.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)) ?? box;
        edit.Patterns.Value.Pattern.SetValue("This week in tech");
        App.WaitForGone("Row_1_6");
        Open("Row_1_10");
    }

    // Waits until the drawn tiles of the canvas have the given colors: "dark" or "original".
    private void WaitForColors(string canvasId, string colors)
    {
        string status = "";
        AppDriver.WaitUntil(() => (status = App.TryFind(canvasId)?.Properties.ItemStatus.ValueOrDefault ?? "").EndsWith(";colors:" + colors, StringComparison.Ordinal),
            AppDriver.DefaultTimeout, () => $"'{canvasId}' has the status '{status}', not colors:{colors}.");
    }

    // Transparent paper: the pixel 10 px left of the canvas, in the padding of the paper, is the color of the card
    // 3 px inside its left edge, outside the paper.
    private string CheckPaperIsCard(string canvasId, string cardId, int tolerance = 6)
    {
        Rectangle canvas  = App.Find(canvasId).BoundingRectangle;
        Rectangle card    = App.Find(cardId).BoundingRectangle;
        Rectangle window  = App.MainWindow.BoundingRectangle;
        using Bitmap shot = Capture.Rectangle(window).Bitmap;
        int y             = canvas.Top + 10 - window.Top;
        Color paper       = shot.GetPixel(canvas.Left - 10 - window.Left, y);
        Color around      = shot.GetPixel(card.Left + 3 - window.Left, y);
        bool near         = Math.Abs(paper.R - around.R) <= tolerance && Math.Abs(paper.G - around.G) <= tolerance && Math.Abs(paper.B - around.B) <= tolerance;
        return near ? "" : $"The paper of {canvasId} is {paper}, not the card color {around}. ";
    }

    // The paper shows 10 px left of the canvas, in its padding.
    private string CheckPaper(string canvasId, Color expected, int tolerance = 2)
    {
        Rectangle canvas  = App.Find(canvasId).BoundingRectangle;
        Rectangle window  = App.MainWindow.BoundingRectangle;
        using Bitmap shot = Capture.Rectangle(window).Bitmap;
        Color paper       = shot.GetPixel(canvas.Left - 10 - window.Left, canvas.Top + 10 - window.Top);
        bool near         = Math.Abs(paper.R - expected.R) <= tolerance && Math.Abs(paper.G - expected.G) <= tolerance && Math.Abs(paper.B - expected.B) <= tolerance;
        return near ? "" : $"The paper of {canvasId} is {paper}, not {expected}. ";
    }

    private static bool? JsonBool(string json, string key) =>
        System.Text.Json.JsonDocument.Parse(json).RootElement.TryGetProperty(key, out System.Text.Json.JsonElement value) ? value.GetBoolean() : null;

    // Runs a check on a DPI-aware thread, so the bounds from UI Automation and the screen capture both use physical
    // pixels.
    private static T DpiAware<T>(Func<T> check)
    {
        nint old = SetThreadDpiAwarenessContext(PerMonitorAwareV2);
        try
        {
            return check();
        }
        finally
        {
            _ = SetThreadDpiAwarenessContext(old);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);
}
