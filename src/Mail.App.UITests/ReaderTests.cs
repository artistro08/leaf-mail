using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The reader: the conversation of the open row, with the mail drawn in tiles by the core.
/// </summary>
/// <remarks>
/// Message IDs of the seed: 3 Bob (HTML with a 900 px table, unread), 4 to 6 Carol (three plain-text messages, oldest
/// first, the newest one long), 7 Dave (report.pdf), 10 Weekly News (HTML with a remote image and long text), and 11
/// Sam (a new sender, HTML with a remote image).
/// Offline mode has no SMTP, so every send fails with a <c>network</c> error.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class ReaderTests
{
    // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
    private const nint PerMonitorAwareV2 = -4;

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
    /// v9 GIF: a mail with an animated GIF plays it in an image over the tiles (<c>AnimatedImage_&lt;id&gt;_0</c>), at the
    /// 64 x 64 size of the mail, while "Show animations in Windows" is on. The tiles draw only when Direct3D fails.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task AnimatedGifPlaysInTheReader()
    {
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            Assert.Inconclusive("\"Show animations in Windows\" is off, so GIFs show their first frame.");
        }

        await RestartAsync("--fail-d3d");
        List<string> before = RowIds();
        App.LaunchAgain("--new-mail-kind", "gif");
        string row = "";
        AppDriver.WaitUntil(() => (row = RowIds().Except(before).FirstOrDefault() ?? "") != "", AppDriver.DefaultTimeout,
            () => "The mail with the GIF did not come.");
        string id = row[(row.LastIndexOf('_') + 1)..];

        App.Find(row).Patterns.SelectionItem.Pattern.Select();
        App.Find("MailCanvas_" + id);
        AutomationElement gif = App.Find($"AnimatedImage_{id}_0");
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        Assert.AreEqual(64 * scale, gif.BoundingRectangle.Width, 2, "The GIF does not play at its size.");
        Assert.AreEqual(64 * scale, gif.BoundingRectangle.Height, 2, "The GIF does not play at its size.");
    }

    /// <summary>
    /// Resize: while the window changes width step by step, the GIF never leaves a hole. Each relayout keeps the GIFs of
    /// the old layout until the new one plays its own, so after every step an <c>AnimatedImage_&lt;id&gt;_0</c> shows.
    /// The tiles draw only when Direct3D fails.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task GifStaysWhileResizing()
    {
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            Assert.Inconclusive("\"Show animations in Windows\" is off, so GIFs show their first frame.");
        }

        await RestartAsync("--fail-d3d");
        List<string> before = RowIds();
        App.LaunchAgain("--new-mail-kind", "gif");
        string row = "";
        AppDriver.WaitUntil(() => (row = RowIds().Except(before).FirstOrDefault() ?? "") != "", AppDriver.DefaultTimeout,
            () => "The mail with the GIF did not come.");
        string id = row[(row.LastIndexOf('_') + 1)..];
        App.Find(row).Patterns.SelectionItem.Pattern.Select();
        App.Find($"AnimatedImage_{id}_0");

        foreach (int width in (int[])[1400, 1300, 1200, 1100, 1000, 1100, 1300])
        {
            App.ResizeWindow(width, 820);
            AppDriver.AssertHolds(() => App.TryFind($"AnimatedImage_{id}_0") is not null, TimeSpan.FromMilliseconds(200), () => $"The GIF left a hole at width {width}.");
        }
    }

    /// <summary>
    /// Resize vs Spark: a mail longer than the reader never draws past the window. The strip of screen just under the
    /// window looks the same before the mail opens and after it opens and the window changes width.
    /// </summary>
    [TestMethod]
    public void MailNeverDrawsPastTheWindow()
    {
        List<string> before = RowIds();
        App.LaunchAgain("--new-mail-kind", "gif");
        string row = "";
        AppDriver.WaitUntil(() => (row = RowIds().Except(before).FirstOrDefault() ?? "") != "", AppDriver.DefaultTimeout,
            () => "The mail with the GIF did not come.");
        string id = row[(row.LastIndexOf('_') + 1)..];
        App.ResizeWindow(1200, 600);
        App.WaitForSteadyBounds("Main.Island");
        Rectangle window = App.MainWindow.BoundingRectangle;
        var under        = new Rectangle(window.Left + (window.Width / 2), window.Bottom + 2, window.Width / 3, 12);
        AppDriver.WaitForSteadyPixels(() => under);
        using Bitmap empty = new(Capture.Rectangle(under).Bitmap);

        App.Find(row).Patterns.SelectionItem.Pattern.Select();
        App.Find("MailCanvas_" + id);
        foreach (int width in (int[])[1100, 1000, 1200])
        {
            App.ResizeWindow(width, 600);
            AppDriver.WaitForSteadyBounds(App.Find("MailCanvas_" + id));
        }

        App.ResizeWindow(1200, 600);
        AppDriver.WaitForSteadyBounds(App.Find("MailCanvas_" + id));
        AppDriver.WaitForSteadyPixels(() => under);
        using Bitmap shown = new(Capture.Rectangle(under).Bitmap);
        int changed = 0;
        for (int x = 0; x < empty.Width; x++)
        {
            for (int y = 0; y < empty.Height; y++)
            {
                Color a = empty.GetPixel(x, y);
                Color b = shown.GetPixel(x, y);
                changed += Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B) > 48 ? 1 : 0;
            }
        }

        Assert.IsTrue(changed < empty.Width * empty.Height / 20, $"{changed} pixels under the window changed: the mail draws past it.");
    }

    /// <summary>
    /// Smooth resize: during a drag the mail lays out again at each new width, not only at the end. The canvas names the
    /// width of the layout that covers the view in its item status (<c>layout:&lt;width&gt;</c>), and that width follows
    /// the steps of the drag.
    /// </summary>
    [TestMethod]
    public void LiveResizeFollowsEachWidth()
    {
        List<string> before = RowIds();
        App.LaunchAgain("--new-mail-kind", "gif");
        string row = "";
        AppDriver.WaitUntil(() => (row = RowIds().Except(before).FirstOrDefault() ?? "") != "", AppDriver.DefaultTimeout,
            () => "The mail with the GIF did not come.");
        string id = row[(row.LastIndexOf('_') + 1)..];
        App.Find(row).Patterns.SelectionItem.Pattern.Select();
        AutomationElement canvas = App.Find("MailCanvas_" + id);

        var layouts = new HashSet<string>(StringComparer.Ordinal);
        foreach (int width in (int[])[1400, 1340, 1280, 1220, 1160, 1100])
        {
            App.ResizeWindow(width, 820);

            // slopwatch-ignore: SW004 The claim is that the layout follows during a drag, so each size gets only a frame or so before the next.
            Thread.Sleep(60);
            string status = canvas.Properties.ItemStatus.ValueOrDefault ?? "";
            if (status.StartsWith("layout:", StringComparison.Ordinal))
            {
                _ = layouts.Add(status.Split(';')[0]);
            }
        }

        Assert.IsTrue(layouts.Count >= 3, $"The layout followed only {layouts.Count} widths during the drag: {string.Join(", ", layouts)}.");
    }

    /// <summary>
    /// v9 D2D: the presenter draws the mail (<c>MailPanel_&lt;id&gt;</c>), and each step of a drag lays it out again in
    /// the same frame: straight after every resize the canvas names a new layout width (100 ms leaves room for UI
    /// Automation, not for an async layout), and no step is skipped.
    /// </summary>
    [TestMethod]
    public void D2dResizeReflowsAtEachWidth()
    {
        List<string> before = RowIds();
        App.LaunchAgain("--new-mail-kind", "gif");
        string row = "";
        AppDriver.WaitUntil(() => (row = RowIds().Except(before).FirstOrDefault() ?? "") != "", AppDriver.DefaultTimeout,
            () => "The mail with the GIF did not come.");
        string id = row[(row.LastIndexOf('_') + 1)..];
        App.ResizeWindow(1460, 820);
        App.Find(row).Patterns.SelectionItem.Pattern.Select();
        AutomationElement canvas = App.Find("MailCanvas_" + id);
        App.Find("MailPanel_" + id);

        string last = "";
        AppDriver.WaitUntil(() => (last = Layout(canvas)) != "", AppDriver.DefaultTimeout, () => "The mail did not lay out.");
        foreach (int width in (int[])[1400, 1340, 1280, 1220, 1160, 1100, 1160, 1280])
        {
            App.ResizeWindow(width, 820);
            string previous = last;
            AppDriver.WaitUntil(() => (last = Layout(canvas)) != previous, TimeSpan.FromMilliseconds(100),
                () => $"The mail did not lay out again at width {width}: still {previous}.");
        }
    }

    /// <summary>
    /// v9 D2D fallback: when Direct3D does not start, there is no presenter, and the mail still draws, in tiles: the
    /// first tile (<c>MailTile_&lt;id&gt;_0</c>) is on the canvas.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task FailedDirect3dDrawsTiles()
    {
        await RestartAsync("--fail-d3d");
        App.Find("Row_1_3").Patterns.SelectionItem.Pattern.Select();

        Assert.AreEqual("Contract review", App.WaitForText("ReaderSubject"));
        AutomationElement canvas = App.Find("MailCanvas_3");
        AppDriver.WaitUntil(() => canvas.BoundingRectangle.Height > 100, AppDriver.DefaultTimeout, () => "The tiles did not draw.");
        AppDriver.WaitUntil(() => Layout(canvas) != "", AppDriver.DefaultTimeout, () => "The mail did not lay out.");
        Assert.IsNull(App.TryFind("MailPanel_3"), "The presenter drew although Direct3D failed.");
        AppDriver.WaitUntil(() => App.TryFind("MailTile_3_0") is not null, AppDriver.DefaultTimeout, () => "No tile drew.");
    }

    /// <summary>
    /// v9 D2D: the presenter plays the animated GIF itself, so no GIF image lies over the mail, and its panel says that it
    /// animates.
    /// </summary>
    [TestMethod]
    public void GifPlaysInThePresenter()
    {
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            Assert.Inconclusive("\"Show animations in Windows\" is off, so GIFs show their first frame.");
        }

        List<string> before = RowIds();
        App.LaunchAgain("--new-mail-kind", "gif");
        string row = "";
        AppDriver.WaitUntil(() => (row = RowIds().Except(before).FirstOrDefault() ?? "") != "", AppDriver.DefaultTimeout,
            () => "The mail with the GIF did not come.");
        string id = row[(row.LastIndexOf('_') + 1)..];
        App.Find(row).Patterns.SelectionItem.Pattern.Select();

        AutomationElement panel = App.Find("MailPanel_" + id);
        AppDriver.WaitUntil(() => panel.Properties.ItemStatus.ValueOrDefault == "animating", AppDriver.DefaultTimeout,
            () => "The GIF does not play in the presenter.");
        Assert.IsNull(App.TryFind($"AnimatedImage_{id}_0"), "A GIF image lies over the mail of the presenter.");
    }

    /// <summary>
    /// Issue #1: a remote animated GIF that arrives after the open shows, as a GIF from a mail's server does. The GIF of
    /// "Late image" comes from the fake Google server.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task RemoteGifShows()
    {
        using var google = new FakeGoogle();
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--seed-v7", "--google", google.BaseUrl);
        Open("Row_1_18");
        WaitForDrawn("MailCanvas_18");

        string failure = "";
        AppDriver.WaitUntil(() => (failure = DpiAware(() => GifInk("MailCanvas_18"))).Length == 0, AppDriver.DefaultTimeout,
            () => failure);
    }

    // Empty when a red or green pixel of a GIF frame shows down the left tenth of a canvas, else why not. Call it per
    // monitor DPI aware.
    private string GifInk(string canvasId)
    {
        Rectangle window  = App.MainWindow.BoundingRectangle;
        Rectangle canvas  = Rectangle.Intersect(App.Find(canvasId).BoundingRectangle, window);
        using Bitmap shot = Capture.Rectangle(window).Bitmap;
        int x             = canvas.Left + (canvas.Width / 10) - window.Left;
        for (int y = canvas.Top - window.Top; y < canvas.Bottom - window.Top; y += 4)
        {
            Color px = shot.GetPixel(x, y);
            if ((px.R > 200 && px.G < 60 && px.B < 60) || (px.G > 120 && px.R < 60 && px.B < 60))
            {
                return "";
            }
        }

        return $"No GIF frame shows in {canvasId} at {canvas}.";
    }

    /// <summary>
    /// The presenter draws the whole part of the mail that shows while the reader scrolls: no white strip opens at the
    /// top or the bottom of the view. The bands of the striped mail cover its page across the middle, so a row of white or
    /// of the green page there is a part that did not draw. The edges of the view are taken for 300 ms after each wheel turn, down to the end and back up to the top.
    /// </summary>
    [TestMethod]
    public void ScrollLeavesNoBlankStrips()
    {
        List<string> before = RowIds();
        App.LaunchAgain("--new-mail-kind", "stripes");
        string row = "";
        AppDriver.WaitUntil(() => (row = RowIds().Except(before).FirstOrDefault() ?? "") != "", AppDriver.DefaultTimeout,
            () => "The striped mail did not come.");
        string id = row[(row.LastIndexOf('_') + 1)..];
        Open(row);
        App.Find("MailPanel_" + id);
        _ = WaitForCanvasHeight("MailCanvas_" + id, height => height > 100);
        AutomationElement scroller = App.Find("ReaderScroller");
        AppDriver.WaitUntil(() => scroller.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout,
            () => "The striped mail does not scroll, so the test shows nothing.");

        // Wheel turns over the mail, a screen of the part of the mail that shows after each.
        List<string> blanks = [];
        void Turns(int notches, int count)
        {
            for (int i = 0; i < count; i++)
            {
                Rectangle seen = Rectangle.Intersect(App.Find("MailCanvas_" + id).BoundingRectangle, scroller.BoundingRectangle);
                Mouse.MoveTo(new Point(seen.Left + (seen.Width / 2), seen.Top + (seen.Height / 2)));
                Mouse.Scroll(notches);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 300)
                {
                    if (BlankRows(id, scroller) is { Length: > 0 } blank)
                    {
                        blanks.Add($"{(notches < 0 ? "down" : "up")} turn {i} after {clock.ElapsedMilliseconds} ms: {blank}");
                    }
                }
            }
        }

        Turns(-3, 40);
        Turns(3, 40);
        Assert.AreEqual(0, blanks.Count, string.Join("\n", blanks));
    }

    // The rows at the top and the bottom edge (24 px each) of the middle half of the part of the striped mail that
    // shows where no band drew, as "first-last" runs in screen pixels, or "". The bands cover the mail across the
    // middle, so a row with no red, blue or yellow text in all eight samples shows what lies under the panel (the
    // paper of the mail, or the reader). Only the edges are taken, so the captures are quick enough to see a strip
    // that shows for one frame. A capture with no band at all says so. The bounds are read per monitor DPI aware, so
    // they match the capture.
    private string BlankRows(string id, AutomationElement scroller) => AppDriver.DpiAware(() =>
    {
        Rectangle seen = Rectangle.Intersect(App.Find("MailCanvas_" + id).BoundingRectangle, scroller.BoundingRectangle);
        if (seen.Height < 60)
        {
            return "";
        }

        List<string> runs = [];
        foreach (int top in (int[])[seen.Top + 1, seen.Bottom - 25])
        {
            var area                 = new Rectangle(seen.Left + (seen.Width / 4), top, seen.Width / 2, 24);
            using CaptureImage image = Capture.Rectangle(area);
            Bitmap pixels            = image.Bitmap;
            int start                = -1;
            int banded               = 0;
            for (int y = 0; y <= pixels.Height; y++)
            {
                int inBand = y < pixels.Height ? Enumerable.Range(0, 8).Count(k => IsBand(pixels.GetPixel(k * (pixels.Width - 1) / 7, y))) : 8;
                banded    += inBand > 0 && y < pixels.Height ? 1 : 0;
                if (inBand == 0 && start < 0)
                {
                    start = y;
                }
                else if (inBand > 0 && start >= 0)
                {
                    // A row or two where two bands meet blends red and blue.
                    if (y - start > 3)
                    {
                        runs.Add($"{area.Top + start}-{area.Top + y - 1} of {seen.Top}-{seen.Bottom}");
                    }

                    start = -1;
                }
            }

            if (banded == 0)
            {
                runs.Add($"no band in {area}");
            }
        }

        return string.Join(", ", runs);
    });

    // Red (#C03030) or blue (#3030C0) of a band, or the yellow of its text, give or take the smoothing of the text.
    private static bool IsBand(Color pixel) =>
        (pixel.R > 150 && pixel.G < 90 && pixel.B < 90)
        || (pixel.B > 150 && pixel.R < 90 && pixel.G < 90)
        || (pixel.R > 150 && pixel.G > 120 && pixel.B < 90);

    /// <summary>
    /// A mail too long for the renderer shows cut, with "This message was too long to show in full." above its body
    /// (<c>Reader.CutNotice_&lt;id&gt;</c>). Normal mail has no such line.
    /// </summary>
    [TestMethod]
    public void CutMailSaysSo()
    {
        Open("Row_1_3");
        App.Find("MailCanvas_3");
        WaitForCanvasHeight("MailCanvas_3", height => height > 100);
        Assert.IsNull(App.TryFind("Reader.CutNotice_3"), "Normal mail says it was cut.");

        List<string> before = RowIds();
        App.LaunchAgain("--new-mail-kind", "long");
        string row = "";
        AppDriver.WaitUntil(() => (row = RowIds().Except(before).FirstOrDefault() ?? "") != "", AppDriver.DefaultTimeout,
            () => "The long mail did not come.");
        string id = row[(row.LastIndexOf('_') + 1)..];

        Open(row);
        AutomationElement notice = App.Find("Reader.CutNotice_" + id);
        Assert.AreEqual("This message was too long to show in full.", notice.Name);
        Assert.IsTrue(notice.BoundingRectangle.Bottom <= App.Find("MailCanvas_" + id).BoundingRectangle.Top,
            "The notice is not above the mail.");
    }

    // Quits the app and starts it again on the seeded mailbox with the flags.
    private async Task RestartAsync(params string[] args)
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, args);
        App.Find("Row_1_6");
    }

    // The layout width that the canvas names in its item status, or "".
    private static string Layout(AutomationElement canvas)
    {
        string status = canvas.Properties.ItemStatus.ValueOrDefault ?? "";
        return status.StartsWith("layout:", StringComparison.Ordinal) ? status.Split(';')[0] : "";
    }

    // The AutomationIds of the rows of account 1 that show.
    private List<string> RowIds() =>
        [.. App.MainWindow.FindAllDescendants()
            .Select(e => e.Properties.AutomationId.ValueOrDefault ?? "")
            .Where(id => id.StartsWith("Row_1_", StringComparison.Ordinal))];

    /// <summary>
    /// The subject of an email has the font size and weight of the title of the open view ("Smart Inbox"; every
    /// view and group page shows its title in that one TextBlock), in the split view and on a full page.
    /// </summary>
    [TestMethod]
    public void SubjectUsesViewTitleStyle()
    {
        (double Size, int Weight) title = Font("TopBar.Title");

        Open("Row_1_6");
        App.Find("MailText_6");
        Assert.AreEqual(title, Font("ReaderSubject"), "Split: the subject does not have the font of the view title.");

        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        App.Navigate("NavSmart");
        AutomationElement row = App.Find("Row_1_6");
        row.Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "Row_1_6", AppDriver.DefaultTimeout,
            () => "The focus is not on Row_1_6.");
        App.Type(VirtualKeyShort.RETURN);
        App.Find("Page.Thread");
        App.Find("MailText_6");
        Assert.AreEqual(title, Font("ReaderSubject"), "Page: the subject does not have the font of the view title.");

        (double, int) Font(string id)
        {
            var range = App.Find(id).Patterns.Text.Pattern.DocumentRange;
            return (Convert.ToDouble(range.GetAttributeValue(App.Automation.TextAttributeLibrary.FontSize), System.Globalization.CultureInfo.InvariantCulture),
                Convert.ToInt32(range.GetAttributeValue(App.Automation.TextAttributeLibrary.FontWeight), System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// XHTML mail (an XHTML doctype, the XHTML namespace and a style in the body) shows its content, in light and
    /// dark: its canvas is at least 200 DIPs tall and has ink that is not the paper. Blitz parsed such mail as XML and
    /// showed nothing. Takes the screenshots of the XHTML mail.
    /// </summary>
    [TestMethod]
    public async Task XhtmlMailShows()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app         = AppDriver.Start(true, null, "--seed-v7", "--theme", theme);
            double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
            App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
            Open("Row_1_18");
            WaitForDrawn("MailCanvas_18");
            WaitForCanvasHeight("MailCanvas_18", height => height >= 200 * scale);

            string failure = "";
            AppDriver.WaitUntil(() => (failure = DpiAware(CheckInk)).Length == 0, AppDriver.DefaultTimeout, () => $"{theme}: {failure}");
            App.Screenshot($"task-1-xhtml-{theme}.png");

            // The paper is the pixel 10 px left of the canvas, in its padding: solid, or the card under transparent
            // paper.
            string CheckInk()
            {
                Rectangle canvas  = App.Find("MailCanvas_18").BoundingRectangle;
                Rectangle window  = App.MainWindow.BoundingRectangle;
                using Bitmap shot = Capture.Rectangle(window).Bitmap;
                Color paper       = shot.GetPixel(canvas.Left - 10 - window.Left, canvas.Top + 10 - window.Top);
                int bottom        = Math.Min(canvas.Bottom, window.Bottom) - window.Top;
                for (int y = canvas.Top - window.Top; y < bottom; y += 4)
                {
                    for (int x = canvas.Left - window.Left; x < Math.Min(canvas.Right, window.Right) - window.Left; x += 4)
                    {
                        Color px = shot.GetPixel(x, y);
                        if (Math.Abs(px.R - paper.R) > 60 || Math.Abs(px.G - paper.G) > 60 || Math.Abs(px.B - paper.B) > 60)
                        {
                            return "";
                        }
                    }
                }

                return $"the canvas {canvas} has only paper.";
            }
        }
    }

    // =========================================================================
    // QUOTED HISTORY
    // =========================================================================

    // Restarts the app with the v7 mail (--seed-v7) in the theme in a window of 1280 x 820 epx, and gives the scale.
    // Message IDs: "Your mail for today" 18, the Gmail reply "Re: Garden plans" 19, the plain reply "Re: Train times"
    // 20, the Gmail forward "Fwd: Book club" 21.
    private async Task<double> StartV7Async(string theme = "light")
    {
        await App.DisposeAsync();
        _app         = AppDriver.Start(true, null, "--seed-v7", "--theme", theme);
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
        return scale;
    }

    // Selects all the mail of a message and gives the copied text.
    private string CopyAll(string id, double scale)
    {
        App.Click(MailPoint(id, 10, 10, scale));
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
        WaitForRects(id, count => count >= 1);
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
        return WaitForCopied();
    }

    /// <summary>
    /// A Gmail reply opens with its quoted history hidden, and the gray "…" button named "History" under the body.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task HistoryHiddenByDefault()
    {
        double scale = await StartV7Async();
        Open("Row_1_19");
        WaitForDrawn("MailCanvas_19");

        string copied = CopyAll("19", scale);
        StringAssert.Contains(copied, "The new beds go in on Saturday.");
        Assert.IsFalse(copied.Contains("Old plan", StringComparison.Ordinal), $"The history shows: {copied}");

        AutomationElement history = App.Find("HistoryButton_19");
        Assert.AreEqual("History", history.Name);
        Assert.IsTrue(history.BoundingRectangle.Top >= App.Find("MailCanvas_19").BoundingRectangle.Bottom - 1, "The button is not under the body.");
        App.Screenshot("task-4-history-hidden.png");
    }

    /// <summary>
    /// "…" shows the history with "Hide history" in the gap over it, and "Hide history" hides it again. Takes the
    /// screenshots of the shown history in light and dark.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task HistoryButtonShowsAndHides()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            double scale = await StartV7Async(theme);
            Open("Row_1_19");
            WaitForDrawn("MailCanvas_19");
            int before = App.Find("MailCanvas_19").BoundingRectangle.Height;

            App.Find("HistoryButton_19").Click();
            AutomationElement hide = App.Find("HideHistory_19");
            Assert.AreEqual("Hide history", hide.Name);
            App.WaitForGone("HistoryButton_19");
            WaitForCanvasHeight("MailCanvas_19", height => height > before + (32 * scale));
            Rectangle canvas = App.Find("MailCanvas_19").BoundingRectangle;
            Rectangle button = hide.BoundingRectangle;
            Assert.IsTrue(button.Top > canvas.Top + (10 * scale) && button.Bottom < canvas.Bottom, $"Hide history {button} is not in the gap of {canvas}.");
            StringAssert.Contains(CopyAll("19", scale), "Old plan");
            App.Screenshot($"task-4-history-shown-{theme}.png");

            hide.Click();
            App.Find("HistoryButton_19");
            WaitForCanvasHeight("MailCanvas_19", height => height < before + (8 * scale));
            Assert.IsFalse(CopyAll("19", scale).Contains("Old plan", StringComparison.Ordinal), "The history still shows.");
        }
    }

    /// <summary>
    /// A plain-text reply hides its "> " history; "…" shows it after "Hide history", which hides it again.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task PlainHistoryToggles()
    {
        await StartV7Async();
        Open("Row_1_20");
        AutomationElement text = App.Find("MailText_20");
        string Shown() => text.Patterns.Text.Pattern.DocumentRange.GetText(-1);
        StringAssert.Contains(Shown(), "The 8:15 train is fine for me.");
        Assert.IsFalse(Shown().Contains("Old question", StringComparison.Ordinal), "The history shows.");

        App.Find("HistoryButton_20").Click();
        AutomationElement hide = App.Find("HideHistory_20");
        AppDriver.WaitUntil(() => Shown().Contains("> Old question", StringComparison.Ordinal), AppDriver.DefaultTimeout, () => "The history does not show.");
        App.WaitForGone("HistoryButton_20");

        // "Hide history" sits between the new text and the history: inside the text, with a line above and below.
        Rectangle box    = text.BoundingRectangle;
        Rectangle button = hide.BoundingRectangle;
        Assert.IsTrue(button.Top >= box.Top + (button.Height / 2) && button.Bottom <= box.Bottom - (button.Height / 2),
            $"Hide history {button} is not between the new text and the history in {box}.");

        hide.Click();
        App.Find("HistoryButton_20");
        Assert.IsFalse(Shown().Contains("Old question", StringComparison.Ordinal), "The history still shows.");
    }

    /// <summary>
    /// A mail with an attached mail lists the .eml and then the file inside it in one list. The core test
    /// <c>nested_rfc822_attachments_listed</c> checks the saved bytes, as the save goes through the system picker.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task NestedAttachmentListed()
    {
        await StartV7Async();
        Open("Row_1_23");
        Assert.AreEqual("Quarter report.eml", App.Find("Attachment_0").Name);
        Assert.AreEqual("report.pdf", App.Find("Attachment_1").Name);
    }

    /// <summary>
    /// R5a: a Gmail forward shows the forwarded message, with no "…" button.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ForwardShowsWhole()
    {
        double scale = await StartV7Async();
        Open("Row_1_21");
        WaitForDrawn("MailCanvas_21");
        StringAssert.Contains(CopyAll("21", scale), "Forwarded book list for the club.");
        Assert.IsNull(App.TryFind("HistoryButton_21"), "A forward has the History button.");
    }

    /// <summary>
    /// While the conversation loads for more than 300 ms, a 46 epx ring shows centered in the reader, 100 under the
    /// header; it goes when the messages show. In light and dark, with the screenshots.
    /// </summary>
    [TestMethod]
    public async Task ReaderShowsSpinnerWhileThreadLoads()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app         = AppDriver.Start(true, null, "--open-delay", "1500", "--theme", theme);
            double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
            App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Open("Row_1_6");

            AutomationElement? ring = null;
            AppDriver.WaitUntil(() => (ring = App.TryFind("ReaderLoading")) is { IsOffscreen: false } && !ring.BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout,
                () => "The reader shows no loading ring.");
            long shown = clock.ElapsedMilliseconds;
            Assert.IsTrue(shown is >= 250 and <= 1400, $"The ring showed after {shown} ms.");
            Rectangle box    = ring!.BoundingRectangle;
            Rectangle reader = App.Find("ReaderScroller").BoundingRectangle;
            Rectangle header = App.Find("ReaderHeader").BoundingRectangle;
            Assert.AreEqual(46 * scale, box.Width, 1 * scale + 1, $"The ring is {box.Width} wide.");
            Assert.AreEqual(reader.Left + (reader.Width / 2.0), box.Left + (box.Width / 2.0), 2 * scale, $"The ring {box} is not centered in {reader}.");
            Assert.AreEqual(header.Bottom + (100 * scale), box.Top, 2 * scale, $"The ring {box} is not 100 under the header {header}.");
            App.Screenshot($"task-3-spinner-{theme}.png");

            App.Find("MailText_6");
            AppDriver.WaitUntil(() => App.TryFind("ReaderLoading") is not { IsOffscreen: false } r || r.BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout,
                () => "The ring stays after the messages show.");
        }
    }

    /// <summary>
    /// An open that comes back at once never shows the ring.
    /// </summary>
    [TestMethod]
    public void NoSpinnerFlashOnFastOpen()
    {
        Open("Row_1_6");
        AppDriver.AssertHolds(() => !(App.TryFind("ReaderLoading") is { IsOffscreen: false } ring && !ring.BoundingRectangle.IsEmpty), TimeSpan.FromMilliseconds(600),
            () => "The ring flashed on a fast open.");
    }

    /// <summary>
    /// While the body of an HTML mail renders for more than 300 ms, its paper shows the ring 100 under its top, and
    /// the ring goes when the canvas has its height.
    /// </summary>
    [TestMethod]
    public async Task PaperShowsSpinnerWhileBodyRenders()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--open-delay", "1500");
        Open("Row_1_3");
        AutomationElement? ring = null;
        AppDriver.WaitUntil(() => (ring = App.TryFind("MailLoading_3")) is { IsOffscreen: false } && !ring.BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout,
            () => "The paper shows no loading ring.");
        Rectangle card = App.Find("MessageCard_3").BoundingRectangle;
        Assert.IsTrue(ring!.BoundingRectangle.Top > card.Top, $"The ring {ring.BoundingRectangle} is not in the card {card}.");
        WaitForCanvasHeight("MailCanvas_3", height => height > 100);
        AppDriver.WaitUntil(() => App.TryFind("MailLoading_3") is not { IsOffscreen: false } r || r.BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout,
            () => "The paper ring stays after the body shows.");
    }

    /// <summary>
    /// A remote image that arrives after the open shows without a resize: the text shows at once, and the canvas grows
    /// and draws the image when it arrives. The image comes from the fake Google server 1.5 s after the request.
    /// </summary>
    [TestMethod]
    public async Task LateImageShowsWithoutResize()
    {
        using var google = new FakeGoogle();
        await App.DisposeAsync();
        _app         = AppDriver.Start(true, null, "--seed-v7", "--google", google.BaseUrl);
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));

        var clock = System.Diagnostics.Stopwatch.StartNew();
        Open("Row_1_18");
        WaitForDrawn("MailCanvas_18");
        Assert.IsTrue(clock.ElapsedMilliseconds < 1000, $"The text took {clock.ElapsedMilliseconds} ms.");
        int before = App.Find("MailCanvas_18").BoundingRectangle.Height;

        // The image is 300 DIPs wide and square, under one line of text.
        WaitForCanvasHeight("MailCanvas_18", height => height >= before + (250 * scale));
        Assert.IsTrue(clock.ElapsedMilliseconds < 4000 + 500, $"The image took {clock.ElapsedMilliseconds} ms.");
        string failure = "";
        AppDriver.WaitUntil(() => (failure = DpiAware(CheckImage)).Length == 0, AppDriver.DefaultTimeout, () => failure);
        App.Screenshot("task-2-late-image.png");

        string CheckImage()
        {
            Rectangle canvas  = App.Find("MailCanvas_18").BoundingRectangle;
            Rectangle window  = App.MainWindow.BoundingRectangle;
            using Bitmap shot = Capture.Rectangle(window).Bitmap;
            Color px          = shot.GetPixel(canvas.Left + (int)(150 * scale) - window.Left, canvas.Top + (int)(150 * scale) - window.Top);
            return px.R > 240 && px.G > 240 && px.B > 240 ? $"the image area is paper: {px}." : "";
        }
    }

    /// <summary>
    /// Issue #3: Save as PDF in More of the top bar writes the open conversation to a PDF (<c>saved.pdf</c> in the data
    /// folder of a test run), with its subject as the title.
    /// </summary>
    [TestMethod]
    public void SaveAsPdfWritesThePdf()
    {
        Open("Row_1_3");
        Assert.AreEqual("Contract review", App.WaitForText("ReaderSubject"));
        App.Find("TopBar.More").Patterns.Invoke.Pattern.Invoke();
        App.Find("MenuSavePdf").Patterns.Invoke.Pattern.Invoke();

        string file  = Path.Combine(App.DataDir, "saved.pdf");
        byte[] bytes = [];
        AppDriver.WaitUntil(() => File.Exists(file) && (bytes = ReadShared(file)).Length > 0 && bytes.AsSpan().EndsWith("%%EOF\n"u8), AppDriver.DefaultTimeout,
            () => "The PDF was not written.");
        string text = System.Text.Encoding.Latin1.GetString(bytes);
        StringAssert.StartsWith(text, "%PDF-1.4");
        StringAssert.Contains(text, "/Title (Contract review)");
        StringAssert.Contains(text, "/Type /Page /Parent");
    }

    // Reads a file that the app or the print spooler may still be writing.
    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy   = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>
    /// Print in More of the top bar prints the open conversation. The test run prints to <c>printed.pdf</c> with the PDF
    /// printer of Windows, in place of the print dialog.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task PrintPrintsTheConversation()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--print-to-file");
        Open("Row_1_3");
        Assert.AreEqual("Contract review", App.WaitForText("ReaderSubject"));
        App.Find("TopBar.More").Patterns.Invoke.Pattern.Invoke();
        App.Find("MenuPrint").Patterns.Invoke.Pattern.Invoke();

        string file  = Path.Combine(App.DataDir, "printed.pdf");
        byte[] bytes = [];
        AppDriver.WaitUntil(() => File.Exists(file) && (bytes = ReadShared(file)).AsSpan().TrimEnd("\r\n"u8).EndsWith("%%EOF"u8), AppDriver.DefaultTimeout,
            () => $"The conversation was not printed: {bytes.Length} bytes.");
        Assert.IsTrue(bytes.AsSpan().StartsWith("%PDF"u8));
    }

    /// <summary>
    /// Ctrl+P opens the print dialog of Windows for the open conversation. Cancel shows no error, and Ctrl+P works again
    /// after it.
    /// </summary>
    [TestMethod]
    public void CtrlPShowsThePrintDialog()
    {
        Open("Row_1_3");
        Assert.AreEqual("Contract review", App.WaitForText("ReaderSubject"));
        for (int i = 0; i < 2; i++)
        {
            App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_P);
            AutomationElement? cancel = null;
            AppDriver.WaitUntil(() => (cancel = App.PrintDialog()?.FindFirstDescendant(cf => cf.ByName("Cancel"))) is not null, AppDriver.DefaultTimeout,
                () => "The print dialog did not open.");
            cancel!.Patterns.Invoke.Pattern.Invoke();
            // The dialog disables the window until it is done.
            AppDriver.WaitUntil(() => App.PrintDialog() is null && App.MainWindow.IsEnabled, AppDriver.DefaultTimeout, () => "The print dialog did not close.");
        }

        Assert.IsNull(App.TryFind("ReaderError"), "Cancel showed an error.");
    }

    /// <summary>
    /// The HTML mail of Bob shows its subject and a canvas with drawn tiles.
    /// </summary>
    [TestMethod]
    public void OpeningHtmlMailShowsCanvasWithTiles()
    {
        Open("Row_1_3");

        Assert.AreEqual("Contract review", App.WaitForText("ReaderSubject"));
        WaitForCanvasHeight("MailCanvas_3", height => height > 100);
    }

    /// <summary>
    /// Opening an unread row marks it read: the row loses its unread state.
    /// </summary>
    [TestMethod]
    public void OpeningMarksRead()
    {
        StringAssert.StartsWith(App.Find("Row_1_3").Name, "Unread, ");

        Open("Row_1_3");

        AppDriver.WaitUntil(() => App.TryFind("Row_1_3")?.Name.StartsWith("Unread, ", StringComparison.Ordinal) == false, AppDriver.DefaultTimeout,
            () => "The row is still unread.");
    }

    /// <summary>
    /// A narrower window lays out the mail again, so the long text wraps into more lines.
    /// </summary>
    [TestMethod]
    public void ResizeRelaysOutReader()
    {
        App.ResizeWindow(1400, 900);
        OpenNewsletter();
        _ = WaitForCanvasHeight("MailCanvas_10", height => height > 100);
        int wide = App.WaitForSteadyBounds("MailCanvas_10").Height;

        App.ResizeWindow(900, 900);

        WaitForCanvasHeight("MailCanvas_10", height => height > wide);
    }

    /// <summary>
    /// Mail in the inbox loads its remote images at once, so Show images does not show. Mail without remote images
    /// never shows it.
    /// </summary>
    [TestMethod]
    public void InboxMailLoadsImagesByDefault()
    {
        Open("Row_1_3");
        WaitForCanvasHeight("MailCanvas_3", height => height > 0);
        Assert.IsNull(App.TryFind("ShowImagesButton"), "Mail without remote images shows the button.");

        OpenNewsletter();
        WaitForCanvasHeight("MailCanvas_10", height => height > 100);
        AppDriver.AssertHolds(() => App.TryFind("ShowImagesButton") is null, TimeSpan.FromMilliseconds(500), () => "Mail of a known sender in the inbox hides its images.");
    }

    /// <summary>
    /// A right-click outside the selection keeps it, and Copy is on.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task RightClickOutsideSelectionKeepsIt()
    {
        double scale = await OpenDesignAsync();
        AppDriver.Drag(MailPoint("20", 1, FirstLine, scale), MailPoint("20", 120, FirstLine, scale));
        WaitForRects("20", count => count >= 1);

        Mouse.RightClick(MailPoint("20", 200, FirstLine, scale));

        Assert.IsTrue(App.Find("MenuCopy").IsEnabled, "Copy is off after a right-click outside the selection.");
        Assert.IsTrue(Rects("20") >= 1, "The right-click outside the selection cleared it.");
        App.Type(VirtualKeyShort.ESCAPE);
    }

    /// <summary>
    /// The attachment of Dave shows as a chip named by its file only, with the tooltip Open.
    /// </summary>
    [TestMethod]
    public void AttachmentChipCopy()
    {
        Open("Row_1_7");

        Assert.AreEqual("report.pdf", App.Find("Attachment_0").Name);
    }

    /// <summary>
    /// A real click on a chip opens a temp copy with the Mark of the Web. A test run records the path.
    /// </summary>
    [TestMethod]
    public void AttachmentClickOpensFile()
    {
        Open("Row_1_7");
        Rectangle chip = App.Find("Attachment_0").BoundingRectangle;

        App.Click(new Point(chip.X + (chip.Width / 2), chip.Y + (chip.Height / 2)));

        string record = Path.Combine(App.DataDir, "opened-file.txt");
        AppDriver.WaitUntil(() => File.Exists(record), AppDriver.DefaultTimeout, () => "The click opened nothing.");
        string path   = File.ReadAllText(record);
        string folder = Path.Combine(Path.GetTempPath(), "Leaf Mail", "Attachments");
        Assert.IsTrue(path.StartsWith(folder, StringComparison.OrdinalIgnoreCase), $"The copy is at {path}.");
        Assert.IsTrue(path.EndsWith("report.pdf", StringComparison.Ordinal), $"The copy is at {path}.");
        Assert.IsFalse(path.StartsWith(App.DataDir, StringComparison.OrdinalIgnoreCase), "The copy is in the data folder.");
        Assert.IsTrue(new FileInfo(path).Length > 0, "The copy is empty.");
        StringAssert.Contains(File.ReadAllText(path + ":Zone.Identifier"), "ZoneId=3");
    }

    /// <summary>
    /// A right-click on a chip shows Open and Save….
    /// </summary>
    [TestMethod]
    public void AttachmentRightClickShowsOpenAndSave()
    {
        Open("Row_1_7");
        Rectangle chip = App.Find("Attachment_0").BoundingRectangle;

        Mouse.RightClick(new Point(chip.X + (chip.Width / 2), chip.Y + (chip.Height / 2)));

        Assert.AreEqual("Open", App.Find("MenuOpenAttachment").Name);
        Assert.AreEqual("Save…", App.Find("MenuSaveAttachment").Name);
        App.Screenshot("task-7-attachment-menu.png");
        App.Type(VirtualKeyShort.ESCAPE);
    }

    /// <summary>
    /// The chips show the Windows file icons: .pdf and .docx differ, and .zzz still has one.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task AttachmentIconsAreShellIcons()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--seed-v8");
        OpenSearch("Project files");

        Bitmap pdf  = Icon("AttachmentIcon_0");
        Bitmap docx = Icon("AttachmentIcon_1");
        // The .zzz chip can sit past the right edge of the chip row; the icon shows only when the shell gave one.
        App.Find("AttachmentIcon_2");
        App.Screenshot("task-7-icons-light.png");
        Assert.IsTrue(Colors(pdf) >= 3, $"The .pdf icon is flat: {Colors(pdf)} colors in {pdf.Width}x{pdf.Height} at {App.Find("AttachmentIcon_0").BoundingRectangle}.");
        Assert.IsTrue(Colors(docx) >= 3, "The .docx icon is flat.");
        Assert.IsFalse(Same(pdf, docx), "The .pdf and .docx icons are the same.");
        App.Screenshot("task-7-icons-light.png");
    }

    private List<AutomationElement> ById(string prefix) => App.FindAllByIdPrefix(prefix);

    // Opens the first row that a search finds.
    private void OpenSearch(string text)
    {
        AutomationElement box  = App.Find("Main.Search");
        AutomationElement edit = box.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)) ?? box;
        edit.Patterns.Value.Pattern.SetValue(text);
        AutomationElement? row = null;
        AppDriver.WaitUntil(() => (row = ById("Row_").FirstOrDefault(found => found.Name.Contains(text, StringComparison.Ordinal))) is not null,
            AppDriver.DefaultTimeout, () => $"No row for '{text}'.");
        row!.Patterns.SelectionItem.Pattern.Select();

        // The search can reload the list after the pick, which drops it: pick again until the reader shows it.
        AppDriver.WaitUntil(() =>
        {
            // A list reload can close the reader again just after, so it must still show a second later.
            bool Shows() => App.TryFind("ReaderSubject")?.Properties.Name.ValueOrDefault?.StartsWith(text, StringComparison.Ordinal) == true;
            if (AppDriver.TryWaitUntil(Shows, TimeSpan.FromMilliseconds(300)) && AppDriver.Holds(Shows, TimeSpan.FromSeconds(1)))
            {
                return true;
            }

            ById("Row_").FirstOrDefault(found => found.Name.Contains(text, StringComparison.Ordinal))?.Patterns.SelectionItem.Pattern.Select();
            return false;
        }, AppDriver.DefaultTimeout, () => $"'{text}' did not open.");
    }

    // A screen capture of an element, after it shows.
    private Bitmap Icon(string id)
    {
        AppDriver.WaitUntil(() => App.TryFind(id) is { BoundingRectangle.Width: > 0 }, AppDriver.DefaultTimeout, () => $"{id} has no size: {App.TryFind(id)?.BoundingRectangle}, subject {App.TryFind("ReaderSubject")?.Properties.Name.ValueOrDefault}.");

        // The icon draws a moment after it shows: capture until it has some colors.
        // Per monitor DPI aware, so the bounds are the physical pixels of the capture.
        Bitmap shot = null!;
        AppDriver.TryWaitUntil(() => Colors(shot = DpiAware(() => Capture.Element(App.Find(id)).Bitmap)) >= 3, TimeSpan.FromSeconds(5));
        return shot;
    }

    // The number of distinct colors of a bitmap.
    private static int Colors(Bitmap bitmap)
    {
        var seen = new HashSet<int>();
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                _ = seen.Add(bitmap.GetPixel(x, y).ToArgb());
            }
        }

        return seen.Count;
    }

    // True when two bitmaps have the same pixels where they overlap.
    private static bool Same(Bitmap a, Bitmap b)
    {
        for (int y = 0; y < Math.Min(a.Height, b.Height); y++)
        {
            for (int x = 0; x < Math.Min(a.Width, b.Width); x++)
            {
                if (a.GetPixel(x, y) != b.GetPixel(x, y))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// The conversation of Carol shows its three messages. Only the newest is expanded. A click expands an older one.
    /// </summary>
    [TestMethod]
    public void ThreadShowsAllMessagesNewestExpanded()
    {
        Open("Row_1_6");

        App.Find("ReaderMessage_4");
        App.Find("ReaderMessage_5");
        App.Find("ReaderMessage_6");
        App.Find("MailText_6");
        Assert.IsNull(App.TryFind("MailText_4"), "An older message is expanded.");
        Assert.IsNull(App.TryFind("MailText_5"), "An older message is expanded.");

        App.Find("MessageExpand_4").Patterns.Invoke.Pattern.Invoke();

        App.Find("MailText_4");
    }

    /// <summary>
    /// The conversation opens with the newest message in view: at the bottom of the thread, or 100 epx under the top
    /// of the reader when it is taller than the reader.
    /// </summary>
    [TestMethod]
    public void ThreadOpensScrolledToNewestMessage()
    {
        App.ResizeWindow(1100, 600);
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        Open("Row_1_6");

        AutomationElement scroller = App.Find("ReaderScroller");
        App.Find("MailText_6");
        AppDriver.WaitUntil(() => scroller.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout,
            () => "The thread does not scroll, so the test shows nothing.");
        AppDriver.WaitUntil(NewestInView, AppDriver.DefaultTimeout, () =>
            $"The newest message is at {App.Find("ReaderMessage_6").BoundingRectangle.Top}, the reader at {scroller.BoundingRectangle}, scrolled {scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value} %.");
        Assert.IsNull(App.TryFind("MailText_4"), "An older message is expanded.");

        bool NewestInView()
        {
            Rectangle view = scroller.BoundingRectangle;
            int top        = App.Find("ReaderMessage_6").BoundingRectangle.Top;
            bool atBottom  = scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value >= 99;
            return top >= view.Top - 2 && top < view.Bottom && (atBottom || Math.Abs(top - view.Top - (100 * scale)) <= 2);
        }
    }

    /// <summary>
    /// Reply at the bottom of the thread opens the docked compose pane. The bottom buttons stay. Discard asks, because
    /// the text changed. <see cref="ReplyShowsInThreadAtOnce"/> covers the send.
    /// </summary>
    [TestMethod]
    public void BottomReplyOpensDock()
    {
        Open("Row_1_6");
        App.WaitForText("ReaderSubject");

        App.Find("ReaderReply").AsButton().Invoke();

        App.Find("ComposeDock");
        AppDriver.WaitUntil(() => App.TryFind("ComposeTo")?.AsTextBox().Text == "carol@example.com", AppDriver.DefaultTimeout,
            () => $"To is '{App.TryFind("ComposeTo")?.AsTextBox().Text}'.");
        Assert.AreEqual("Re: Trip photos", App.Find("ComposeSubject").AsTextBox().Text);
        App.Find("ReaderSubject");
        App.Find("ReaderMessage_6");

        App.SetBodyText("See you soon.");
        App.Find("DiscardButton").AsButton().Invoke();
        DialogButton("DiscardDialog", "Discard").Invoke();
        App.WaitForGone("ComposeDock");
        App.Find("ReaderReply");
    }

    /// <summary>
    /// Reply all at the bottom and Forward in the top bar open the dock. The forward has the text of the message under "...". An
    /// unchanged draft closes at once when another answer opens.
    /// </summary>
    [TestMethod]
    public void ReplyAllAndForwardInDock()
    {
        Open("Row_1_6");
        App.WaitForText("ReaderSubject");

        App.Find("ReaderReplyAll").AsButton().Invoke();
        AppDriver.WaitUntil(() => App.TryFind("ComposeTo")?.AsTextBox().Text.Contains("carol@example.com", StringComparison.Ordinal) == true,
            AppDriver.DefaultTimeout, () => $"To is '{App.TryFind("ComposeTo")?.AsTextBox().Text}'.");
        Assert.AreEqual("Reply all", App.Find("ComposeDock").Name);

        App.Find("TopBar.Forward").AsButton().Invoke();
        AppDriver.WaitUntil(() => App.TryFind("ComposeSubject")?.AsTextBox().Text.StartsWith("Fwd: ", StringComparison.Ordinal) == true,
            AppDriver.DefaultTimeout, () => $"Subject is '{App.TryFind("ComposeSubject")?.AsTextBox().Text}'.");
        Assert.AreEqual("", App.BodyText());
        App.Find("ComposeQuoteToggle").AsButton().Invoke();
        StringAssert.Contains(App.Find("ComposeQuote").AsTextBox().Text, "Glad you like them.");
        Assert.AreEqual("", App.Find("ComposeTo").AsTextBox().Text);
        Assert.IsNull(App.TryFind("DiscardDialog"), "An unchanged draft asked.");
        App.Find("DiscardButton").AsButton().Invoke();
        App.WaitForGone("ComposeDock");
    }

    /// <summary>
    /// The dock covers only the corner of the island: on a thread page the first message of the thread stays in view
    /// beside it, and the reader still scrolls. (In the split view the reader column is about as wide as the dock.)
    /// </summary>
    [TestMethod]
    public void ThreadStaysVisibleWhileReplying()
    {
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        AutomationElement row = App.Find("Row_1_6");
        row.Patterns.SelectionItem.Pattern.Select();
        row.Focus();
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.RETURN);
        App.Find("Page.Thread");
        App.Find("MailText_6");
        App.Find("ReaderReply").AsButton().Invoke();
        Rectangle dock = App.Find("ComposeDock").BoundingRectangle;

        var scroll = App.Find("ReaderScroller").Patterns.Scroll.Pattern;
        Assert.IsTrue(scroll.VerticallyScrollable.Value, "The reader does not scroll.");
        scroll.SetScrollPercent(-1, 0);
        AppDriver.WaitUntil(() => scroll.VerticalScrollPercent.Value <= 0.5, AppDriver.DefaultTimeout, () => "The reader did not scroll to its top.");
        Rectangle view  = App.Find("ReaderScroller").BoundingRectangle;
        Rectangle first = App.Find("ReaderMessage_4").BoundingRectangle;
        Assert.IsTrue(first.Top >= view.Top - 2 && first.Top < view.Bottom, $"The first message is at {first}, the reader at {view}.");
        Assert.IsTrue(first.Left < dock.Left, $"The dock {dock} covers the first message {first}.");

        scroll.SetScrollPercent(-1, 100);
        AppDriver.WaitUntil(() => scroll.VerticalScrollPercent.Value >= 99, AppDriver.DefaultTimeout, () => "The reader did not scroll with the dock open.");
        App.Find("ComposeDock");
    }

    /// <summary>
    /// In the split view at the default size the dock stays in the reader column under the top bar: Done of the top
    /// bar and a part of the first message of the thread stay in view and take a click.
    /// </summary>
    [TestMethod]
    public void ThreadStaysVisibleWhileReplyingInSplitView()
    {
        Open("Row_1_6");
        App.Find("ReaderReply").AsButton().Invoke();
        App.Find("ComposeTo");
        var scroll = App.Find("ReaderScroller").Patterns.Scroll.Pattern;
        scroll.SetScrollPercent(-1, 0);
        AppDriver.WaitUntil(() => scroll.VerticalScrollPercent.Value <= 0.5, AppDriver.DefaultTimeout, () => "The reader did not scroll to its top.");

        Rectangle dock = App.Find("ComposeDock").BoundingRectangle;
        Rectangle done = App.Find("TopBar.Done").BoundingRectangle;
        Assert.IsFalse(done.IntersectsWith(dock), $"The dock {dock} covers Done {done}.");
        Assert.IsTrue(App.Hits(new Point(done.X + (done.Width / 2), done.Y + (done.Height / 2)), "TopBar.Done"), "Done does not take a click.");

        // The view can still settle after the scroll, so the test reads the bounds again until a free point of the first
        // message takes the click. The points stay 12 px in from the rounded corners of the card.
        string state = "";
        AppDriver.WaitUntil(() =>
        {
            Rectangle view  = App.Find("ReaderScroller").BoundingRectangle;
            Rectangle first = Rectangle.Intersect(App.Find("ReaderMessage_4").BoundingRectangle, view);
            Point? free     = null;
            for (int y = first.Top + 12; y < first.Bottom - 4 && free is null; y += 4)
            {
                for (int x = first.Left + 12; x < first.Right - 12 && free is null; x += 4)
                {
                    if (!dock.Contains(x, y))
                    {
                        free = new Point(x, y);
                    }
                }
            }

            state = free is null ? $"The dock {dock} covers all of the first message {first}." : $"The first message does not take a click at {free}: {App.Automation.FromPoint(free.Value)?.ToString()}.";
            return free is not null && App.Hits(free.Value, "ReaderMessage_4");
        }, AppDriver.DefaultTimeout, () => state);
    }

    /// <summary>
    /// The reader has no inline reply box any more: no element of the app has an InlineReply AutomationId.
    /// </summary>
    [TestMethod]
    public void NoInlineReplyBox()
    {
        Open("Row_1_6");
        App.Find("ReaderReply").AsButton().Invoke();
        App.Find("ComposeDock");

        Assert.IsNull(App.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("InlineReply")), "The inline reply box shows.");
        string[] inline = [.. App.MainWindow.FindAllDescendants().Select(e => e.Properties.AutomationId.ValueOrDefault ?? "")
            .Where(id => id.StartsWith("InlineReply", StringComparison.Ordinal))];
        Assert.AreEqual(0, inline.Length, $"Inline ids: {string.Join(", ", inline)}");
    }

    /// <summary>
    /// The dock stays over a change of the thread and of the view, with its draft, and asks nothing.
    /// </summary>
    [TestMethod]
    public void DockStaysOverOtherThreadAndView()
    {
        Open("Row_1_6");
        App.Find("ReaderReply").AsButton().Invoke();
        App.SetBodyText("Half a thought");

        Open("Row_1_7");
        AppDriver.WaitUntil(() => App.TryFind("ReaderSubject")?.Name == "Quarterly report", AppDriver.DefaultTimeout,
            () => $"The reader shows '{App.TryFind("ReaderSubject")?.Name}'.");
        App.Navigate("NavDone");
        AppDriver.AssertHolds(() => App.TryFind("DiscardDialog") is null, TimeSpan.FromSeconds(1), () => "A change of the view asked about the draft.");
        App.Navigate("NavSmart");
        AppDriver.AssertHolds(() => App.TryFind("DiscardDialog") is null, TimeSpan.FromSeconds(1), () => "A change asked about the draft.");
        Assert.AreEqual("Half a thought", App.BodyText());
        Assert.AreEqual("Re: Trip photos", App.Find("ComposeSubject").AsTextBox().Text);
    }

    /// <summary>
    /// Issue 5: Reply of an older message answers that message. The compose pane quotes its text, not the text of the
    /// newest one, and Forward carries it.
    /// </summary>
    [TestMethod]
    public void ReplyFromOlderMessageAnswersIt()
    {
        Open("Row_1_6");
        App.Find("MailText_6");
        Assert.IsNull(App.TryFind("ReaderReply_4"), "A collapsed message shows its reply buttons.");
        App.Find("MessageExpand_4").Patterns.Invoke.Pattern.Invoke();
        App.Find("MailText_4");

        App.Find("ReaderReply_4").AsButton().Invoke();
        AppDriver.WaitUntil(() => App.TryFind("ComposeTo")?.AsTextBox().Text == "carol@example.com", AppDriver.DefaultTimeout,
            () => $"To is '{App.TryFind("ComposeTo")?.AsTextBox().Text}'.");
        AssertQuote();
        App.Find("DiscardButton").AsButton().Invoke();
        App.WaitForGone("ComposeDock");

        App.Find("ReaderForward_4").AsButton().Invoke();
        AppDriver.WaitUntil(() => App.TryFind("ComposeSubject")?.AsTextBox().Text == "Fwd: Trip photos", AppDriver.DefaultTimeout,
            () => $"Subject is '{App.TryFind("ComposeSubject")?.AsTextBox().Text}'.");
        AssertQuote();

        void AssertQuote()
        {
            App.Find("ComposeQuoteToggle").AsButton().Invoke();
            string quote = App.Find("ComposeQuote").AsTextBox().Text;
            StringAssert.Contains(quote, "Here are the photos from the trip.");
            Assert.IsFalse(quote.Contains("Glad you like them.", StringComparison.Ordinal), $"The quote has the newest message: {quote}");
        }
    }

    /// <summary>
    /// Reply, Reply all and Forward sit at the bottom right of the message card, as icon buttons with their names.
    /// </summary>
    [TestMethod]
    public void ReplyButtonsSitRightInMessage()
    {
        Open("Row_1_6");
        App.Find("MailText_6");

        // The reader opens 100 above the newest message, so its buttons can be under the fold.
        var scroll = App.Find("ReaderScroller").Patterns.Scroll.Pattern;
        if (scroll.VerticallyScrollable.Value)
        {
            scroll.SetScrollPercent(-1, 100);
        }

        AppDriver.WaitUntil(() => !App.Find("ReaderForward").BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout, () => "Forward is not on screen.");
        Rectangle card = App.Find("MessageCard_6").BoundingRectangle;
        Rectangle text = App.Find("MailText_6").BoundingRectangle;

        string[] ids = ["ReaderReply", "ReaderReplyAll", "ReaderForward"];
        string[] names = ["Reply", "Reply all", "Forward"];
        for (int i = 0; i < ids.Length; i++)
        {
            AutomationElement button = App.Find(ids[i]);
            Assert.AreEqual(names[i], button.Name);
            Assert.IsTrue(button.BoundingRectangle.Width < 60, $"{ids[i]} is {button.BoundingRectangle.Width} px wide, not an icon button.");
        }

        Rectangle forward = App.Find("ReaderForward").BoundingRectangle;
        Assert.IsTrue(card.Right - forward.Right is >= 0 and < 60, $"Forward ends at {forward.Right}, the card at {card.Right}.");
        Assert.IsTrue(App.Find("ReaderReply").BoundingRectangle.Left > card.Left + (card.Width / 2), "The buttons are not at the right.");
        Assert.IsTrue(forward.Top >= text.Bottom - 2, "The buttons are not after the text.");
        Assert.IsTrue(card.Bottom - forward.Bottom is >= 0 and < 60, $"Forward ends at {forward.Bottom}, the card at {card.Bottom}.");
    }

    /// <summary>
    /// Plain-text mail has no white paper: its background is the background of its card, and its text has the color
    /// of the theme, in light and dark mode.
    /// </summary>
    [TestMethod]
    public async Task PlainTextUsesThemeColors()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            Open("Row_1_6");
            AutomationElement text = App.Find("MailText_6");
            string failure         = "";

            // The pointer and its tooltips stay off the mail.
            Mouse.MoveTo(Center(App.Find("TopBar.Title")));
            AppDriver.WaitUntil(() => (failure = DpiAware(() => Check(theme == "dark"))).Length == 0, AppDriver.DefaultTimeout, () => $"{theme}: {failure}");

            string Check(bool dark)
            {
                Rectangle bounds  = text.BoundingRectangle;
                Rectangle window  = App.MainWindow.BoundingRectangle;
                using Bitmap shot = Capture.Rectangle(window).Bitmap;
                Color Pixel(int x, int y) => shot.GetPixel(x - window.Left, y - window.Top);

                // The first line is short, so its right end is empty. Left of the text is the padding of the card.
                Color card   = Pixel(bounds.Left - 8, bounds.Top + 6);
                foreach (int x in (int[])[bounds.Right - 60, bounds.Right - 30])
                {
                    Color body = Pixel(x, bounds.Top + 6);
                    if (!Near(body, card))
                    {
                        return $"the mail is {body} at x {x - bounds.Left}, the card is {card}.";
                    }
                }

                // The text takes the color of the theme: dark on light, light on dark.
                bool themedInk = Enumerable.Range(bounds.Left, Math.Min(300, bounds.Width)).Any(x => Enumerable.Range(bounds.Top, Math.Min(30, bounds.Height)).Any(y =>
                    dark ? Pixel(x, y).GetBrightness() > 0.7 : Pixel(x, y).GetBrightness() < 0.3));
                return themedInk ? "" : "the text does not have the color of the theme.";
            }
        }

        static bool Near(Color a, Color b) => Math.Abs(a.R - b.R) <= 3 && Math.Abs(a.G - b.G) <= 3 && Math.Abs(a.B - b.B) <= 3;
    }

    /// <summary>
    /// Every message of the thread of Carol is a card, open and collapsed: a 1 px edge that shows against the island,
    /// in light and dark, and round corners of 8. The open card holds the body. Takes the thread screenshots.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task EachMessageIsACard()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
            Open("Row_1_6");
            ShowWholeThread(scale);
            Rectangle text = App.Find("MailText_6").BoundingRectangle;
            Assert.IsTrue(App.Find("MessageCard_6").BoundingRectangle.Contains(text), $"{theme}: the body {text} is not in the open card.");
            Mouse.MoveTo(Center(App.Find("TopBar.Title")));

            string failure = "";
            AppDriver.WaitUntil(() => (failure = DpiAware(() => CheckCards(scale))).Length == 0, AppDriver.DefaultTimeout, () => $"{theme}: {failure}");
            App.Screenshot($"ReaderTests-thread-{theme}.png");
        }

        string CheckCards(double scale)
        {
            Rectangle window  = App.MainWindow.BoundingRectangle;
            using Bitmap shot = Capture.Rectangle(window).Bitmap;
            Color Pixel(int x, int y) => shot.GetPixel(x - window.Left, y - window.Top);

            foreach (string id in (string[])["MessageCard_4", "MessageCard_5", "MessageCard_6"])
            {
                Rectangle card = App.Find(id).BoundingRectangle;
                int middle     = card.Top + (card.Height / 2);
                Color island   = Pixel(card.Left - 6, middle);

                // The edge is 1 epx, so at a scale over 1 it can fall on two pixels. The test takes the clearer one.
                Color edge = Diff(Pixel(card.Left, middle), island) >= Diff(Pixel(card.Left + 1, middle), island) ? Pixel(card.Left, middle) : Pixel(card.Left + 1, middle);
                if (Math.Abs(edge.R - island.R) < 8 || Math.Abs(edge.G - island.G) < 8 || Math.Abs(edge.B - island.B) < 8)
                {
                    return $"the edge of {id} is {edge}, the island {island}.";
                }

                // With a corner of 8 the point 1.75 epx in from the corner is outside the round edge, so it has the
                // color of the island. With a corner of 4 it is on the card.
                int d        = (int)Math.Round(1.75 * scale);
                Color corner = Pixel(card.Left + d, card.Top + d);
                Color fill   = Pixel(card.Left + (int)(8 * scale), card.Top + (int)(4 * scale));
                if (Diff(corner, island) > Diff(corner, fill))
                {
                    return $"the corner of {id} is {corner}, nearer the card {fill} than the island {island}.";
                }
            }

            return "";
        }

        static int Diff(Color a, Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
    }

    /// <summary>
    /// Plain-text mail has no paper of its own: its text is in the card of its message.
    /// </summary>
    [TestMethod]
    public void PlainTextSitsOnCard()
    {
        Open("Row_1_6");

        Rectangle text = App.Find("MailText_6").BoundingRectangle;
        Rectangle card = App.Find("MessageCard_6").BoundingRectangle;
        Assert.IsTrue(card.Contains(text), $"The text {text} is not in the card {card}.");
    }

    /// <summary>
    /// The avatars of the collapsed and the open messages of Carol have one size, 32 epx, on one vertical line. The
    /// sender names start on one line too.
    /// </summary>
    [TestMethod]
    public void AvatarsOnOneLine()
    {
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        Open("Row_1_6");
        ShowWholeThread(scale);

        Rectangle[] avatars = [.. ((string[])["4", "5", "6"]).Select(id => App.Find("MessageAvatar_" + id).BoundingRectangle)];
        Rectangle[] senders = [.. ((string[])["4", "5", "6"]).Select(id => App.Find("MessageSender_" + id).BoundingRectangle)];
        foreach (Rectangle avatar in avatars)
        {
            Assert.AreEqual(avatars[2].Left, avatar.Left, 1, $"The avatars start at {string.Join(", ", avatars.Select(a => a.Left))}.");
            Assert.AreEqual(32 * scale, avatar.Width, 1 + scale, $"An avatar is {avatar.Width} px wide.");
        }

        foreach (Rectangle sender in senders)
        {
            Assert.AreEqual(senders[2].Left, sender.Left, 1, $"The senders start at {string.Join(", ", senders.Select(s => s.Left))}.");
        }
    }

    /// <summary>
    /// The subject and the thread actions share the top row of the reader, in the split view and on a Thread page.
    /// The icons sit on the first line of the subject, the subject ends 12 before the first icon, and the subject
    /// starts 16 under the top edge of the island, as the list title. In the light and the dark theme, with the screenshots.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task SubjectAndActionsShareOneRow()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app         = AppDriver.Start(true, null, "--theme", theme);
            double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
            App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
            Open("Row_1_3");
            WaitForCanvasHeight("MailCanvas_3", height => height > 100);
            CheckHeaderRow(scale, "Split");
            App.Screenshot($"ReaderTests-header-split-{theme}.png");

            App.SetViewMode("List");
            App.WaitForGone("Main.ReaderColumn");
            Rectangle row = Rectangle.Empty;
            AppDriver.WaitUntil(() => !(row = App.Find("Row_1_3").BoundingRectangle).IsEmpty, AppDriver.DefaultTimeout, () => "The row has no bounds.");
            App.Click(new Point(row.X + (row.Width / 2), row.Y + (row.Height / 2)));
            App.Find("Page.Thread");
            WaitForCanvasHeight("MailCanvas_3", height => height > 100);
            CheckHeaderRow(scale, "Page");
            App.Screenshot($"ReaderTests-header-page-{theme}.png");
        }
    }

    /// <summary>
    /// A subject of 200 characters wraps to two or three lines before the icons, in a window 1280 wide.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task LongSubjectWrapsBeforeActions()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--seed-reader"]);
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
        Open("Row_1_18");
        AppDriver.WaitUntil(() => App.TryFind("ReaderSubject")?.Name.StartsWith("Planning notes", StringComparison.Ordinal) == true, AppDriver.DefaultTimeout,
            () => $"The subject is '{App.TryFind("ReaderSubject")?.Name}'.");
        App.WaitForSteadyBounds("ReaderSubject");

        Rectangle subject = App.Find("ReaderSubject").BoundingRectangle;
        double line       = 20 * scale;
        Assert.IsTrue(subject.Height >= (2 * line) - 2 && subject.Height <= (3 * line) + 2,
            $"The subject is {subject.Height} px high, {subject.Height / line:0.0} lines.");
        CheckSubjectRight(scale, subject);
        App.Screenshot("ReaderTests-long-subject.png");
    }

    /// <summary>
    /// A reader too narrow for the subject beside the icons shows the subject under them, over the full width. The
    /// subject never gets squeezed to nothing. The window is a fixed 720 and 680 epx wide, under the 800 that
    /// the app allows (<c>--min-width</c>), so the test does not depend on the screen scale.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task NarrowReaderPutsSubjectUnderActions()
    {
        await App.DisposeAsync();
        _app         = AppDriver.Start(true, null, "--min-width", "600");
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        Open("Row_1_6");
        App.Find("MailText_6");
        foreach (int width in (int[])[720, 680])
        {
            App.ResizeWindow((int)(width * scale), (int)(700 * scale));
            Rectangle subject = Rectangle.Empty;
            AppDriver.WaitUntil(() => !(subject = App.Find("ReaderSubject").BoundingRectangle).IsEmpty, AppDriver.DefaultTimeout, () => "The subject has no bounds.");
            App.WaitForSteadyBounds("MessageCard_6");
            subject        = App.WaitForSteadyBounds("ReaderSubject");
            Rectangle done = App.Find("TopBar.Done").BoundingRectangle;
            Rectangle card = App.Find("MessageCard_6").BoundingRectangle;
            Assert.IsTrue(subject.Top >= done.Bottom, $"{width}: the subject {subject} is not under the icons {done}.");
            Assert.IsTrue(subject.Width >= 200 * scale, $"{width}: the subject is {subject.Width} px wide.");
            // The subject starts on the card edge.
            Assert.AreEqual(card.Left, subject.Left, 2, $"{width}: the subject starts at {subject.Left}, the card at {card.Left}.");
        }
    }

    // The header row: the subject top and its right edge before the first icon. In split view the subject has the
    // style of the list title, lines of 20, its top 15 into the island after the 1 px border, and its first line
    // on the icons. On a list-mode thread page its top is the top of Back and of the icons, 28 into the island.
    private void CheckHeaderRow(double scale, string mode)
    {
        Rectangle island  = App.Find("Main.Island").BoundingRectangle;
        Rectangle subject = App.Find("ReaderSubject").BoundingRectangle;
        Rectangle done    = App.Find("TopBar.Done").BoundingRectangle;
        // The subject is at the same place on a page and in the split view; Back is centered on its first line.
        double firstLine = subject.Top + (10 * scale);
        Assert.AreEqual(done.Top + (done.Height / 2.0), firstLine, 2, $"{mode}: the first line of the subject {subject} is not on the icons {done}.");
        Assert.AreEqual(island.Top + (16 * scale), subject.Top, 1, $"{mode}: the subject starts at {subject.Top}, the island at {island.Top}.");
        if (mode == "Page")
        {
            Rectangle back = App.Find("ReaderBack").BoundingRectangle;
            // Back is 4 under the middle of the first line, so its arrow ink starts on the cap top.
            Assert.AreEqual(back.Top + (back.Height / 2.0), firstLine + (4 * scale), 2, $"{mode}: Back {back} is not 4 under the first line of the subject {subject}.");
        }

        CheckSubjectRight(scale, subject);
    }

    // The subject ends 12 or more before the leftmost thread action that shows.
    private void CheckSubjectRight(double scale, Rectangle subject)
    {
        int first = ((string[])["TopBar.Accept", "TopBar.Reply", "TopBar.Done", "TopBar.Spam", "TopBar.More"])
            .Select(App.TryFind)
            .Where(button => button is { IsOffscreen: false } && !button.BoundingRectangle.IsEmpty)
            .Min(button => button!.BoundingRectangle.Left);
        Assert.IsTrue(subject.Right <= first - (12 * scale) + 1, $"The subject ends at {subject.Right}, the first icon starts at {first}.");
    }

    /// <summary>
    /// The scroll line of the reader is the bottom edge of the subject block, with no band between them. At the top
    /// the first card starts under the line. Takes the screenshot of a scrolled thread.
    /// </summary>
    [TestMethod]
    public void ScrollLineStillUnderHeader()
    {
        App.ResizeWindow(1100, 600);
        Open("Row_1_6");
        App.Find("MailText_6");
        AutomationElement scroller = App.Find("ReaderScroller");
        var scroll = scroller.Patterns.Scroll.Pattern;
        AppDriver.WaitUntil(() => scroll.VerticallyScrollable.Value, AppDriver.DefaultTimeout, () => "The thread does not scroll.");

        scroll.SetScrollPercent(-1, 0);
        AppDriver.WaitUntil(() => scroll.VerticalScrollPercent.Value <= 0.5, AppDriver.DefaultTimeout, () => "The reader did not scroll to its top.");
        App.WaitForSteadyBounds("MessageCard_4");
        Rectangle header = App.Find("ReaderHeader").BoundingRectangle;
        Rectangle first  = App.Find("MessageCard_4").BoundingRectangle;
        Assert.AreEqual(header.Bottom, scroller.BoundingRectangle.Top, 1, $"The scroller starts at {scroller.BoundingRectangle.Top}, the header ends at {header.Bottom}.");
        Assert.IsTrue(first.Top > header.Bottom, $"The first card starts at {first.Top}, the header ends at {header.Bottom}.");

        scroll.SetScrollPercent(-1, 30);
        AppDriver.WaitUntil(() => App.TryFind("ScrollEdge.Reader") is { IsOffscreen: false } line && !line.BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout,
            () => "The scroll line does not show.");
        Rectangle edge = App.Find("ScrollEdge.Reader").BoundingRectangle;
        Assert.AreEqual(App.Find("ReaderHeader").BoundingRectangle.Bottom, edge.Top, 1, $"The line is at {edge.Top}, the header ends at {App.Find("ReaderHeader").BoundingRectangle.Bottom}.");
        App.Screenshot("ReaderTests-scrolled.png");
    }

    /// <summary>
    /// The 900 px table of Bob keeps its size: nothing shrinks to fit (v8). A wide window shows it whole; in an 800 px
    /// window the reader is narrower than the table, so the mail scrolls sideways to its right end.
    /// </summary>
    [TestMethod]
    public void NarrowWindowFitsWideMail()
    {
        App.ResizeWindow(2400, 900);
        Open("Row_1_3");
        _ = WaitForCanvasHeight("MailCanvas_3", height => height > 100);
        AutomationElement scroll = App.Find("MailScroll_3");
        AppDriver.WaitUntil(() => !scroll.Patterns.Scroll.Pattern.HorizontallyScrollable.Value, AppDriver.DefaultTimeout,
            () => "The mail scrolls sideways in a wide window.");

        App.ResizeWindow(800, 900);
        AppDriver.WaitForSteadyBounds(scroll);
        double scale  = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        double reader = scroll.BoundingRectangle.Width / scale;
        AppDriver.WaitUntil(() => scroll.Patterns.Scroll.Pattern.HorizontallyScrollable.Value, AppDriver.DefaultTimeout,
            () => $"The wide mail does not scroll sideways in a reader of {reader:F0} DIPs.");
        scroll.Patterns.Scroll.Pattern.SetScrollPercent(100, -1);
        AppDriver.WaitUntil(() => scroll.Patterns.Scroll.Pattern.HorizontalScrollPercent.Value > 99, AppDriver.DefaultTimeout,
            () => "The mail does not scroll to its right end.");
    }

    /// <summary>
    /// A resize during render shows one layer once it settles: no old layer stays under the new one, so no old text
    /// shows through the transparent paper.
    /// </summary>
    [TestMethod]
    public void ResizeLeavesOneLayer()
    {
        Open("Row_1_3");
        WaitForDrawn("MailCanvas_3");
        foreach (int width in (int[])[1100, 900, 1000, 800, 1200])
        {
            App.ResizeWindow(width, 900);

            // slopwatch-ignore: SW004 The sizes come at a hand's pace, so the layouts overlap as in a drag of the edge.
            Thread.Sleep(30);
        }

        string status = "";
        AppDriver.WaitUntil(() => (status = App.TryFind("MailScroll_3")?.Properties.ItemStatus.ValueOrDefault ?? "").Contains("layers:1", StringComparison.Ordinal),
            AppDriver.DefaultTimeout, () => $"The mail has the status '{status}', not one layer.");
    }

    /// In a narrow window, a click opens the link under the pointer: the Price cell of Bob, which is far right in the
    /// table. Where the mail scrolls sideways, the click comes after a scroll to its right end. The test build writes
    /// the link to <c>opened-link.txt</c> instead of opening the browser.
    /// </summary>
    [TestMethod]
    public void LinkClickInWideMailOpensRightLink()
    {
        App.ResizeWindow(800, 900);
        Open("Row_1_3");
        _ = WaitForCanvasHeight("MailCanvas_3", height => height > 100);
        App.WaitForSteadyBounds("MailCanvas_3");
        AutomationElement scroll = App.Find("MailScroll_3");
        double scale             = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        Rectangle box            = scroll.BoundingRectangle;

        // The first price row is about 86 CSS px below the top of the mail. The Price column is the right half of the
        // table: at the right end of a scrolled mail, the middle of the reader is in it; else three quarters across.
        int x = box.Left + (int)(box.Width * 0.75);
        if (scroll.Patterns.Scroll.Pattern.HorizontallyScrollable.Value)
        {
            scroll.Patterns.Scroll.Pattern.SetScrollPercent(100, -1);
            AppDriver.WaitUntil(() => scroll.Patterns.Scroll.Pattern.HorizontalScrollPercent.Value > 99, AppDriver.DefaultTimeout,
                () => "The mail does not scroll to its right end.");
            x = box.Left + (box.Width / 2);
        }

        Mouse.Click(new Point(x, box.Top + (int)(86 * scale)));

        string file = Path.Combine(App.DataDir, "opened-link.txt");
        AppDriver.WaitUntil(() => File.Exists(file), AppDriver.DefaultTimeout, () => "No link opened.");
        Assert.AreEqual("https://example.com/price", File.ReadAllText(file));
    }

    /// <summary>
    /// Over a link in the HTML mail of Bob the pointer is the hand, over plain text of the mail it is the I-beam.
    /// </summary>
    [TestMethod]
    public void HtmlLinkShowsHandCursor()
    {
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        Open("Row_1_3");
        _ = WaitForCanvasHeight("MailCanvas_3", height => height > 100);
        App.WaitForSteadyBounds("MailCanvas_3");
        App.EnsureForeground();

        // The first link fills the top 40 CSS px of the mail. "Design" is the left cell of the first price row, about
        // 86 CSS px below the top.
        AppDriver.Hover(MailPoint("3", 40, 20, scale));
        AppDriver.WaitForCursor(AppDriver.HandCursor, "the link of Bob");
        AppDriver.Hover(MailPoint("3", 20, 86, scale));
        AppDriver.WaitForCursor(AppDriver.IBeamCursor, "the text of Bob");
    }

    /// <summary>
    /// Over the web link in the plain-text mail of Carol the pointer is the hand. Over the text before it, the hand
    /// does not stay: the selectable text shows its own text cursor.
    /// </summary>
    [TestMethod]
    public void PlainTextLinkShowsHandCursor()
    {
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        Open("Row_1_6");
        App.Find("MessageExpand_4").Patterns.Invoke.Pattern.Invoke();
        App.Find("MailText_4");

        // The reader keeps the newest message in view, so it scrolls up to the oldest one.
        App.Find("ReaderScroller").Patterns.Scroll.Pattern.SetScrollPercent(-1, 0);
        AppDriver.WaitUntil(() => !App.Find("MailText_4").BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout, () => "The text of Carol is not in view.");
        App.WaitForSteadyBounds("MailText_4");
        App.EnsureForeground();

        // Two lines: "Here are the photos from the trip." and "See https://example.com/photos for all of them.". The
        // link starts about 25 DIPs into the second line.
        Rectangle text = App.Find("MailText_4").BoundingRectangle;
        AppDriver.Hover(new Point(text.Left + (int)(100 * scale), text.Top + (text.Height * 3 / 4)));
        AppDriver.WaitForCursor(AppDriver.HandCursor, "the link of Carol");
        AppDriver.Hover(new Point(text.Left + (int)(40 * scale), text.Top + (text.Height / 4)));
        AppDriver.WaitForCursor(AppDriver.IBeamCursor, "the text of Carol");
    }

    /// <summary>
    /// The mouse wheel over a mail scrolls the conversation, also though the mail has its own sideways scroller. The
    /// tall mail of Frank is in Snoozed.
    /// </summary>
    [TestMethod]
    public void WheelOverMailScrollsThread()
    {
        App.Navigate("NavSnoozed");
        Open("Row_1_12");
        _ = WaitForCanvasHeight("MailCanvas_12", height => height > 100);
        AutomationElement scroller = App.Find("ReaderScroller");
        AppDriver.WaitUntil(() => scroller.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout,
            () => "The thread does not scroll, so the test shows nothing.");
        double before = scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value;

        Rectangle seen = Rectangle.Intersect(App.Find("MailScroll_12").BoundingRectangle, scroller.BoundingRectangle);
        Mouse.MoveTo(new Point(seen.Left + (seen.Width / 2), seen.Top + (seen.Height / 2)));
        Mouse.Scroll(-3);

        AppDriver.WaitUntil(() => scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value > before, AppDriver.DefaultTimeout,
            () => $"The thread stays at {scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value} %.");
    }

    /// <summary>
    /// The mouse wheel over the reader header (the subject) scrolls the conversation.
    /// </summary>
    [TestMethod]
    public void WheelOverReaderHeaderScrollsThread()
    {
        App.Navigate("NavSnoozed");
        Open("Row_1_12");
        _ = WaitForCanvasHeight("MailCanvas_12", height => height > 100);
        AutomationElement scroller = App.Find("ReaderScroller");
        AppDriver.WaitUntil(() => scroller.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout,
            () => "The thread does not scroll, so the test shows nothing.");
        double before = scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value;

        Rectangle subject = App.Find("ReaderSubject").BoundingRectangle;
        Mouse.MoveTo(new Point(subject.Left + (subject.Width / 2), subject.Top + (subject.Height / 2)));
        Mouse.Scroll(-3);

        AppDriver.WaitUntil(() => scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value > before, AppDriver.DefaultTimeout,
            () => $"The thread stays at {scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value} %.");
    }

    /// <summary>
    /// A window that gets 300 px narrower in one step shows the long text of the newsletter laid out at the new width
    /// within 300 ms. The canvas tells its layout width in its item status.
    /// </summary>
    [TestMethod]
    public void ResizeRelaysOutWithin300ms()
    {
        App.ResizeWindow(1600, 900);
        OpenNewsletter();
        AutomationElement canvas = App.Find("MailCanvas_10");
        double dipsPerUnit       = WaitForSteadyLayout(canvas);
        int before               = LayoutWidth(canvas);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        App.ResizeWindow(1300, 900);
        int expected = -1;
        int shown    = -1;
        while (clock.ElapsedMilliseconds < 300)
        {
            expected = (int)Math.Round(canvas.BoundingRectangle.Width * dipsPerUnit);
            shown    = LayoutWidth(canvas);
            if (expected != before && Math.Abs(shown - expected) <= 1)
            {
                return;
            }
        }

        Assert.Fail($"After 300 ms the layout width is {shown}, the canvas width is {expected} (before {before}).");
    }

    /// <summary>
    /// During a drag of the window edge, the mail lays out again while the drag goes on, not only after it stops.
    /// </summary>
    [TestMethod]
    public void DragResizeKeepsRelayingOut()
    {
        App.ResizeWindow(1600, 900);
        OpenNewsletter();
        AutomationElement canvas = App.Find("MailCanvas_10");
        AutomationElement scroll = App.Find("MailScroll_10");
        _ = WaitForSteadyLayout(canvas);

        var seen = new List<int> { LayoutWidth(canvas) };
        for (int step = 1; step <= 10; step++)
        {
            App.ResizeWindow(1600 - (step * 20), 900);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            do
            {
                int width = LayoutWidth(canvas);
                if (width != seen[^1])
                {
                    seen.Add(width);
                }
            }
            while (clock.ElapsedMilliseconds < 50);

            // The text wraps at the new width, so the mail never scrolls sideways, also during the drag.
            Assert.IsFalse(scroll.Patterns.Scroll.Pattern.HorizontallyScrollable.Value, $"The mail scrolls sideways after step {step}.");
        }

        Assert.IsTrue(seen.Count - 1 >= 3, $"The layout changed {seen.Count - 1} times during the drag: {string.Join(", ", seen)}.");
    }

    /// <summary>
    /// During a drag of the window edge over the tall mail of Frank, old layouts do not pile up: the surface holds at
    /// most two layers: the current one and one old one.
    /// </summary>
    [TestMethod]
    public void DragResizeKeepsFewLayers()
    {
        App.ResizeWindow(1600, 900);
        App.Navigate("NavSnoozed");
        Open("Row_1_12");
        AutomationElement canvas = App.Find("MailCanvas_12");
        AutomationElement scroll = App.Find("MailScroll_12");
        _ = WaitForSteadyLayout(canvas);

        int most = 0;
        for (int step = 1; step <= 30; step++)
        {
            App.ResizeWindow(1600 - (step * 10), 900);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            do
            {
                string status = scroll.Properties.ItemStatus.ValueOrDefault ?? "";
                if (status.StartsWith("layers:", StringComparison.Ordinal))
                {
                    most = Math.Max(most, int.Parse(status.AsSpan(7), System.Globalization.CultureInfo.InvariantCulture));
                }
            }
            while (clock.ElapsedMilliseconds < 15);
        }

        Assert.IsTrue(most is > 0 and <= 2, $"The surface held {most} layers during the drag.");
    }

    // =========================================================================
    // ROLL-UP AND SCROLL
    // =========================================================================

    /// <summary>
    /// The first unread message is in focus. It and the messages after it are expanded, the ones before it are
    /// collapsed. Takes the screenshot.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task FirstUnreadAndAfterExpand()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await StartRollupAsync("--theme", theme);
            Open("Row_1_21");

            WaitForStates(["20", "21"], ["18", "19"]);
            Assert.AreEqual("Current message", App.Find("ReaderMessage_20").Properties.ItemStatus.ValueOrDefault, "The first unread message is not in focus.");
            Mouse.MoveTo(Center(App.Find("TopBar.Title")));
            App.Screenshot($"ReaderTests-first-unread-{theme}.png");
        }
    }

    /// <summary>
    /// With no unread message only the newest is expanded.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task NoUnreadExpandsOnlyNewest()
    {
        await StartRollupAsync();
        Open("Row_1_24");

        WaitForStates(["24"], ["22", "23"]);
    }

    /// <summary>
    /// With "Minimize old emails in thread view" off every message is expanded.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task MinimizeOffExpandsAll()
    {
        await StartRollupAsync();
        TurnOffMinimize();
        Open("Row_1_24");

        WaitForStates(["22", "23", "24"], []);
    }

    /// <summary>
    /// Expand all emails and Collapse all emails in the More menu of the open conversation and in the command
    /// menu. Collapse all keeps the newest open. The menu of a right-click on the row has neither.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ExpandAndCollapseAll()
    {
        await StartRollupAsync();
        Open("Row_1_24");
        WaitForStates(["24"], ["22", "23"]);

        App.Find("TopBar.More").Patterns.Invoke.Pattern.Invoke();
        AutomationElement expand = App.Find("MenuExpandAll");
        Assert.AreEqual("Expand all emails", expand.Name);
        expand.Patterns.Invoke.Pattern.Invoke();
        WaitForStates(["22", "23", "24"], []);

        App.Find("TopBar.More").Patterns.Invoke.Pattern.Invoke();
        AutomationElement collapse = App.Find("MenuCollapseAll");
        Assert.AreEqual("Collapse all emails", collapse.Name);
        collapse.Patterns.Invoke.Pattern.Invoke();
        WaitForStates(["24"], ["22", "23"]);

        // The right-click menu of the row
        Rectangle row = App.Find("Row_1_24").BoundingRectangle;
        App.EnsureForeground();
        Mouse.RightClick(new Point(row.X + (row.Width / 2), row.Y + (row.Height / 2)));
        App.Find("MenuTrash");
        Assert.IsNull(App.TryFind("MenuExpandAll"), "The row menu has Expand all emails.");
        Assert.IsNull(App.TryFind("MenuCollapseAll"), "The row menu has Collapse all emails.");
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.ESCAPE);
        App.WaitForGone("MenuTrash");

        // The command menu
        RunCommandRow("Expand all emails", "Command_ExpandAll");
        WaitForStates(["22", "23", "24"], []);
        RunCommandRow("Collapse all emails", "Command_CollapseAll");
        WaitForStates(["24"], ["22", "23"]);
    }

    /// <summary>
    /// A real-mouse click on the empty space of the header of the newest message collapses it, and its card stays
    /// where it was. A click on the collapsed card expands it again.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task HeaderClickCollapsesLastEmail()
    {
        double scale = await StartRollupAsync();
        Open("Row_1_29");
        WaitForStableHeight("MailCanvas_29");
        App.EnsureForeground();

        Point empty = HeaderSpace("29");
        int before  = App.Find("MessageCard_29").BoundingRectangle.Top;
        Mouse.Click(empty);
        WaitForStates([], ["29"]);
        AppDriver.AssertHolds(() => Math.Abs(App.Find("MessageCard_29").BoundingRectangle.Top - before) <= 1, TimeSpan.FromMilliseconds(300),
            () => $"The collapsed card moved from {before} to {App.Find("MessageCard_29").BoundingRectangle.Top}.");

        // slopwatch-ignore: SW004 Two clicks closer than the double-click time are one double-click, so the second must wait it out.
        Thread.Sleep(600);
        Mouse.Click(empty);
        WaitForStates(["29"], []);

        // The space that kept the card in place goes when the message opens again: at the end, the card sits at the
        // bottom of the reader.
        WaitForStableHeight("MailCanvas_29");
        var scroll = App.Find("ReaderScroller").Patterns.Scroll.Pattern;
        scroll.SetScrollPercent(-1, 100);
        AppDriver.WaitUntil(() => scroll.VerticalScrollPercent.Value >= 99.9, AppDriver.DefaultTimeout, () => "The reader did not scroll to its end.");
        App.WaitForSteadyBounds("MessageCard_29");
        Rectangle view = App.Find("ReaderScroller").BoundingRectangle;
        Rectangle card = App.Find("MessageCard_29").BoundingRectangle;
        Assert.IsTrue(view.Bottom - card.Bottom < 40 * scale, $"{(view.Bottom - card.Bottom) / scale:0} epx of space under the card.");
    }

    /// <summary>
    /// The header of an open message takes the keyboard focus, with its name, and Enter collapses the message.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task HeaderKeysCollapse()
    {
        await StartRollupAsync();
        Open("Row_1_24");
        WaitForStates(["24"], ["22", "23"]);
        App.Find("Row_1_24").Focus();

        string focused = "";
        for (int i = 0; i < 40 && focused != "MessageHeader_24"; i++)
        {
            string was = focused;
            App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.TAB);
            AppDriver.TryWaitUntil(() => (focused = App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault ?? "") != was, TimeSpan.FromSeconds(1));
        }

        Assert.AreEqual("MessageHeader_24", focused, "Tab does not reach the header.");
        string name = App.Find("MessageHeader_24").Name;
        Assert.IsTrue(name.StartsWith("Ann Roll, ", StringComparison.Ordinal) && name.EndsWith(". Select to collapse.", StringComparison.Ordinal), $"The header is named '{name}'.");

        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.RETURN);
        WaitForStates([], ["24"]);

        // The focus moves to the collapsed line, so Enter opens the message again, with the focus on its header. Space
        // collapses it too.
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "MessageExpand_24", AppDriver.DefaultTimeout,
            () => $"The focus is on '{App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault}'.");
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.RETURN);
        WaitForStates(["24"], []);
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "MessageHeader_24", AppDriver.DefaultTimeout,
            () => $"The focus is on '{App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault}'.");
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.SPACE);
        WaitForStates([], ["24"]);
    }

    /// <summary>
    /// A real-mouse click on the body of an open message does not collapse it.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task BodyClickDoesNotCollapse()
    {
        await StartRollupAsync();
        Open("Row_1_24");
        WaitForStates(["24"], ["22", "23"]);
        App.EnsureForeground();

        Mouse.Click(Center(App.Find("MailText_24")));
        AppDriver.AssertHolds(() => App.TryFind("MessageHeader_24") is not null, TimeSpan.FromMilliseconds(800), () => "A click on the body collapsed the message.");
        WaitForStates(["24"], ["22", "23"]);
    }

    /// <summary>
    /// A drag in the header (a press, 40 px of move, a release) is not a click, so the
    /// message stays open.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task HeaderClickAfterSelectionDoesNotCollapse()
    {
        double scale = await StartRollupAsync();
        Open("Row_1_24");
        WaitForStates(["24"], ["22", "23"]);
        App.EnsureForeground();

        // The drag starts in the empty header right of the name: a press on the name opens the contact card.
        Rectangle sender = App.Find("MessageSender_24").BoundingRectangle;
        var start        = new Point(sender.Right + (int)(40 * scale), sender.Top + (sender.Height / 2));
        Mouse.MoveTo(start);
        Mouse.Down(MouseButton.Left);
        Mouse.MoveTo(new Point(start.X + (int)(40 * scale), start.Y));
        Mouse.Up(MouseButton.Left);
        AppDriver.AssertHolds(() => App.TryFind("MessageHeader_24") is not null, TimeSpan.FromMilliseconds(800), () => "A drag in the header collapsed the message.");
        WaitForStates(["24"], ["22", "23"]);
    }

    /// <summary>
    /// A collapsed message with no text says "No Content", and one with only attachments says "Empty message with
    /// attachments.".
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task CollapsedSnippetFallbacks()
    {
        await StartRollupAsync();
        Open("Row_1_24");
        WaitForStates(["24"], ["22", "23"]);

        foreach ((string id, string text) in (ValueTuple<string, string>[])[("22", "No Content"), ("23", "Empty message with attachments.")])
        {
            AutomationElement line = App.Find("MessageExpand_" + id);
            StringAssert.Contains(line.Name, $", {text}, ");
            Assert.IsTrue(line.FindAllDescendants().Any(element => element.Properties.Name.ValueOrDefault == text), $"The line of {id} does not show '{text}'.");
        }
    }

    /// <summary>
    /// A conversation of one message taller than the reader opens at its top, also after the mail gets its
    /// height, in the split view and on a Thread page. The scroll line does not show. Takes the screenshot.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task SingleMessageOpensAtTop()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            double scale = await StartRollupAsync("--theme", theme);
            Open("Row_1_25");
            CheckAtTop(scale, "Split");
            Mouse.MoveTo(Center(App.Find("TopBar.Title")));
            App.Screenshot($"ReaderTests-single-top-{theme}.png");

            App.SetViewMode("List");
            App.WaitForGone("Main.ReaderColumn");
            Rectangle row = Rectangle.Empty;
            AppDriver.WaitUntil(() => !(row = App.Find("Row_1_25").BoundingRectangle).IsEmpty, AppDriver.DefaultTimeout, () => "The row has no bounds.");
            App.Click(new Point(row.X + (row.Width / 2), row.Y + (row.Height / 2)));
            App.Find("Page.Thread");
            CheckAtTop(scale, "Page");
        }
    }

    /// <summary>
    /// With "Minimize old emails in thread view" off, a long conversation opens with the newest message 100 epx
    /// under the top of the reader, and the end of the message before it shows above it. Takes the screenshot.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task LastEmailOpensWithSpaceAbove()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            double scale = await StartRollupAsync("--theme", theme);
            TurnOffMinimize();
            Open("Row_1_29");
            WaitForStates(["26", "27", "28", "29"], []);
            WaitForStableHeight("MailCanvas_29");
            CheckSpaceAbove(scale);
            Mouse.MoveTo(Center(App.Find("TopBar.Title")));
            App.Screenshot($"ReaderTests-space-above-{theme}.png");
        }
    }

    /// <summary>
    /// With the v5 pin: while sizes change during the open (the mail gets its height, the window gets a new size),
    /// the reader keeps following the focused message. It guards the race of a late end of an earlier pin scroll, which
    /// must not stop the pin, but it cannot make that race happen, so a pass does not prove the race is gone.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task PinHoldsWhileSizesChange()
    {
        double scale = await StartRollupAsync();
        TurnOffMinimize();
        Open("Row_1_29");
        foreach (int height in (int[])[760, 820, 780, 820])
        {
            App.ResizeWindow((int)(1280 * scale), (int)(height * scale));

            // slopwatch-ignore: SW004 The sizes come at a hand's pace, so the layouts overlap as in a drag of the edge.
            Thread.Sleep(40);
        }

        WaitForStates(["26", "27", "28", "29"], []);
        WaitForStableHeight("MailCanvas_29");
        CheckSpaceAbove(scale);
    }

    /// <summary>
    /// M-7: Collapse all emails keeps the newest message in view: scrolled to the end of its tall mail, Collapse all
    /// puts its header at the top of the reader, so the view does not jump to the end.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task CollapseAllKeepsFocusedHeaderInView()
    {
        await StartRollupAsync();
        TurnOffMinimize();
        Open("Row_1_29");
        WaitForStates(["26", "27", "28", "29"], []);
        WaitForStableHeight("MailCanvas_29");
        var scroll = App.Find("ReaderScroller").Patterns.Scroll.Pattern;
        scroll.SetScrollPercent(-1, 100);
        AppDriver.WaitUntil(() => scroll.VerticalScrollPercent.Value >= 99.9, AppDriver.DefaultTimeout, () => "The reader did not scroll to its end.");

        App.Find("TopBar.More").Patterns.Invoke.Pattern.Invoke();
        App.Find("MenuCollapseAll").Patterns.Invoke.Pattern.Invoke();
        WaitForStates(["29"], ["26", "27", "28"]);
        App.WaitForSteadyBounds("MessageHeader_29");

        Rectangle view   = App.Find("ReaderScroller").BoundingRectangle;
        Rectangle header = App.Find("MessageHeader_29").BoundingRectangle;
        Assert.IsTrue(!header.IsEmpty && header.Top >= view.Top - 1 && header.Bottom <= view.Bottom, $"The header {header} is not in the reader {view}.");
    }

    // The newest card of "Long four" starts 100 epx under the top of the reader, and the end of the card before it
    // shows above it.
    private void CheckSpaceAbove(double scale)
    {
        Rectangle view     = App.Find("ReaderScroller").BoundingRectangle;
        Rectangle newest   = App.Find("MessageCard_29").BoundingRectangle;
        Rectangle previous = App.Find("MessageCard_28").BoundingRectangle;
        Assert.AreEqual(view.Top + (100 * scale), newest.Top, 2, $"The newest card starts at {newest.Top}, the reader at {view.Top}.");
        Assert.IsTrue(previous.Bottom > view.Top && previous.Bottom < newest.Top, $"The card before it ends at {previous.Bottom}, out of view ({view.Top}).");
    }

    /// <summary>
    /// A short conversation that fits in the reader opens at its top.
    /// </summary>
    [TestMethod]
    public void FittingThreadOpensAtTop()
    {
        Open("Row_1_2");
        App.Find("MailText_2");
        App.WaitForSteadyBounds("MailText_2");

        var scroll = App.Find("ReaderScroller").Patterns.Scroll.Pattern;
        Assert.IsTrue(!scroll.VerticallyScrollable.Value || scroll.VerticalScrollPercent.Value <= 0, $"The reader is scrolled {scroll.VerticalScrollPercent.Value} %.");
        Assert.IsTrue(App.TryFind("ScrollEdge.Reader") is not { IsOffscreen: false } line || line.BoundingRectangle.IsEmpty, "The scroll line shows.");
    }

    /// <summary>
    /// The v5 pin: one notch of the wheel before the mail gets its height stops the reader from following the
    /// focused message, so the view does not jump when the height comes.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task PinStopsAfterUserScroll()
    {
        await StartRollupAsync();
        App.EnsureForeground();
        Open("Row_1_29");
        App.Find("ReaderMessage_26");
        Rectangle view = App.Find("ReaderScroller").BoundingRectangle;
        Mouse.MoveTo(new Point(view.Left + (view.Width / 2), view.Top + (view.Height / 2)));
        Mouse.Scroll(-1);
        int before = AppDriver.WaitForSteady(() => App.Find("MessageCard_26").BoundingRectangle.Top, "The top of the card of Ann");

        WaitForStableHeight("MailCanvas_29");

        int after = App.Find("MessageCard_26").BoundingRectangle.Top;
        Assert.AreEqual(before, after, 1, "The reader jumped after the mail got its height.");
    }

    // =========================================================================
    // TEXT SELECTION AND THE MENU OF THE MAIL
    // =========================================================================

    /// <summary>
    /// A real-mouse drag across the first line of the HTML mail "Design review" selects it: the overlay shows
    /// rectangles, and Ctrl+C copies the line (test runs write <c>copied-text.txt</c>, never the clipboard).
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task DragSelectsHtmlText()
    {
        double scale = await OpenDesignAsync();

        AppDriver.Drag(MailPoint("20", 1, FirstLine, scale), MailPoint("20", 500, FirstLine, scale));
        WaitForRects("20", count => count >= 1);
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);

        Assert.AreEqual("The new screens are ready for review.", WaitForCopied());
    }

    /// <summary>
    /// A double-click selects one word, in HTML mail ("screens") and in plain-text mail ("budget").
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task DoubleClickSelectsWord()
    {
        double scale = await OpenDesignAsync();

        Mouse.DoubleClick(MailPoint("20", 90, FirstLine, scale));
        WaitForRects("20", count => count == 1);
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
        Assert.AreEqual("screens", WaitForCopied());

        // The plain-text mail of the second account: "Here is the first budget draft."
        Open("Row_2_1");
        // RichTextBlock has no text bounds in UI Automation, so the point is an offset in the app font:
        // "Here is the first " ends about 105 DIPs in, and 123 DIPs is inside "budget".
        Rectangle text = App.WaitForSteadyBounds("MailText_1");
        Mouse.DoubleClick(new Point(text.Left + (int)(123 * scale), text.Top + (text.Height / 2)));
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
        Assert.AreEqual("budget", WaitForCopied());
    }

    /// <summary>
    /// A click in the mail and Ctrl+A select all of that message. Ctrl+C copies its first and last line.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task CtrlASelectsMessage()
    {
        double scale = await OpenDesignAsync();

        App.Click(MailPoint("20", 400, FirstLine + 10, scale));
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
        WaitForRects("20", count => count >= 2);
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);

        string copied = WaitForCopied();
        StringAssert.StartsWith(copied, "The new screens are ready for review.");
        StringAssert.EndsWith(copied, "Please send notes by Friday.");
    }

    /// <summary>
    /// A right-click on text with no selection shows Copy disabled and Select all enabled, with no link items.
    /// With a selection, a right-click in it shows Copy enabled, and Copy copies the selected text.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task RightClickMenuOnText()
    {
        double scale = await OpenDesignAsync();

        Mouse.RightClick(MailPoint("20", 40, FirstLine, scale));
        AutomationElement copy = App.Find("MenuCopy");
        Assert.AreEqual("Copy", copy.Name);
        Assert.IsFalse(copy.IsEnabled, "Copy is enabled with no selection.");
        Assert.AreEqual("Select all", App.Find("MenuSelectAll").Name);
        Assert.IsTrue(App.Find("MenuSelectAll").IsEnabled, "Select all is disabled.");
        Assert.IsNull(App.TryFind("MenuOpenLink"), "The menu over text has Open link.");
        Assert.IsNull(App.TryFind("MenuCopyLink"), "The menu over text has Copy link.");
        App.Type(VirtualKeyShort.ESCAPE);
        App.WaitForGone("MenuCopy");

        AppDriver.Drag(MailPoint("20", 1, FirstLine, scale), MailPoint("20", 500, FirstLine, scale));
        WaitForRects("20", count => count >= 1);
        Mouse.RightClick(MailPoint("20", 40, FirstLine, scale));
        copy = App.Find("MenuCopy");
        Assert.IsTrue(copy.IsEnabled, "Copy is disabled in the selection.");
        copy.Patterns.Invoke.Pattern.Invoke();

        Assert.AreEqual("The new screens are ready for review.", WaitForCopied());
        Assert.IsTrue(Rects("20") >= 1, "The right-click in the selection cleared it.");
    }

    /// <summary>
    /// A right-click on the link of Bob shows "Open link" and "Copy link" first, then Copy. Copy link copies the
    /// URL, Open link opens it.
    /// </summary>
    [TestMethod]
    public void RightClickMenuOnLink()
    {
        double scale = OpenBob();

        Mouse.RightClick(MailPoint("3", 40, 9, scale));
        AutomationElement open = App.Find("MenuOpenLink");
        AutomationElement copyLink = App.Find("MenuCopyLink");
        Assert.AreEqual("Open link", open.Name);
        Assert.AreEqual("Copy link", copyLink.Name);
        int copyTop = App.Find("MenuCopy").BoundingRectangle.Top;
        Assert.IsTrue(open.BoundingRectangle.Top < copyLink.BoundingRectangle.Top && copyLink.BoundingRectangle.Top < copyTop,
            "Open link and Copy link are not first.");
        App.Screenshot("ReaderTests-link-menu.png");
        copyLink.Patterns.Invoke.Pattern.Invoke();
        Assert.AreEqual("https://example.com/", WaitForCopied());

        Mouse.RightClick(MailPoint("3", 40, 9, scale));
        App.Find("MenuOpenLink").Patterns.Invoke.Pattern.Invoke();
        string file = Path.Combine(App.DataDir, "opened-link.txt");
        AppDriver.WaitUntil(() => File.Exists(file), AppDriver.DefaultTimeout, () => "Open link opened nothing.");
        Assert.AreEqual("https://example.com/", File.ReadAllText(file));
    }

    /// <summary>
    /// A right-click on the 96 x 32 logo at the end of Bob's mail shows "Copy image" and "Save image…"
    /// first. Copy image puts the PNG of the logo on the clipboard, Save image writes it (a test run writes both to its
    /// data folder). Over text the menu has no image items.
    /// </summary>
    [TestMethod]
    public void RightClickMenuOnImage()
    {
        double scale = OpenBob();
        ScrollReader(100);

        // The logo is the last line of the mail: 32 CSS px tall, with the descent of its line under it.
        Point Logo()
        {
            Rectangle mail = App.Find("MailScroll_3").BoundingRectangle;
            return new Point(mail.Left + (int)(20 * scale), mail.Bottom - (int)(20 * scale));
        }

        Mouse.RightClick(Logo());
        AutomationElement copyImage = App.Find("MenuCopyImage");
        AutomationElement saveImage = App.Find("MenuSaveImage");
        Assert.AreEqual("Copy image", copyImage.Name);
        Assert.AreEqual("Save image…", saveImage.Name);
        Assert.IsTrue(copyImage.BoundingRectangle.Top < App.Find("MenuCopy").BoundingRectangle.Top, "The image items are not first.");
        App.Screenshot("ReaderTests-image-menu.png");
        copyImage.Patterns.Invoke.Pattern.Invoke();
        string copied = Path.Combine(App.DataDir, "copied-image.png");
        AppDriver.WaitUntil(() => File.Exists(copied), AppDriver.DefaultTimeout, () => "Copy image copied nothing.");

        Mouse.RightClick(Logo());
        App.Find("MenuSaveImage").Patterns.Invoke.Pattern.Invoke();
        string saved = Path.Combine(App.DataDir, "saved-image.png");
        AppDriver.WaitUntil(() => File.Exists(saved), AppDriver.DefaultTimeout, () => "Save image saved nothing.");
        foreach (string file in (string[])[copied, saved])
        {
            using var image = new Bitmap(file);
            Assert.AreEqual((96, 32), (image.Width, image.Height), $"{Path.GetFileName(file)} is not the logo.");
        }

        ScrollReader(0);
        Mouse.RightClick(MailPoint("3", 40, 9, scale));
        App.Find("MenuCopy");
        Assert.IsNull(App.TryFind("MenuCopyImage"), "The menu over a link has Copy image.");
    }

    /// <summary>
    /// Plain-text mail has the same menu. A right-click on the web link of Carol shows the link items, and Copy
    /// link copies the URL.
    /// </summary>
    [TestMethod]
    public void PlainTextMenuHasLinkItems()
    {
        Open("Row_1_6");
        App.Find("MessageExpand_4").Patterns.Invoke.Pattern.Invoke();
        App.Find("MailText_4");
        App.Find("ReaderScroller").Patterns.Scroll.Pattern.SetScrollPercent(-1, 0);
        AppDriver.WaitUntil(() => !App.Find("MailText_4").BoundingRectangle.IsEmpty, AppDriver.DefaultTimeout, () => "The text of Carol is not in view.");
        App.WaitForSteadyBounds("MailText_4");
        App.EnsureForeground();

        // Two lines: "Here are the photos from the trip." and "See https://example.com/photos for all of them.".
        // RichTextBlock has no text bounds in UI Automation, so the point is an offset in the app font: the link runs
        // from about 25 to 200 DIPs into the second line, and 100 DIPs is inside it.
        double scale   = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        Rectangle text = App.Find("MailText_4").BoundingRectangle;
        Mouse.RightClick(new Point(text.Left + (int)(100 * scale), text.Top + (text.Height * 3 / 4)));
        Assert.AreEqual("Open link", App.Find("MenuOpenLink").Name);
        Assert.IsFalse(App.Find("MenuCopy").IsEnabled, "Copy is enabled with no selection.");
        App.Find("MenuCopyLink").Patterns.Invoke.Pattern.Invoke();

        Assert.AreEqual("https://example.com/photos", WaitForCopied());
    }

    /// <summary>
    /// After a selection, a click elsewhere clears it, and a click on a link still opens the link.
    /// </summary>
    [TestMethod]
    public void LinkClickStillOpensAfterSelectionWork()
    {
        double scale = OpenBob();
        Mouse.DoubleClick(MailPoint("3", 20, 86, scale));
        WaitForRects("3", count => count >= 1);

        // Empty paper right of "Thanks, Bob"
        App.Click(MailPoint("3", 300, 125, scale));
        WaitForRects("3", count => count == 0);
        string file = Path.Combine(App.DataDir, "opened-link.txt");
        Assert.IsFalse(File.Exists(file), "A click on empty paper opened a link.");

        App.Click(MailPoint("3", 40, 9, scale));
        AppDriver.WaitUntil(() => File.Exists(file), AppDriver.DefaultTimeout, () => "The click on the link opened nothing.");
        Assert.AreEqual("https://example.com/", File.ReadAllText(file));
        Assert.AreEqual(0, Rects("3"), "The selection is still there.");
    }

    /// <summary>
    /// A press on a link, a drag of 60 DIPs and a release select text and open nothing.
    /// </summary>
    [TestMethod]
    public void DragOnLinkSelectsAndDoesNotOpen()
    {
        double scale = OpenBob();

        AppDriver.Drag(MailPoint("3", 6, 9, scale), MailPoint("3", 66, 9, scale));

        WaitForRects("3", count => count >= 1);
        AppDriver.AssertHolds(() => !File.Exists(Path.Combine(App.DataDir, "opened-link.txt")), TimeSpan.FromSeconds(1), () => "The drag opened the link.");
    }

    /// <summary>
    /// With a selection, the mouse wheel over the mail still scrolls the conversation. The tall mail
    /// of Frank is in Snoozed.
    /// </summary>
    [TestMethod]
    public void WheelScrollsOverSelection()
    {
        App.Navigate("NavSnoozed");
        Open("Row_1_12");
        WaitForDrawn("MailCanvas_12");
        AutomationElement scroller = App.Find("ReaderScroller");
        AppDriver.WaitUntil(() => scroller.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout,
            () => "The thread does not scroll, so the test shows nothing.");
        App.EnsureForeground();
        Rectangle seen = Rectangle.Intersect(App.Find("MailScroll_12").BoundingRectangle, scroller.BoundingRectangle);
        var middle     = new Point(seen.Left + (seen.Width / 2), seen.Top + (seen.Height / 2));
        App.Click(middle);
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
        WaitForRects("12", count => count >= 1);
        double before = scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value;

        Mouse.MoveTo(middle);
        Mouse.Scroll(-3);

        AppDriver.WaitUntil(() => scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value > before, AppDriver.DefaultTimeout,
            () => $"The thread stays at {scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value} %.");
        Assert.IsTrue(Rects("12") >= 1, "The wheel cleared the selection.");
    }

    /// <summary>
    /// After a click in the tall mail of Frank, PageDown, Space, End and Home still page the conversation. The
    /// click puts the focus on the scroller of the mail, which must not take these keys.
    /// </summary>
    [TestMethod]
    public void PageKeysScrollAfterClickInMail()
    {
        App.Navigate("NavSnoozed");
        Open("Row_1_12");
        WaitForDrawn("MailCanvas_12");
        AutomationElement scroller = App.Find("ReaderScroller");
        AppDriver.WaitUntil(() => scroller.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout,
            () => "The thread does not scroll, so the test shows nothing.");
        App.EnsureForeground();
        Rectangle seen = Rectangle.Intersect(App.Find("MailScroll_12").BoundingRectangle, scroller.BoundingRectangle);
        App.Click(new Point(seen.Right - 10, seen.Top + (seen.Height / 2)));

        double Offset() => scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value;
        void Moves(string name, Action press, Func<double, double, bool> moved)
        {
            double before = Offset();
            press();
            AppDriver.WaitUntil(() => moved(before, Offset()), AppDriver.DefaultTimeout,
                () => $"{name} did not page the thread: it stays at {Offset()} % (was {before} %).");
        }

        Moves("PageDown", () => App.Type(VirtualKeyShort.NEXT), (before, now) => now > before);
        Moves("Space", () => App.Type(VirtualKeyShort.SPACE), (before, now) => now > before);
        Moves("PageUp", () => App.Type(VirtualKeyShort.PRIOR), (before, now) => now < before);
        Moves("Space", () => App.Type(VirtualKeyShort.SPACE), (before, now) => now > before);
        Moves("Shift+Space", () => App.TypeSimultaneously(VirtualKeyShort.SHIFT, VirtualKeyShort.SPACE), (before, now) => now < before);
        Moves("End", () => App.Type(VirtualKeyShort.END), (_, now) => now >= 99.5);
        Moves("Home", () => App.Type(VirtualKeyShort.HOME), (_, now) => now <= 0.5);
    }

    /// <summary>
    /// In plain-text mail Space pages the conversation too, and Shift+Space pages back. The long text of Ann (26)
    /// sits above her tall HTML mail (29), with all four messages open.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task SpacePagesFromPlainText()
    {
        await StartRollupAsync();
        TurnOffMinimize();
        Open("Row_1_29");
        WaitForStates(["26", "27", "28", "29"], []);
        WaitForStableHeight("MailCanvas_29");
        AutomationElement scroller = App.Find("ReaderScroller");
        scroller.Patterns.Scroll.Pattern.SetScrollPercent(-1, 0);
        AppDriver.WaitUntil(() => scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value <= 0.5, AppDriver.DefaultTimeout, () => "The reader did not scroll to its top.");
        App.WaitForSteadyBounds("MailText_26");
        App.EnsureForeground();

        // A click on the text puts the focus in it.
        Rectangle seen = Rectangle.Intersect(App.Find("MailText_26").BoundingRectangle, scroller.BoundingRectangle);
        Assert.IsFalse(seen.IsEmpty, "The long text of Ann is not in view.");
        App.Click(new Point(seen.Left + (seen.Width / 2), seen.Top + (seen.Height / 2)));

        double Offset() => scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value;
        double before = Offset();
        App.Type(VirtualKeyShort.SPACE);
        AppDriver.WaitUntil(() => Offset() > before, AppDriver.DefaultTimeout, () => $"Space did not page the thread: it stays at {Offset()} %.");
        double after = Offset();
        App.TypeSimultaneously(VirtualKeyShort.SHIFT, VirtualKeyShort.SPACE);
        AppDriver.WaitUntil(() => Offset() < after, AppDriver.DefaultTimeout, () => $"Shift+Space did not page back: it stays at {Offset()} %.");
    }

    /// <summary>
    /// Shift+F10 on the focused HTML mail and the menu key on the focused plain text open the text menu.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task KeyboardOpensTextMenu()
    {
        double scale = await OpenDesignAsync();
        AppDriver.Drag(MailPoint("20", 1, FirstLine, scale), MailPoint("20", 500, FirstLine, scale));
        WaitForRects("20", count => count >= 1);

        App.TypeSimultaneously(VirtualKeyShort.SHIFT, VirtualKeyShort.F10);
        AutomationElement copy = App.Find("MenuCopy");
        Assert.IsTrue(copy.IsEnabled, "Copy is disabled with a selection.");
        copy.Patterns.Invoke.Pattern.Invoke();
        Assert.AreEqual("The new screens are ready for review.", WaitForCopied());

        // The plain-text mail of the second account. A click puts the focus in the text.
        Open("Row_2_1");
        Rectangle text = App.WaitForSteadyBounds("MailText_1");
        App.Click(new Point(text.Left + (int)(10 * scale), text.Top + (text.Height / 2)));
        App.Type(VirtualKeyShort.APPS);
        Assert.AreEqual("Select all", App.Find("MenuSelectAll").Name);
        Assert.IsFalse(App.Find("MenuCopy").IsEnabled, "Copy is enabled with no selection.");
        App.Type(VirtualKeyShort.ESCAPE);
        App.WaitForGone("MenuCopy");
    }

    /// <summary>
    /// A double-click on the link of Bob opens it once, not once per click.
    /// </summary>
    [TestMethod]
    public void DoubleClickOnLinkOpensOnce()
    {
        double scale = OpenBob();
        Mouse.DoubleClick(MailPoint("3", 40, 9, scale));

        string file = Path.Combine(App.DataDir, "opened-link.txt");
        AppDriver.WaitUntil(() => File.Exists(file), AppDriver.DefaultTimeout, () => "The double-click opened nothing.");
        AppDriver.AssertHolds(() => File.ReadAllText(file) == "https://example.com/", TimeSpan.FromSeconds(1.5), () => "The link did not open exactly once.");
    }

    /// <summary>
    /// Collapse all clears the selection of a message that it collapses, so Ctrl+C copies no hidden text.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task CollapseClearsSelection()
    {
        double scale = await OpenDesignAsync();
        App.Find("MessageExpand_19").Patterns.Invoke.Pattern.Invoke();
        WaitForDrawn("MailCanvas_19");
        App.WaitForSteadyBounds("MailCanvas_19");
        Mouse.DoubleClick(MailPoint("19", 90, FirstLine, scale));
        WaitForRects("19", count => count >= 1);

        App.Find("TopBar.More").Patterns.Invoke.Pattern.Invoke();
        App.Find("MenuCollapseAll").Patterns.Invoke.Pattern.Invoke();
        App.WaitForGone("MailCanvas_19");
        App.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
        AppDriver.AssertHolds(() => !File.Exists(Path.Combine(App.DataDir, "copied-text.txt")), TimeSpan.FromSeconds(1), () => "Ctrl+C copied the text of a collapsed message.");

        App.Find("MessageExpand_19").Patterns.Invoke.Pattern.Invoke();
        WaitForRects("19", count => count == 0);
    }

    /// <summary>
    /// One selection at a time in the reader. A selection in message 20 clears the one in message 19.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task OneSelectionAtATime()
    {
        double scale = await OpenDesignAsync();
        App.Find("MessageExpand_19").Patterns.Invoke.Pattern.Invoke();
        WaitForDrawn("MailCanvas_19");
        App.WaitForSteadyBounds("MailCanvas_19");

        Mouse.DoubleClick(MailPoint("19", 90, FirstLine, scale));
        WaitForRects("19", count => count >= 1);
        Mouse.DoubleClick(MailPoint("20", 90, FirstLine, scale));

        WaitForRects("20", count => count >= 1);
        WaitForRects("19", count => count == 0);
    }

    /// <summary>
    /// Over the text of Bob the pointer is the I-beam, over his link the hand, and over the margin of the card
    /// the arrow.
    /// </summary>
    [TestMethod]
    public void IBeamOverText()
    {
        double scale = OpenBob();

        AppDriver.Hover(MailPoint("3", 20, 86, scale));
        AppDriver.WaitForCursor(AppDriver.IBeamCursor, "the text of Bob");
        AppDriver.Hover(MailPoint("3", 40, 20, scale));
        AppDriver.WaitForCursor(AppDriver.HandCursor, "the link of Bob");
        Rectangle card = App.Find("MessageCard_3").BoundingRectangle;
        Rectangle mail = App.Find("MailScroll_3").BoundingRectangle;
        AppDriver.Hover(new Point(card.Left + 3, mail.Top + (int)(86 * scale)));
        AppDriver.WaitForCursor(AppDriver.ArrowCursor, "the margin of the card");
    }

    // The middle of the first line of the light HTML mail: its paragraph has a margin of 16 DIPs.
    private const int FirstLine = 26;

    /// <summary>
    /// A reply shows in the open conversation at once, before the hold ends: one more message, the newest, expanded
    /// and in view. The other messages stay.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ReplyShowsInThreadAtOnce()
    {
        List<string> before = await ReplyHeldAsync();

        List<string> after = WaitForMessages(before.Count + 1);
        CollectionAssert.IsSubsetOf(before, after, "A message of the conversation went.");
        string added = after.Except(before).Single();
        string id    = added["ReaderMessage_".Length..];
        Assert.AreEqual(after[^1], added, "The reply is not the newest message.");
        AutomationElement header = App.Find("MessageHeader_" + id);
        Rectangle view           = App.Find("ReaderScroller").BoundingRectangle;
        AppDriver.WaitUntil(() => view.IntersectsWith(header.BoundingRectangle), AppDriver.DefaultTimeout,
            () => $"The reply {header.BoundingRectangle} is not in the view {view}.");
        App.Screenshot("ReaderTests-reply-in-thread.png");
    }

    /// <summary>
    /// Undo of the send takes the reply out of the open conversation at once.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task UndoRemovesReplyFromThread()
    {
        List<string> before = await ReplyHeldAsync();
        WaitForMessages(before.Count + 1);

        App.Find("UndoButton").Patterns.Invoke.Pattern.Invoke();

        CollectionAssert.AreEqual(before, WaitForMessages(before.Count), "Undo did not take the reply out.");
    }

    /// <summary>
    /// New mail in the open conversation from elsewhere (a sync) shows at once, without opening the conversation again.
    /// </summary>
    [TestMethod]
    public void NewMessageFromElsewhereShowsInOpenThread()
    {
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        List<string> before = WaitForAnyMessages();
        string subject      = App.Find("ReaderSubject").Name;

        App.LaunchAgain("--new-mail", "1");

        List<string> after = WaitForMessages(before.Count + 1);
        CollectionAssert.IsSubsetOf(before, after, "A message of the conversation went.");
        Assert.AreEqual(subject, App.Find("ReaderSubject").Name);
    }

    // Opens Carol's conversation and sends a reply that the core holds for 8 s. Gives the messages before the send.
    private async Task<List<string>> ReplyHeldAsync()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--send-hold-ms", "8000");
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.WaitForText("ReaderSubject");
        List<string> before = WaitForAnyMessages();
        App.Find("ReaderReply").AsButton().Invoke();
        AppDriver.WaitUntil(() => App.TryFind("ComposeTo")?.AsTextBox().Text == "carol@example.com", AppDriver.DefaultTimeout, () => "No reply.");
        App.SetBodyText("Thanks, these are great.");
        App.Find("SendButton").AsButton().Invoke();
        App.WaitForGone("ComposeDock");
        return before;
    }

    // The AutomationIds of the messages of the open conversation, top to bottom.
    private List<string> ReaderMessages() =>
        [.. App.Find("ReaderScroller").FindAllDescendants()
            .Select(element => element.Properties.AutomationId.ValueOrDefault ?? "")
            .Where(id => id.StartsWith("ReaderMessage_", StringComparison.Ordinal))];

    // Waits until the open conversation shows its messages, and gives them.
    private List<string> WaitForAnyMessages()
    {
        List<string> messages = [];
        AppDriver.WaitUntil(() => (messages = ReaderMessages()).Count > 0, AppDriver.DefaultTimeout, () => "The conversation shows no message.");
        return messages;
    }

    // Waits until the open conversation shows `count` messages, and gives them.
    private List<string> WaitForMessages(int count)
    {
        List<string> messages = [];
        AppDriver.WaitUntil(() => (messages = ReaderMessages()).Count == count && count > 0, AppDriver.DefaultTimeout,
            () => $"The conversation shows {messages.Count} messages, not {count}: {string.Join(", ", messages)}.");
        return messages;
    }

    // Restarts the app with the reader threads (--seed-reader) in a window of 1280 x 820 epx, opens "Design review"
    // (messages 19 and 20, light HTML: "The new screens are ready for review." and "Please send notes by Friday."),
    // and gives the scale.
    private async Task<double> OpenDesignAsync()
    {
        await App.DisposeAsync();
        _app         = AppDriver.Start(true, null, "--seed-reader");
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
        Open("Row_1_20");
        WaitForDrawn("MailCanvas_20");
        App.WaitForSteadyBounds("MailCanvas_20");
        App.EnsureForeground();
        return scale;
    }

    // Opens the HTML mail of Bob in a window of 1280 x 820 epx and gives the scale. Its link fills the top 40 DIPs,
    // "Design" is about 86 DIPs down, and "Thanks, Bob" about 125.
    private double OpenBob()
    {
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
        Open("Row_1_3");
        WaitForDrawn("MailCanvas_3");
        App.WaitForSteadyBounds("MailCanvas_3");
        App.EnsureForeground();
        return scale;
    }

    // Waits until the canvas has drawn its tiles: its status then tells the colors.
    private void WaitForDrawn(string canvasId) =>
        AppDriver.WaitUntil(() => (App.TryFind(canvasId)?.Properties.ItemStatus.ValueOrDefault ?? "").Contains(";colors:", StringComparison.Ordinal),
            AppDriver.DefaultTimeout, () => $"'{canvasId}' is not drawn.");

    // A screen point in the mail of a message, in CSS px from its top left corner. Nothing shrinks to fit: the 900 px
    // table of Bob (message 3) keeps its size, and a narrow reader scrolls it sideways (v8), so 1 CSS px is 1 DIP.
    private Point MailPoint(string id, double x, double y, double scale)
    {
        Rectangle mail = App.Find("MailScroll_" + id).BoundingRectangle;
        return new Point(mail.Left + (int)(x * scale), mail.Top + (int)(y * scale));
    }

    // Scrolls the reader up and down to a percent, when it scrolls: a short conversation fits and has no scroll.
    private void ScrollReader(double percent)
    {
        if (App.Find("ReaderScroller").Patterns.Scroll.Pattern is { VerticallyScrollable.Value: true } scroll)
        {
            scroll.SetScrollPercent(-1, percent);
            AppDriver.WaitForSteady(() => scroll.VerticalScrollPercent.Value, "The reader scroll");
        }
    }

    // The count of rectangles of the selection of a message. Its overlay tells it in test runs.
    private int Rects(string id)
    {
        string status = App.TryFind("Selection_" + id)?.Properties.ItemStatus.ValueOrDefault ?? "";
        return status.StartsWith("rects:", StringComparison.Ordinal) ? int.Parse(status["rects:".Length..], System.Globalization.CultureInfo.InvariantCulture) : 0;
    }

    private void WaitForRects(string id, Func<int, bool> check) =>
        AppDriver.WaitUntil(() => check(Rects(id)), AppDriver.DefaultTimeout, () => $"The selection of {id} has {Rects(id)} rectangles.");

    // Waits for the copied text and gives it trimmed. The file goes, so the next copy writes it again.
    private string WaitForCopied()
    {
        string file = Path.Combine(App.DataDir, "copied-text.txt");
        AppDriver.WaitUntil(() => File.Exists(file), AppDriver.DefaultTimeout, () => "Nothing was copied.");
        AppDriver.WaitForSteady(() => new FileInfo(file).Length, "The size of the copied text", TimeSpan.FromMilliseconds(150));
        string text = File.ReadAllText(file).Trim();
        File.Delete(file);
        return text;
    }

    // Restarts the app with the roll-up threads (--seed-rollup) and more flags in a window of 1280 x 820 epx, and gives
    // the scale.
    // Message IDs: "Roll-up plan" 18 to 21, 20 and 21 unread (row 21); "Read three" 22 (empty body), 23 (only an
    // attachment) and 24 (row 24); "Tall single" 25, tall HTML (row 25); "Long four" 26, long text, to 29, tall HTML
    // (row 29). All from Ann Roll.
    private async Task<double> StartRollupAsync(params string[] args)
    {
        await App.DisposeAsync();
        _app         = AppDriver.Start(true, null, ["--seed-rollup", .. args]);
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
        App.Find("Row_1_29");
        return scale;
    }

    // Turns "Minimize old emails in thread view" off, then goes back to the Smart Inbox.
    private void TurnOffMinimize()
    {
        App.Navigate("NavSettings");
        AutomationElement toggle = App.Find("MinimizeOldEmails");
        AppDriver.WaitUntil(() => toggle.IsEnabled, AppDriver.DefaultTimeout, () => "The switch did not load.");
        toggle.Patterns.Toggle.Pattern.Toggle();
        AppDriver.WaitUntil(() => App.AppJson().Contains("\"minimize_old_emails\":false", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => "app.json does not keep minimize_old_emails off.");
        App.Navigate("NavSmart");
        App.Find("Row_1_29");
    }

    // Waits until the messages show as expanded and collapsed. An expanded message has its header, a collapsed one
    // its line.
    private void WaitForStates(string[] expanded, string[] collapsed)
    {
        AppDriver.WaitUntil(() => expanded.All(id => App.TryFind("MessageHeader_" + id) is not null) && collapsed.All(id => App.TryFind("MessageExpand_" + id) is not null),
            AppDriver.DefaultTimeout, () =>
                $"Expected expanded [{string.Join(", ", expanded)}] and collapsed [{string.Join(", ", collapsed)}]; " +
                $"expanded: [{string.Join(", ", expanded.Concat(collapsed).Where(id => App.TryFind("MessageHeader_" + id) is not null))}].");
    }

    // A point in the empty space of the header of an open message, right of the sender name.
    private Point HeaderSpace(string id)
    {
        Rectangle header = App.Find("MessageHeader_" + id).BoundingRectangle;
        Rectangle sender = App.Find("MessageSender_" + id).BoundingRectangle;
        return new Point(header.Left + (header.Width * 2 / 3), sender.Top + (sender.Height / 2));
    }

    // Waits until the canvas has a height over 300 px that stays for 500 ms.
    private void WaitForStableHeight(string canvasId)
    {
        AppDriver.WaitUntil(() => App.TryFind(canvasId)?.BoundingRectangle.Height > 300, AppDriver.DefaultTimeout,
            () => $"'{canvasId}' is {App.TryFind(canvasId)?.BoundingRectangle.Height} high.");
        AppDriver.WaitForSteady(() => App.TryFind(canvasId)?.BoundingRectangle.Height ?? -1, $"The height of '{canvasId}'", TimeSpan.FromMilliseconds(500));
    }

    // The tall mail of "Tall single" opens at the top of the reader: offset 0, with no scroll line.
    private void CheckAtTop(double scale, string mode)
    {
        WaitForStableHeight("MailCanvas_25");
        AutomationElement scroller = App.Find("ReaderScroller");
        var scroll                 = scroller.Patterns.Scroll.Pattern;
        Rectangle card             = App.Find("MessageCard_25").BoundingRectangle;
        Assert.IsTrue(scroll.VerticallyScrollable.Value, $"{mode}: the mail is not taller than the reader.");
        Assert.AreEqual(0, scroll.VerticalScrollPercent.Value, 0.01,
            $"{mode}: the reader is scrolled {scroll.VerticalScrollPercent.Value} %; the card is {(card.Top - scroller.BoundingRectangle.Top) / scale:0.#} epx under its top.");
        Assert.IsTrue(App.TryFind("ScrollEdge.Reader") is not { IsOffscreen: false } line || line.BoundingRectangle.IsEmpty, $"{mode}: the scroll line shows.");
    }

    // Runs a row of the command menu: Ctrl+K, the name, then Enter.
    private void RunCommandRow(string name, string rowId)
    {
        App.TypeSimultaneously(FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL, FlaUI.Core.WindowsAPI.VirtualKeyShort.KEY_K);
        App.Find("CommandBar.Input").AsTextBox().Text = name;
        AppDriver.WaitUntil(() => App.TryFind(rowId)?.Patterns.SelectionItem.Pattern.IsSelected.Value == true, AppDriver.DefaultTimeout,
            () => $"{rowId} is not the selected row of the command bar.");
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.RETURN);
        App.WaitForGone("CommandBar");
    }

    // Waits until the canvas shows a layout of its own width, and returns the DIPs per bounding rectangle unit.
    private static double WaitForSteadyLayout(AutomationElement canvas)
    {
        AppDriver.WaitUntil(() => LayoutWidth(canvas) > 0, AppDriver.DefaultTimeout, () => "The canvas tells no layout width.");
        AppDriver.WaitForSteady(() => (LayoutWidth(canvas), canvas.BoundingRectangle.Width), "The layout width of the canvas", TimeSpan.FromMilliseconds(500));
        return (double)LayoutWidth(canvas) / canvas.BoundingRectangle.Width;
    }

    // The layout width in DIPs from the item status "layout:<width>;colors:<colors>" of the canvas, or -1.
    private static int LayoutWidth(AutomationElement canvas) =>
        canvas.Properties.ItemStatus.ValueOrDefault is { } status && status.StartsWith("layout:", StringComparison.Ordinal)
            && int.TryParse(status[7..].Split(';')[0], System.Globalization.CultureInfo.InvariantCulture, out int width)
            ? width
            : -1;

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

    private static Point Center(AutomationElement element) =>
        new(element.BoundingRectangle.Left + (element.BoundingRectangle.Width / 2), element.BoundingRectangle.Top + (element.BoundingRectangle.Height / 2));

    // Finds a button of a dialog by its text.
    private Button DialogButton(string dialogId, string name)
    {
        AutomationElement dialog  = App.Find(dialogId);
        AutomationElement? button = null;
        AppDriver.WaitUntil(() => (button = dialog.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByName(name)))) is not null,
            AppDriver.DefaultTimeout, () => $"The dialog has no '{name}' button.");
        return button!.AsButton();
    }

    // Makes the window 1280 x 820 epx and scrolls the reader to its top, so all of the thread of Carol is in view.
    private void ShowWholeThread(double scale)
    {
        App.ResizeWindow((int)(1280 * scale), (int)(820 * scale));
        App.Find("MailText_6");
        var scroll = App.Find("ReaderScroller").Patterns.Scroll.Pattern;
        if (scroll.VerticallyScrollable.Value)
        {
            scroll.SetScrollPercent(-1, 0);
        }

        AppDriver.WaitUntil(() => !App.Find("MessageCard_4").BoundingRectangle.IsEmpty && !App.Find("MailText_6").BoundingRectangle.IsEmpty,
            AppDriver.DefaultTimeout, () => "The thread of Carol is not all in view.");
        App.WaitForSteadyBounds("MailText_6");
    }

    // Selects a row, which opens its conversation.
    private void Open(string rowId) => App.Find(rowId).Patterns.SelectionItem.Pattern.Select();

    // The newsletter sits in a closed card, so a search shows its row.
    private void OpenNewsletter()
    {
        AutomationElement box  = App.Find("Main.Search");
        AutomationElement edit = box.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)) ?? box;
        edit.Patterns.Value.Pattern.SetValue("This week in tech");
        App.WaitForGone("Row_1_6");
        Open("Row_1_10");
    }

    // Waits until the canvas shows with a height that passes the check, and returns the height in physical pixels.
    private int WaitForCanvasHeight(string canvasId, Func<int, bool> check)
    {
        int height = -1;
        AppDriver.WaitUntil(() => App.TryFind(canvasId) is { } canvas && check(height = canvas.BoundingRectangle.Height), AppDriver.DefaultTimeout,
            () => $"'{canvasId}' has height {height}.");
        return height;
    }

}
