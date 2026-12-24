using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;

namespace Mail.App.UITests;

/// <summary>
/// The layout of the list as Spark shows it: two-line rows over the full width, the tinted Priority block, the
/// compact rail and the split widths. The tests check structure, not exact pixels.
/// </summary>
/// <remarks>
/// Row IDs come from the seeded mailbox. See <see cref="InboxTests"/>. The window opens at 1280×820 DIP.
/// </remarks>
[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public sealed class LayoutTests
{
    private AppDriver? _app;

    private AppDriver App => _app!;

    /// <summary>
    /// Gets or sets the test context, which MSTest sets. The strip test writes its layout to it.
    /// </summary>
    public TestContext TestContext { get; set; } = null!;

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
    /// In list mode a row has two lines: the sender and the subject side by side on the first, the snippet under them
    /// from the left edge of the sender, and the time at the right end of the first line.
    /// </summary>
    [TestMethod]
    public void ListModeRowsHaveTwoLines()
    {
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        AutomationElement row = null!;
        AppDriver.WaitUntil(() => Text(row = App.Find("Row_1_3"), "Contract review").Left > Text(row, "Bob Stone").Right, AppDriver.DefaultTimeout,
            () => "The row did not change to two lines.");
        Rectangle sender      = Text(row, "Bob Stone");
        Rectangle subject     = Text(row, "Contract review");
        Rectangle snippet     = row.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
            .Select(element => element.BoundingRectangle)
            .FirstOrDefault(box => box.Top >= sender.Bottom - 1 && Math.Abs(box.Left - sender.Left) <= 2);

        Assert.IsTrue(Math.Abs(CenterY(subject) - CenterY(sender)) <= 3, $"The subject {subject} is not on the line of the sender {sender}.");
        Assert.IsTrue(subject.Left > sender.Right, "The subject is not right of the sender.");
        Assert.IsFalse(snippet.IsEmpty, "No snippet line under the sender.");
        Assert.IsTrue(snippet.Bottom <= row.BoundingRectangle.Bottom, "The snippet is outside the row.");
        Assert.IsTrue(row.BoundingRectangle.Height < sender.Height * 4, $"The row {row.BoundingRectangle} is taller than two lines.");
    }

    /// <summary>
    /// In the split view a row has three lines, as in Spark: the sender and the time, then the subject, then the
    /// snippet, each from the left edge of the sender.
    /// </summary>
    [TestMethod]
    public void SplitRowsHaveThreeLines()
    {
        AutomationElement row = App.Find("Row_1_3");
        Rectangle sender      = Text(row, "Bob Stone");
        Rectangle subject     = Text(row, "Contract review");
        Rectangle snippet     = row.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
            .Select(element => element.BoundingRectangle)
            .FirstOrDefault(box => box.Top >= subject.Bottom - 1 && Math.Abs(box.Left - sender.Left) <= 2);

        Assert.IsTrue(subject.Top >= sender.Bottom - 1 && Math.Abs(subject.Left - sender.Left) <= 2, $"The subject {subject} is not under the sender {sender}.");
        Assert.IsFalse(snippet.IsEmpty, "No snippet line under the subject.");
        Assert.IsTrue(snippet.Bottom <= row.BoundingRectangle.Bottom, "The snippet is outside the row.");
    }

    /// <summary>
    /// The splitter sizes the list: a drag makes it wider, up to 464 DIP, Left makes it narrower, down to 362 DIP, and
    /// the width stays after a restart. The pane is a rail, so the reader has room for a list of 464.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task SplitterSizesListAndKeepsWidth()
    {
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        Assert.AreEqual(362, ListWidth(scale), 2, "The list does not start at 362 DIP.");

        // The reader keeps 590 DIP, so the window must be wide enough for a list of 464.
        Rectangle window = App.MainWindow.BoundingRectangle;
        App.ResizeWindow((int)(window.Width * 1.3), window.Height);
        App.ClosePane();
        AppDriver.WaitUntil(() => App.Find("Main.Island").BoundingRectangle.Width / scale > 464 + 590 + 20, AppDriver.DefaultTimeout, () => "The window did not grow.");

        // Right, with the focus on the splitter.
        App.Find("Main.Splitter").Focus();
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.RIGHT);
        AppDriver.WaitUntil(() => Math.Abs(ListWidth(scale) - 370) <= 2, AppDriver.DefaultTimeout, () => $"Right did not make the list wider: {ListWidth(scale):0}.");

        // A drag past the end stops at 464.
        Rectangle splitter = App.Find("Main.Splitter").BoundingRectangle;
        var start          = new Point(splitter.Left + (splitter.Width / 2), splitter.Top + (splitter.Height / 2));
        Mouse.MoveTo(start);
        Mouse.Down(MouseButton.Left);
        for (int i = 0; i < 10; i++)
        {
            SendPointerMove((int)(20 * scale));
        }

        Mouse.Up(MouseButton.Left);
        AppDriver.WaitUntil(() => Math.Abs(ListWidth(scale) - 464) <= 2, AppDriver.DefaultTimeout, () => $"The drag did not stop at 464: {ListWidth(scale):0}.");

        // Left, with the focus on the splitter.
        App.Find("Main.Splitter").Focus();
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.LEFT);
        App.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.LEFT);
        AppDriver.WaitUntil(() => Math.Abs(ListWidth(scale) - 448) <= 2, AppDriver.DefaultTimeout, () => $"Left did not make the list narrower: {ListWidth(scale):0}.");

        // slopwatch-ignore: SW004 The width saves through the core into the store, with no sign the test can read, and the restart must come after the save.
        Thread.Sleep(500);

        _app = await App.RestartAsync();
        App.Find("Row_1_6");
        App.ResizeWindow((int)(window.Width * 1.3), window.Height);
        App.ClosePane();
        AppDriver.WaitUntil(() => Math.Abs(ListWidth(scale) - 448) <= 2, AppDriver.DefaultTimeout, () => $"The width did not stay after a restart: {ListWidth(scale):0}.");
    }

    /// <summary>
    /// The hit area of the splitter is on the reader side, so the scroll bar of the list stays free. UI Automation
    /// reads and sets the list width as a range value, and a drag with the right button does not move it.
    /// </summary>
    [TestMethod]
    public void SplitterSitsOnReaderSideAndGivesWidth()
    {
        double scale       = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        Rectangle splitter = App.Find("Main.Splitter").BoundingRectangle;
        Rectangle divider  = App.Find("Main.ReaderColumn").BoundingRectangle;
        Assert.IsTrue(splitter.Left >= divider.Left, $"The splitter {splitter} covers the list left of the divider {divider}.");
        Assert.AreEqual("Resize the list", App.Find("Main.Splitter").Name);

        var range = App.Find("Main.Splitter").Patterns.RangeValue.Pattern;
        Assert.AreEqual(362, range.Value.Value, 0.5);
        Assert.AreEqual(362, range.Minimum.Value, 0.5);
        Assert.AreEqual(8, range.SmallChange.Value, 0.5);
        Assert.IsTrue(range.Maximum.Value is >= 362 and <= 464, $"The largest width is {range.Maximum.Value}.");

        // The largest width follows the window. Then UI Automation can set a width.
        Rectangle window = App.MainWindow.BoundingRectangle;
        App.ResizeWindow((int)(window.Width * 1.3), window.Height);
        AppDriver.WaitUntil(() => Math.Abs(range.Maximum.Value - 464) < 0.5, AppDriver.DefaultTimeout, () => $"The largest width is {range.Maximum.Value}, not 464.");
        range.SetValue(400);
        AppDriver.WaitUntil(() => Math.Abs(ListWidth(scale) - 400) <= 2, AppDriver.DefaultTimeout, () => $"SetValue did not size the list: {ListWidth(scale):0}.");
        Assert.AreEqual(400, range.Value.Value, 0.5);
        range.SetValue(362);
        splitter = App.Find("Main.Splitter").BoundingRectangle;

        Mouse.MoveTo(new Point(splitter.Left + (splitter.Width / 2), splitter.Top + (splitter.Height / 2)));
        Mouse.Down(MouseButton.Right);
        for (int i = 0; i < 5; i++)
        {
            SendPointerMove((int)(20 * scale));
        }

        Mouse.Up(MouseButton.Right);
        AppDriver.AssertHolds(() => Math.Abs(ListWidth(scale) - 362) <= 2, TimeSpan.FromMilliseconds(300), () => $"A drag with the right button moved the splitter to {ListWidth(scale):0}.");
    }

    // Mouse.MoveTo sets the cursor position, which gives the island no pointer move. SendInput moves the mouse as a
    // hand does, by a distance in pixels to the right. Pointer speed can make the step longer.
    private static void SendPointerMove(int dx)
    {
        var input = new Input { Type = 0, Mouse = new MouseInput { Dx = dx, Flags = 0x0001 } };
        _ = SendInput(1, [input], System.Runtime.InteropServices.Marshal.SizeOf<Input>());

        // slopwatch-ignore: SW004 The moves of a drag come at a hand's pace; moves sent at once reach the island as one.
        Thread.Sleep(50);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint Data;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public MouseInput Mouse;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    // The width of the list column in DIP: from the left of the island to the divider.
    private double ListWidth(double scale) =>
        (App.Find("Main.ReaderColumn").BoundingRectangle.Left - App.Find("Main.Island").BoundingRectangle.Left) / scale;

    /// <summary>
    /// In the split view the list is narrower than the reader, and a row takes the full width of the list from the box
    /// edge to the right padding.
    /// </summary>
    [TestMethod]
    public void SplitListIsNarrowerThanReaderAndRowsFillIt()
    {
        Rectangle list   = App.Find("SmartInboxList").BoundingRectangle;
        Rectangle reader = App.Find("Main.ReaderColumn").BoundingRectangle;
        // A timeline row: the rows of the Pinned and Priority blocks have the insets of the New senders strip.
        Rectangle row    = App.Find("Row_2_1").BoundingRectangle;

        Assert.IsTrue(list.Width < reader.Width, $"The list {list} is not narrower than the reader {reader}.");
        // The rows start on the box edge, 16 in, and end 16 before the right edge of the column.
        double scale = App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;
        Assert.AreEqual(list.Left + (16 * scale), row.Left, Math.Max(1, scale), $"The row {row} does not start on the box edge of the list {list}.");
        Assert.AreEqual(list.Right - (16 * scale), row.Right, Math.Max(1, scale), $"The row {row} does not fill the list {list}.");
    }

    /// <summary>
    /// Priority is a tinted block: its header and its rows take a fill that differs from the list around it.
    /// </summary>
    [TestMethod]
    public void PriorityBlockIsTinted()
    {
        Mouse.MoveTo(new Point(App.Find("TopBar.Title").BoundingRectangle.Left, App.Find("TopBar.Title").BoundingRectangle.Top));

        string failure = "";
        AppDriver.WaitUntil(() => (failure = Check()).Length == 0, AppDriver.DefaultTimeout, () => failure);

        string Check() => DpiAware(() =>
        {
            // The strip of new senders can load later and move the list, so the bounds are read on each try.
            Rectangle label   = App.Find("Section_priority").BoundingRectangle;
            Rectangle bob     = App.Find("Row_1_3").BoundingRectangle;
            Rectangle list    = App.Find("SmartInboxList").BoundingRectangle;
            Rectangle window  = App.MainWindow.BoundingRectangle;
            using Bitmap shot = Capture.Rectangle(window).Bitmap;
            Color Pixel(int x, int y) => shot.GetPixel(x - window.Left, y - window.Top);

            // Left of the block is the plain list. The block starts at the outer margin of the rows.
            Color around = Pixel(list.Left + 2, bob.Top + (bob.Height / 2));
            Color top    = Pixel(label.Right + 16, label.Top + (label.Height / 2));
            Color row    = Pixel(bob.Right - 6, bob.Top + (bob.Height / 2));
            return Near(top, around) ? $"the header {top} has the color of the list {around}."
                : !Near(row, top) ? $"the row of Bob {row} does not have the tint of the header {top}."
                : "";
        });
    }

    /// <summary>
    /// The hover fill of a row in the Pinned or Priority block has rounded top corners, and the block tint
    /// stays whole at the row corners (no notch), in both themes.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task BlockRowHoverIsRounded()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            App.Find("Row_1_6");
            App.EnsureForeground();
            foreach (string id in (string[])["Row_1_2", "Row_1_3"])
            {
                Rectangle bounds = App.Find(id).BoundingRectangle;
                // A real move, so the island sees the pointer enter the row.
                Mouse.MoveTo(new Point(bounds.Right - 60, bounds.Top + (bounds.Height / 2)));
                SendPointerMove(20);
                AppDriver.WaitForSteadyPixels(() => App.Find(id).BoundingRectangle);
                string failure = DpiAware(() => HoverCorner(id));
                App.Screenshot($"task-5-block-hover-{theme}-{id}.png");
                Assert.AreEqual("", failure, $"{theme}, {id}: {failure}");
            }
        }
    }

    // Empty when the hover fill of a row has a rounded top-left corner and the tint fills the row corner, else why not.
    private string HoverCorner(string id)
    {
        Rectangle row     = App.Find(id).BoundingRectangle;
        Rectangle window  = App.MainWindow.BoundingRectangle;
        using Bitmap shot = Capture.Rectangle(window).Bitmap;
        Color Pixel(int x, int y) => shot.GetPixel(x - window.Left, y - window.Top);

        // The tint outside the hover fill, at the left edge, and the hover fill just inside it. Both are read near the
        // corner: the window backdrop under a dark theme is not one flat color.
        int middle = row.Top + (row.Height / 2);
        Color tint = Pixel(row.Left + 1, middle);
        Color fill = Pixel(row.Left + 8, middle);
        if (Near(tint, fill))
        {
            return $"no hover fill: {fill} is the tint {tint}.";
        }

        // The left and top edges of the hover fill.
        int left = Enumerable.Range(row.Left, 20).FirstOrDefault(x => Near(Pixel(x, middle), fill));
        int top  = left == 0 ? 0 : Enumerable.Range(row.Top, 12).FirstOrDefault(y => Near(Pixel(left + 12, y), fill));
        if (top == 0)
        {
            return "the hover fill has no left or top edge.";
        }

        // Each block has one row in the seed, so the row is the end row: its outer bottom corner is rounded.
        return Near(Pixel(row.Left, row.Top), tint) is false ? $"the row corner {Pixel(row.Left, row.Top)} is not the tint {tint}."
            : Near(Pixel(row.Left, row.Bottom - 1), tint) ? "the bottom-left corner of the block is square."
            : Near(Pixel(left, top), fill) ? $"the hover fill corner at ({left - row.Left}, {top - row.Top}) is square."
            : !Near(Pixel(left + 6, top + 6), fill) ? "the hover fill does not fill 6 px in from its corner."
            : "";
    }

    /// <summary>
    /// With two accounts the avatars wear rings. The Notifications bundle icon takes the bounds of a ringed avatar, so
    /// its edges line up with the avatars, in the split view and in list mode.
    /// </summary>
    [TestMethod]
    public void BundleIconAlignsWithAvatars()
    {
        AssertBundleIconAligned(false);
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        App.WaitForStillWindow();
        AssertBundleIconAligned(true);
    }

    /// <summary>
    /// With a long list in list mode, the bundle icon at the bottom still takes the ring size after the reloads of the
    /// start (the rings show once the accounts load).
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task BundleIconAlignsWithAvatarsInLongList()
    {
        await _app!.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--seed-extra", "40"]);
        App.Find("Card_priority");
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");

        // The list makes rows only near the view, so it scrolls to the end, where the Notifications row is.
        App.Find("SmartInboxList").Patterns.Scroll.Pattern.SetScrollPercent(-1, 100);
        App.WaitForStillWindow();
        AssertBundleIconAligned(true);
    }

    // The bundle icon of Notifications starts, ends and is as wide as the ring of a timeline avatar.
    private void AssertBundleIconAligned(bool list)
    {
        App.Find("Bundle_notifications").Patterns.ScrollItem.Pattern.ScrollIntoView();
        App.WaitForSteadyBounds("Bundle_notifications");
        Rectangle icon = App.Find("BundleIcon_notifications").BoundingRectangle;
        Rectangle ring = App.Find("SmartInboxList").FindAllDescendants()
            .Where(element => element.Properties.AutomationId.ValueOrDefault?.StartsWith("AvatarRing_", StringComparison.Ordinal) == true)
            .Select(element => element.BoundingRectangle).Where(box => !box.IsEmpty)
            .OrderBy(box => box.Left).FirstOrDefault(); // A timeline row: the Pinned and Priority rows are inset.
        string mode    = list ? "List" : "Split";
        Assert.AreEqual(ring.Left, icon.Left, 1, $"{mode}: the icon {icon} does not start at the ring {ring}.");
        Assert.AreEqual(ring.Right, icon.Right, 1, $"{mode}: the icon {icon} does not end at the ring {ring}.");
        Assert.AreEqual(ring.Width, icon.Width, 1, $"{mode}: the icon {icon} is not as wide as the ring {ring}.");
    }

    /// <summary>
    /// The New senders strip and the Pinned block have the same insets, the header text of New senders starts where the
    /// date labels start, and "…" ends at the right edge of the blocks. In the split view and in list mode.
    /// </summary>
    [TestMethod]
    public void GatekeeperStripLinesUpWithGroups()
    {
        foreach (bool list in (bool[])[false, true])
        {
            if (list)
            {
                App.SetViewMode("List");
                App.WaitForGone("Main.ReaderColumn");
            }

            // The pointer leaves the list, so no header shows its hover fill or Mark all as done over the tint.
            Rectangle title = App.Find("TopBar.Title").BoundingRectangle;
            Mouse.MoveTo(new Point(title.Left, title.Top));
            App.WaitForStillWindow();
            string mode     = list ? "List" : "Split";
            double scale    = App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;
            double near     = Math.Max(1, scale);
            Rectangle strip = App.Find("Gatekeeper.Strip").BoundingRectangle;
            Rectangle block = App.Find("Row_1_2").BoundingRectangle;
            Assert.AreEqual(block.Left, strip.Left, near, $"{mode}: the strip {strip} does not start at the Pinned block {block}.");
            Assert.AreEqual(block.Right, strip.Right, near, $"{mode}: the strip {strip} does not end at the Pinned block {block}.");
            // The tinted box of Card_pinned has the width of the rows. The edges of the tint, on a line through the
            // header across the list, are the edges of the box. All in physical pixels.
            (int stripLeft, int stripRight, int tintLeft, int tintRight) = DpiAware(() =>
            {
                Rectangle card  = App.Find("Card_pinned").BoundingRectangle;
                Rectangle area  = App.Find("SmartInboxList").BoundingRectangle;
                var line        = new Rectangle(area.Left + 2, card.Bottom - 12, area.Width - 4, 1);
                Rectangle edges = App.Find("Gatekeeper.Strip").BoundingRectangle;
                using CaptureImage image = Capture.Rectangle(line);
                Bitmap pixels            = image.Bitmap;
                // Each side compares with its own end of the line: Mica shows the wallpaper, so the fill outside the
                // box changes across the window.
                Color leftOutside        = pixels.GetPixel(0, 0);
                Color rightOutside       = pixels.GetPixel(pixels.Width - 1, 0);
                bool Tinted(int x, Color outside)
                {
                    Color pixel = pixels.GetPixel(x, 0);
                    return Math.Abs(pixel.R - outside.R) + Math.Abs(pixel.G - outside.G) + Math.Abs(pixel.B - outside.B) > 6;
                }

                int first = Enumerable.Range(0, pixels.Width).FirstOrDefault(x => Tinted(x, leftOutside), -1);
                int last  = Enumerable.Range(0, pixels.Width).LastOrDefault(x => Tinted(x, rightOutside), -1);
                return (edges.Left, edges.Right, line.Left + first, line.Left + last + 1);
            });
            double epx = scale;
            Assert.AreEqual(tintLeft, stripLeft, epx, $"{mode}: the strip starts at {stripLeft}, the Pinned header box at {tintLeft}.");
            Assert.AreEqual(tintRight, stripRight, epx, $"{mode}: the strip ends at {stripRight}, the Pinned header box at {tintRight}.");

            AutomationElement date = App.Find("SmartInboxList").FindAllDescendants()
                .First(element => element.Properties.AutomationId.ValueOrDefault?.StartsWith("DateGroup_", StringComparison.Ordinal) == true);
            Rectangle dateText = Text(date, date.Name);
            Rectangle text     = Text(App.Find("Gatekeeper.Open"), "New senders");
            Assert.AreEqual(dateText.Left, text.Left, near, $"{mode}: 'New senders' {text} does not line up with '{date.Name}' {dateText}.");

            // In physical pixels: with the test process not DPI aware, UI Automation scales each bound on its own and
            // rounds it, which alone can move one edge by a pixel at 125 %.
            string layout = StripLayout();
            TestContext.WriteLine($"{mode}: {layout}");
            (Rectangle edge, Rectangle more) = DpiAware(() => (App.Find("Gatekeeper.Strip").BoundingRectangle, App.Find("Gatekeeper.More").BoundingRectangle));
            Assert.AreEqual(edge.Right, more.Right, 1, $"{mode}: '…' {more} is not at the right edge of the strip {edge} (physical px). {layout}");
        }
    }

    /// <summary>
    /// In list mode the list fills the pane. The room between the list pane and the boxes of the list (the strip, the
    /// Pinned and Priority rows, a timeline row) is the same on the left and on the right, and all the boxes and "…"
    /// end on one right edge.
    /// </summary>
    [TestMethod]
    public void ListFillsPaneInListMode()
    {
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        App.WaitForStillWindow();
        // The list pane spans the island inside its border, so the gaps are measured to the pane. All in physical
        // pixels, so each bound is not rounded on its own.
        Rectangle Bounds(string id) => DpiAware(() => App.Find(id).BoundingRectangle);
        Rectangle pane  = Bounds("SmartInboxList");
        Rectangle strip = Bounds("Gatekeeper.Strip");
        foreach (string id in (string[])["Gatekeeper.Strip", "Row_1_2", "Row_1_3", "Row_2_1"])
        {
            Rectangle box = Bounds(id);
            int left      = box.Left - pane.Left;
            int right     = pane.Right - box.Right;
            Assert.AreEqual(left, right, 1, $"{id} {box}: {left} px on the left, {right} px on the right of the pane {pane}.");
            Assert.AreEqual(strip.Right, box.Right, 1, $"{id} {box} does not end with the strip {strip}.");
        }

        Rectangle more = Bounds("Gatekeeper.More");
        Assert.AreEqual(strip.Right, more.Right, 1, $"'…' {more} does not end with the strip {strip}.");
        App.Screenshot("LayoutTests-list-mode.png");
    }

    /// <summary>
    /// The content goes all the way to the left. In the split view and in list mode the boxes of the list (the
    /// strip, the new-sender card, the block rows and a timeline row) have the same room on the left of the list pane as
    /// on the right: 16 epx.
    /// </summary>
    [TestMethod]
    public void CardsHaveEqualSideGaps()
    {
        foreach (bool list in (bool[])[false, true])
        {
            if (list)
            {
                App.SetViewMode("List");
                App.WaitForGone("Main.ReaderColumn");
            }

            App.WaitForStillWindow();
            string mode  = list ? "List" : "Split";
            double scale = DpiAware(() => App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0);
            Rectangle Bounds(string id) => DpiAware(() => App.Find(id).BoundingRectangle);
            Rectangle pane = Bounds("SmartInboxList");
            foreach (string id in (string[])["Gatekeeper.Strip", "GkCard_1_11", "Row_1_2", "Row_1_3", "Row_2_1"])
            {
                // Each box ends on the right with the room of the pane, except a new sender card: it is one of the
                // cards in the strip, so it has the right edge of the rows to compare its left with.
                Rectangle box = Bounds(id);
                double left   = (box.Left - pane.Left) / scale;
                double right  = (pane.Right - (id == "GkCard_1_11" ? Bounds("Row_1_3") : box).Right) / scale;
                Assert.AreEqual(right, left, 1, $"{mode}: {id} {box} has {left:0.#} epx on the left and the rows {right:0.#} epx on the right of the pane {pane}.");
                Assert.AreEqual(16, right, 1, $"{mode}: the right room is {right:0.#} epx, not 16.");
            }
        }
    }

    /// <summary>
    /// The reader lines up with the list. In the split view the message card has the room of the list rows in its
    /// own pane (16 epx on each side), the subject starts on the card edge as the list title does, and the avatar
    /// and the text of the message start 8 into the card, as the avatars of the rows do. On a full page (list mode)
    /// the card starts and ends with the rows of list mode, the avatar and the text start on the avatar edge of the
    /// list, the arrow of Back starts on it too, and the subject starts 8 after Back. In both, the last action icon ends
    /// 12 before the card's right edge.
    /// </summary>
    [TestMethod]
    public void ReaderAlignsWithList()
    {
        string[] actions = ["TopBar.Done", "TopBar.Pin", "TopBar.Snooze", "TopBar.Trash", "TopBar.Spam", "TopBar.DarkToggle", "TopBar.More", "TopBar.Reply", "TopBar.ReplyAll", "TopBar.Forward"];
        int LastAction() => actions.Select(id => App.TryFind(id)).Where(element => element is { IsOffscreen: false })
            .Max(element => element!.BoundingRectangle.Right);
        double scale = DpiAware(() => App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0);

        // Split view.
        AutomationElement carol = App.Find("Row_1_6");
        carol.Patterns.SelectionItem.Pattern.Select();
        App.Find("MailText_6");
        App.WaitForStillWindow();
        (Rectangle column, Rectangle card, int avatar, int text, int subject, int action) = DpiAware(() => (
            App.Find("Main.ReaderColumn").BoundingRectangle, App.Find("MessageCard_6").BoundingRectangle,
            App.Find("MessageAvatar_6").BoundingRectangle.Left, App.Find("MailText_6").BoundingRectangle.Left,
            App.Find("ReaderSubject").BoundingRectangle.Left, LastAction()));
        string split = $"column {column}, card {card}, avatar {avatar}, text {text}, subject {subject}, action {action}";
        Assert.AreEqual(16, (card.Left - column.Left) / scale, 1.5, $"Split: the card is not 16 epx into the reader: {split}.");
        Assert.AreEqual(16, (column.Right - card.Right) / scale, 1.5, $"Split: the card does not end 16 epx before the right edge: {split}.");
        foreach (int left in (int[])[avatar, text])
        {
            Assert.AreEqual(card.Left + (20 * scale), left, 1.5 * scale, $"Split: the reader text is off the edge 20 into the card: {split}.");
        }

        Assert.AreEqual(card.Left, subject, 1.5 * scale, $"Split: the subject is off the card edge: {split}.");

        Assert.AreEqual(card.Right, action, 1.5 * scale, $"Split: the last button does not end on the card edge: {split}.");
        App.Screenshot("LayoutTests-r32-reader-split-light.png");

        // Full page, matched with list mode.
        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        App.WaitForStillWindow();
        (Rectangle row, int edge) = DpiAware(() => (App.Find("Row_1_3").BoundingRectangle, App.Find("AvatarRing_1_3").BoundingRectangle.Left));
        OpenWithEnter("Row_1_6");
        App.Find("Page.Thread");
        App.Find("MailText_6");
        App.WaitForStillWindow();
        Rectangle back;
        (card, avatar, text, subject, action, back) = DpiAware(() => (
            App.Find("MessageCard_6").BoundingRectangle, App.Find("MessageAvatar_6").BoundingRectangle.Left,
            App.Find("MailText_6").BoundingRectangle.Left, App.Find("ReaderSubject").BoundingRectangle.Left, LastAction(),
            App.Find("ReaderBack").BoundingRectangle));
        string page = $"list row {row}, list edge {edge}, card {card}, avatar {avatar}, text {text}, subject {subject}, action {action}, Back {back}";
        Assert.AreEqual(row.Left, card.Left, 1.5 * scale, $"Page: the card does not start with the list rows: {page}.");
        Assert.AreEqual(row.Right, card.Right, 1.5 * scale, $"Page: the card does not end with the list rows: {page}.");
        // The avatar and the text of the message, the list avatars and the arrow of Back share one edge.
        Assert.AreEqual(edge, avatar, 1.5 * scale, $"Page: the avatar is off the list avatar edge: {page}.");
        Assert.AreEqual(edge, text, 1.5 * scale, $"Page: the text is off the list avatar edge: {page}.");
        Assert.AreEqual(edge, back.Left + (20 * scale), 1.5 * scale, $"Page: Back is off the row edge, 20 before the list avatar edge: {page}.");
        Assert.AreEqual(back.Right + (8 * scale), subject, 1.5 * scale, $"Page: the subject does not start 8 after Back: {page}.");
        Assert.AreEqual(card.Right, action, 1.5 * scale, $"Page: the last button does not end on the card edge: {page}.");
        App.Screenshot("LayoutTests-r32-reader-full-light.png");

        // The screenshots of the report: the list and the reader in both themes, only when a report asks for them.
        if (Environment.GetEnvironmentVariable("MAIL_SCREENSHOT_DIR") is { Length: > 0 })
        {
            foreach (string theme in (string[])["light", "dark"])
            {
                App.DisposeAsync().AsTask().GetAwaiter().GetResult();
                _app = AppDriver.Start(true, null, "--theme", theme);
                App.Find("Row_1_6");
                App.EnsureForeground();
                App.Screenshot($"LayoutTests-r31-list-{theme}.png");
                App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
                App.Find("MailText_6");
                App.Screenshot($"LayoutTests-r32-reader-split-{theme}.png");
                App.SetViewMode("List");
                App.WaitForGone("Main.ReaderColumn");
                App.Navigate("NavSmart");
                App.Find("Row_1_6");
                App.Screenshot($"LayoutTests-r31-list-mode-{theme}.png");
                OpenWithEnter("Row_1_6");
                App.Find("MailText_6");
                App.Screenshot($"LayoutTests-r32-reader-full-{theme}.png");
            }
        }
    }

    /// <summary>
    /// The list starts higher. The scroll line at the top of the list sits 12 epx under the scope line, and the
    /// first element of the list starts 12 epx under the line (the user's 12 px above and below the line): the New
    /// senders strip, the Pinned block when the Gatekeeper is off, and the first date header of a bundle page. The strip keeps
    /// its 24 epx to the Pinned block. Nothing overlaps the scope.
    /// </summary>
    [TestMethod]
    public void ListStartsHigher()
    {
        double scale = App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;
        double Gap(int top) => (top - App.Find("SmartInboxList").BoundingRectangle.Top) / scale;
        double PinnedTop() => CenterY(App.Find("Section_pinned").BoundingRectangle) - (19 * scale);

        Rectangle subtitle = App.Find("TopBar.Subtitle").BoundingRectangle;
        double line        = (App.Find("SmartInboxList").BoundingRectangle.Top - subtitle.Bottom) / scale;
        Assert.AreEqual(12, line, 1.5, $"The line is {line:0.#} epx under the scope, not 12.");

        Rectangle strip = App.Find("Gatekeeper.Strip").BoundingRectangle;
        Assert.AreEqual(16, Gap(strip.Top), 1.5, $"The strip starts {Gap(strip.Top):0.#} epx under the line, not 16 (v8 item 5).");
        Assert.AreEqual(24, (PinnedTop() - strip.Bottom) / scale, 1.5, $"The Pinned block starts {(PinnedTop() - strip.Bottom) / scale:0.#} epx under the strip, not 24.");

        App.Navigate("NavSettings");
        AutomationElement toggle = App.Find("GatekeeperToggle");
        toggle.Patterns.Toggle.Pattern.Toggle();
        AppDriver.WaitUntil(() => toggle.Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.Off, AppDriver.DefaultTimeout, () => "The Gatekeeper is still on.");
        App.Navigate("NavSmart");
        App.Find("Section_pinned");
        App.WaitForGone("Gatekeeper.Strip");
        AppDriver.WaitUntil(() => Math.Abs(Gap((int)PinnedTop()) - 16) <= 1.5, AppDriver.DefaultTimeout,
            () => $"Without the strip the Pinned block starts {Gap((int)PinnedTop()):0.#} epx under the line, not 16.");

        AutomationElement bundle = App.Find("Bundle_notifications");
        bundle.Patterns.ScrollItem.Pattern.ScrollIntoView();
        bundle.Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "Bundle_notifications", AppDriver.DefaultTimeout,
            () => "The focus is not on the Notifications row.");
        App.Type(VirtualKeyShort.RETURN);
        App.Find("Page.Bundle_notifications");
        AutomationElement? label = null;
        AppDriver.WaitUntil(() => (label = FirstDateLabel()) is not null, AppDriver.DefaultTimeout, () => "The Notifications page shows no date header.");
        Assert.AreEqual(16, Gap(label!.BoundingRectangle.Top), 1.5, $"The first date header '{label.Name}' starts {Gap(label.BoundingRectangle.Top):0.#} epx under the line, not 16.");
        Assert.IsTrue(App.Find("SmartInboxList").BoundingRectangle.Top > App.Find("TopBar.Subtitle").BoundingRectangle.Bottom, "The list overlaps the scope.");

        // The screenshots of the report, in the light and the dark theme, only when a report asks for them.
        if (Environment.GetEnvironmentVariable("MAIL_SCREENSHOT_DIR") is { Length: > 0 })
        {
            foreach (string theme in (string[])["light", "dark"])
            {
                App.DisposeAsync().AsTask().GetAwaiter().GetResult();
                _app = AppDriver.Start(true, null, "--theme", theme);
                App.Find("Gatekeeper.Strip");
                App.EnsureForeground();
                App.Screenshot($"LayoutTests-list-top-{theme}.png");
            }
        }
    }

    // The label of the first date header of the list.
    private AutomationElement? FirstDateLabel()
    {
        AutomationElement? header = App.Find("SmartInboxList").FindFirstDescendant(cf => cf.ByAutomationId("DateGroup_", PropertyConditionFlags.MatchSubstring));
        return header?.FindFirstDescendant(cf => cf.ByControlType(ControlType.Text).And(cf.ByName(header.Name)));
    }

    /// <summary>
    /// With one account, in list mode and in the split view: with no rings the 32 px avatars and the group icons
    /// still start on the avatar edge, 20 into the cards, with the page title, "New senders" and the date labels. The
    /// avatar column ends 4 epx right of the avatar, so the sender name sits 4 + 12 epx right of it, as with rings. The
    /// row content ends as far from the right of the row as the avatar starts from its left.
    /// </summary>
    [TestMethod]
    public void OneAccountSharesAvatarEdge()
    {
        SignOutSecondAccount();

        foreach (bool list in (bool[])[false, true])
        {
            if (list)
            {
                App.SetViewMode("List");
                App.WaitForGone("Main.ReaderColumn");
            }

            // The list starts at its top, so the Gatekeeper strip shows.
            var scroll = App.Find("SmartInboxList").Patterns.Scroll.Pattern;
            scroll.SetScrollPercent(-1, 0);
            App.WaitForStillWindow();
            string mode  = list ? "List" : "Split";
            double scale = App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;
            AutomationElement date = App.Find("SmartInboxList").FindAllDescendants()
                .First(element => element.Properties.AutomationId.ValueOrDefault?.StartsWith("DateGroup_", StringComparison.Ordinal) == true);
            int cardEdge = App.Find("Row_1_2").BoundingRectangle.Left;
            double Shown(string rowId, string id)
            {
                App.Find(rowId).Patterns.ScrollItem.Pattern.ScrollIntoView();
                App.WaitForSteadyBounds(rowId);
                return App.Find(id).BoundingRectangle.Left;
            }

            var edges    = new Dictionary<string, double>
            {
                ["page icon"]           = App.Find("TopBar.Icon").BoundingRectangle.Left,
                ["New senders"]         = Text(App.Find("Gatekeeper.Open"), "New senders").Left,
                ["date"]                = Text(date, date.Name).Left,
                ["timeline avatar"]     = Shown("Row_1_6", "Avatar_1_6"),
                ["Notifications icon"]  = Shown("Bundle_notifications", "BundleIcon_notifications"),
                ["Pinned avatar"]       = Shown("Row_1_2", "Avatar_1_2"),
            };
            string all = string.Join(", ", edges.Select(edge => $"{edge.Key} {edge.Value:0}"));
            foreach ((string name, double left) in edges)
            {
                Assert.AreEqual(cardEdge + (20 * scale), left, Math.Max(1, scale), $"{mode}: {name} is off the avatar edge, 20 into the card at {cardEdge}: {all}.");
            }

            // The avatar column ends 4 epx right of the avatar, as it does with rings, and the text has 12 epx padding.
            Shown("Row_1_6", "Avatar_1_6");
            AutomationElement avatar = App.Find("Avatar_1_6");
            double gap = Text(App.Find("Row_1_6"), avatar.Name).Left - avatar.BoundingRectangle.Right;
            Assert.AreEqual(16 * scale, gap, Math.Max(1, scale), $"{mode}: the sender name is {gap:0} px right of the avatar, not 4 + 12 epx.");

            // The right gap of the row content matches the left gap.
            AutomationElement row = App.Find("Row_1_6");
            int right = row.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Max(text => text.BoundingRectangle.Right);
            Assert.AreEqual(avatar.BoundingRectangle.Left - row.BoundingRectangle.Left, row.BoundingRectangle.Right - right, Math.Max(1.5, scale),
                $"{mode}: the row {row.BoundingRectangle} has its content from {avatar.BoundingRectangle.Left} to {right}, with gaps that differ.");
        }
    }

    /// <summary>
    /// The unread dots with two accounts and with one, in the light and the dark theme, with the mouse over a row so its
    /// highlight shows. Only with <c>MAIL_SCREENSHOT_DIR</c>.
    /// </summary>
    [TestMethod]
    public void CaptureUnreadDots()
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
            foreach (string accounts in (string[])["two", "one"])
            {
                if (accounts == "one")
                {
                    SignOutSecondAccount();
                }

                App.Find("Row_1_6").Patterns.ScrollItem.Pattern.ScrollIntoView();
                Rectangle row = App.Find("Row_1_6").BoundingRectangle;
                Mouse.MoveTo(new Point(row.Left + (row.Width / 2), row.Top + (row.Height / 2)));
                App.Screenshot($"final-unread-dots-{accounts}-{theme}.png");
            }
        }
    }

    // Signs out account 2, then waits for the Smart Inbox rows without account rings.
    private void SignOutSecondAccount()
    {
        App.Navigate("NavSettings");
        App.ExpandSetting("AccountExpander_2");
        App.Find("SignOutButton_2").AsButton().Invoke();
        AutomationElement dialog = App.Find("SignOutDialog");
        AutomationElement? signOut = null;
        AppDriver.WaitUntil(() => (signOut = dialog.FindFirstDescendant(cf => cf.ByName("Sign out").And(cf.ByControlType(ControlType.Button)))) is not null,
            AppDriver.DefaultTimeout, () => "The dialog has no Sign out button.");
        signOut!.AsButton().Invoke();
        App.WaitForGone("AccountEmail_2");
        App.Navigate("NavSmart");
        App.Find("Row_1_6");
        AppDriver.WaitUntil(() => App.TryFind("AvatarRing_1_6") is null, AppDriver.DefaultTimeout, () => "The rows still show rings.");
    }

    /// <summary>
    /// In list mode and in the split view: the boxes (the strip, the new-sender card, the block rows and a
    /// timeline row) start at one x, the card edge. The icons of the Pinned and Priority headers, the avatars inside the
    /// blocks and out, the page title, its scope, "New senders" and a date label start at one x 8 further in, the
    /// avatar edge.
    /// </summary>
    [TestMethod]
    public void ContentSharesOneLeftEdge()
    {
        foreach (bool list in (bool[])[false, true])
        {
            if (list)
            {
                App.SetViewMode("List");
                App.WaitForGone("Main.ReaderColumn");
            }

            App.WaitForStillWindow();
            string mode  = list ? "List" : "Split";
            double scale = App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;

            // The list starts 4 lower, so the timeline row can sit just under the view.
            App.Find("Row_2_1").Patterns.ScrollItem.Pattern.ScrollIntoView();
            App.WaitForSteadyBounds("Row_2_1");
            double timeline = App.Find("AvatarRing_2_1").BoundingRectangle.Left;
            App.Find("SmartInboxList").Patterns.Scroll.Pattern.SetScrollPercent(-1, 0);
            App.WaitForStillWindow();
            AutomationElement date = App.Find("SmartInboxList").FindAllDescendants()
                .First(element => element.Properties.AutomationId.ValueOrDefault?.StartsWith("DateGroup_", StringComparison.Ordinal) == true);

            var edges = new Dictionary<string, double>
            {
                ["Pinned icon"]     = App.FindRaw(App.Find("Card_pinned"), "SectionIcon_pinned").BoundingRectangle.Left,
                ["Priority icon"]   = App.FindRaw(App.Find("Card_priority"), "SectionIcon_priority").BoundingRectangle.Left,
                ["timeline avatar"] = timeline,
                ["Pinned avatar"]   = App.Find("AvatarRing_1_2").BoundingRectangle.Left,
                ["Priority avatar"] = App.Find("AvatarRing_1_3").BoundingRectangle.Left,
            };
            string all = string.Join(", ", edges.Select(edge => $"{edge.Key} {edge.Value:0}"));
            foreach ((string name, double left) in edges)
            {
                Assert.AreEqual(edges["Pinned avatar"], left, Math.Max(1, scale), $"{mode}: {name} is off the content edge: {all}.");
            }

            // The icon of the page title, its scope, the date labels and "New senders" start on the avatar edge, 8 into the
            // cards.
            var headers = new Dictionary<string, int>
            {
                ["page icon"] = App.Find("TopBar.Icon").BoundingRectangle.Left,
                ["scope"]     = App.Find("TopBar.Subtitle").BoundingRectangle.Left,
                ["date"]      = Text(date, date.Name).Left,
            };
            int cardEdge = App.Find("Row_1_2").BoundingRectangle.Left;
            string heads = string.Join(", ", headers.Select(header => $"{header.Key} {header.Value}"));
            foreach ((string name, int left) in headers)
            {
                Assert.AreEqual(edges["Pinned avatar"], left, Math.Max(1, scale), $"{mode}: the {name} header is off the avatar edge {edges["Pinned avatar"]}: {heads}.");
            }

            Assert.AreEqual(edges["Pinned avatar"], Text(App.Find("Gatekeeper.Open"), "New senders").Left, Math.Max(1, scale), $"{mode}: New senders is off the avatar edge {edges["Pinned avatar"]} (card edge {cardEdge}).");
            Assert.AreEqual(cardEdge + (20 * scale), edges["Pinned avatar"], Math.Max(1, scale), $"{mode}: the avatars are not 20 into the cards at {cardEdge}: {all}.");

            var boxes = new Dictionary<string, int>
            {
                ["strip"]    = App.Find("Gatekeeper.Strip").BoundingRectangle.Left,
                ["Pinned"]   = App.Find("Row_1_2").BoundingRectangle.Left,
                ["Priority"] = App.Find("Row_1_3").BoundingRectangle.Left,
                ["timeline"] = App.Find("Row_2_1").BoundingRectangle.Left,
                ["new card"] = App.Find("GkCard_1_11").BoundingRectangle.Left,
            };
            string sides = string.Join(", ", boxes.Select(box => $"{box.Key} {box.Value}"));
            foreach ((string name, int left) in boxes)
            {
                Assert.AreEqual(boxes["strip"], left, Math.Max(1, scale), $"{mode}: the {name} box is off the one box edge: {sides}.");
            }

            App.Screenshot($"LayoutTests-edge-{mode.ToLowerInvariant()}.png");
            App.Screenshot($"task-8-labels-{mode.ToLowerInvariant()}.png");
        }
    }

    /// <summary>
    /// In the light and the dark theme: the split view, list mode, a group page and a full-page email. Back of
    /// the group page and Back of the full page are at one spot, and the title of the group page, the subject of the
    /// full page and the date label of the list start at one x. Each view is saved as a screenshot for the report.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task PageEdgesInBothThemes()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            App.Find("Row_1_6");
            Rectangle area = App.Find("SmartInboxList").BoundingRectangle;
            Shot($"LayoutTests-split-{theme}.png", area);

            App.SetViewMode("List");
            App.WaitForGone("Main.ReaderColumn");
            App.Navigate("NavSmart");
            App.Find("Row_1_6");
            area = App.Find("SmartInboxList").BoundingRectangle;
            AutomationElement date = App.Find("SmartInboxList").FindAllDescendants()
                .First(element => element.Properties.AutomationId.ValueOrDefault?.StartsWith("DateGroup_", StringComparison.Ordinal) == true);
            int edge = Text(date, date.Name).Left;
            Shot($"LayoutTests-list-{theme}.png", area);

            OpenWithEnter("Bundle_notifications");
            App.Find("Page.Bundle_notifications");
            Rectangle group = App.Find("ListBack").BoundingRectangle;
            int title       = App.Find("TopBar.Icon").BoundingRectangle.Left;
            Shot($"LayoutTests-group-{theme}.png", area);

            App.GoBack();
            App.WaitForGone("Page.Bundle_notifications");
            OpenWithEnter("Row_1_6");
            App.Find("Page.Thread");
            App.Find("MailText_6");
            Rectangle page = App.Find("ReaderBack").BoundingRectangle;
            int subject    = App.Find("ReaderSubject").BoundingRectangle.Left;
            Shot($"LayoutTests-page-{theme}.png", area);

            // Back starts on the edge of the row highlights, 20 before the date label, and the title and the subject
            // start 8 after Back.
            double scale = App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;
            Assert.AreEqual(group.Left, page.Left, 1, $"{theme}: Back of the group page {group} and of the full page {page} differ.");
            Assert.AreEqual(group.Top, page.Top, 1, $"{theme}: Back of the group page {group} and of the full page {page} differ.");
            Assert.AreEqual(edge, group.Left + (20 * scale), 1.5 * scale, $"{theme}: Back {group} is off the row edge, 20 before the date label at {edge}.");
            Assert.AreEqual(group.Right + (8 * scale), title, 1.5 * scale, $"{theme}: the group title starts at {title}, Back ends at {group.Right}.");
            Assert.AreEqual(group.Right + (8 * scale), subject, 1.5 * scale, $"{theme}: the subject starts at {subject}, Back ends at {group.Right}.");
        }

        // The pointer goes to the empty end of the list, so no row shows its hover fill in the screenshot.
        void Shot(string file, Rectangle list)
        {
            Mouse.MoveTo(new Point(list.Left + (list.Width / 2), list.Bottom - 20));
            App.Screenshot(file);
        }
    }

    // Puts the keyboard focus on a row and presses Enter, which opens it.
    private void OpenWithEnter(string rowId)
    {
        AutomationElement row = App.Find(rowId);
        row.Patterns.ScrollItem.Pattern.ScrollIntoView();
        row.Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == rowId, AppDriver.DefaultTimeout,
            () => $"The focus is not on {rowId}.");
        App.Type(VirtualKeyShort.RETURN);
    }

    /// <summary>
    /// No scroller of Leaf Mail turns a normal wheel turn into a sideways scroll. Every scroller in view that can
    /// scroll sideways stays where it is when the wheel turns over it: in the split view, the reader (a
    /// strip of eight attachments in a narrow window), list mode, Settings and Compose. Each place must have its
    /// target. The scroller of a text box is hidden from UI Automation, so a long one-line text box (the Google client
    /// ID in Settings, the Subject in Compose) is checked with pixels: its text must not move. The Compose Subject box
    /// did not scroll sideways even with the fix off (0 px changed), so that step only guards against a later change.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task NoScrollerTurnsWheelSideways()
    {
        // Four new senders make the card strip wider than the list column. A narrow window makes the eight attachments
        // of "Files for the review" wider than the reader. The table of Bob is no target: it shrinks to fit the reader.
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--seed-extra", "40", "--seed-reader"]);
        App.Find("Card_priority");
        App.LaunchAgain("--new-senders", "3");
        AppDriver.WaitUntil(() => App.TryFind("Gatekeeper.Open")?.Name == "New senders, 4", AppDriver.DefaultTimeout,
            () => $"The strip is '{App.TryFind("Gatekeeper.Open")?.Name}'.");
        RequireScrollers("Split", "Gatekeeper.Scroller");

        App.ResizeWindow(800, 820);

        // The extra seed comes first, so the ids of the reader seed move: the row is found by its subject.
        AutomationElement files = App.Find("SmartInboxList").FindAllDescendants()
            .First(row => (row.Properties.AutomationId.ValueOrDefault ?? "").StartsWith("Row_", StringComparison.Ordinal) && row.Name.Contains("Files for the review", StringComparison.Ordinal));
        string id = files.Properties.AutomationId.Value[(files.Properties.AutomationId.Value.LastIndexOf('_') + 1)..];
        files.Patterns.ScrollItem.Pattern.ScrollIntoView();
        files.Patterns.SelectionItem.Pattern.Select();
        AppDriver.WaitUntil(() => App.TryFind("Attachments_" + id)?.Patterns.Scroll.PatternOrDefault?.HorizontallyScrollable.ValueOrDefault == true,
            AppDriver.DefaultTimeout, () => $"The attachments of row {id} do not scroll sideways.");
        RequireScrollers("Attachments", "Attachments_" + id);

        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        App.Navigate("NavSmart");
        App.Find("Gatekeeper.Scroller");
        RequireScrollers("List", "Gatekeeper.Scroller");

        App.Navigate("NavSettings");
        AutomationElement google = App.Find("GoogleSignInExpander");
        google.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
        if (google.Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value != ExpandCollapseState.Expanded)
        {
            google.Patterns.ExpandCollapse.Pattern.Expand();
        }

        CheckTextBox("Settings", "GoogleClientId");

        // Compose: a guard only. This box did not scroll sideways even with the fix off.
        App.Navigate("NavSmart");
        App.Find("TopBar.Compose").Patterns.Invoke.Pattern.Invoke();
        CheckTextBox("Compose", "ComposeSubject");
    }

    /// <summary>
    /// The hover fill of Done in the top bar is not cut at its bottom, in the split view and on a thread page
    /// in list mode, in both themes.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task TopBarActionsNotClipped()
    {
        foreach (string theme in (string[])["light", "dark"])
        {
            await App.DisposeAsync();
            _app = AppDriver.Start(true, null, "--theme", theme);
            App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
            App.Find("ReaderMessage_6");
            App.EnsureForeground();
            Assert.AreEqual("", HoverDone($"task-3-topbar-hover-split-{theme}.png"), $"{theme}, split view.");

            App.SetViewMode("List");
            App.WaitForGone("Main.ReaderColumn");
            AutomationElement row = App.Find("Row_1_6");
            row.Focus();
            App.Type(VirtualKeyShort.RETURN);
            App.Find("Page.Thread");
            App.Find("ReaderMessage_6");
            Assert.AreEqual("", HoverDone($"task-3-topbar-hover-thread-{theme}.png"), $"{theme}, thread page.");
        }
    }

    // Hovers Done with a real move. Empty when its hover fill reaches its bottom edge and stops there, else why not. The
    // fill is faint in the light theme, so the check compares the same pixels without and with the hover.
    private string HoverDone(string screenshot)
    {
        Rectangle away = App.Find("Main.MenuButton").BoundingRectangle;
        Mouse.MoveTo(new Point(away.Left + (away.Width / 2), away.Bottom + 40));
        AppDriver.WaitForSteadyPixels(() => App.Find("TopBar.Done").BoundingRectangle);
        (Color Edge, Color Below) Sample() => DpiAware(() =>
        {
            Rectangle box     = App.Find("TopBar.Done").BoundingRectangle;
            double scale      = App.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;
            Rectangle window  = App.MainWindow.BoundingRectangle;
            using Bitmap shot = Capture.Rectangle(window).Bitmap;
            int x             = box.Left + (int)(6 * scale) - window.Left;
            return (shot.GetPixel(x, box.Bottom - (int)(2 * scale) - window.Top), shot.GetPixel(x, box.Bottom + (int)(3 * scale) - window.Top));
        });

        (Color edge, Color below) = Sample();
        Rectangle done = App.Find("TopBar.Done").BoundingRectangle;
        Mouse.MoveTo(new Point(done.Right - 6, done.Top + (done.Height / 2)));
        SendPointerMove(-2);
        AppDriver.WaitForSteadyPixels(() => App.Find("TopBar.Done").BoundingRectangle);
        (Color hoverEdge, Color hoverBelow) = Sample();
        App.Screenshot(screenshot);
        // The light fill is a few levels off the backdrop, so any change counts.
        static int Diff(Color a, Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
        return Diff(edge, hoverEdge) < 2 ? $"the hover fill stops before the bottom: {hoverEdge} at 2 px above it, as without the hover."
            : Diff(below, hoverBelow) > 1 ? $"the hover fill runs past the bottom of Done: {hoverBelow}, {below} without the hover."
            : "";
    }

    /// <summary>
    /// A sideways wheel never scrolls up or down: over the rows of the list half way down, over the reader
    /// with a short mail and over Settings. Shift+wheel over the list leaves it too.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task NoScrollerTurnsSidewaysWheelVertical()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--seed-extra", "40"]);
        App.Find("Card_priority");
        App.EnsureForeground();
        AutomationElement list = App.Find("SmartInboxList");
        AppDriver.WaitUntil(() => list.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout, () => "The list does not scroll.");
        list.Patterns.Scroll.Pattern.SetScrollPercent(-1, 50);
        AppDriver.WaitForSteady(() => list.Patterns.Scroll.Pattern.VerticalScrollPercent.Value, "The list scroll");
        AssertStill("the list", list, () => Mouse.HorizontalScroll(2));
        AssertStill("the list", list, () => Mouse.HorizontalScroll(-2));
        AssertStill("the list, Shift+wheel", list, () =>
        {
            Keyboard.Press(VirtualKeyShort.SHIFT);
            Mouse.Scroll(-2);
            Keyboard.Release(VirtualKeyShort.SHIFT);
        });

        // The reader, with the short mail of a row in view
        list.FindAllDescendants().First(found => (found.Properties.AutomationId.ValueOrDefault ?? "").StartsWith("Row_", StringComparison.Ordinal) && !found.IsOffscreen)
            .Patterns.SelectionItem.Pattern.Select();
        AutomationElement reader = App.Find("ReaderScroller");
        App.WaitForStillWindow();
        AssertStill("the reader", reader, () => Mouse.HorizontalScroll(2));

        App.Navigate("NavSettings");
        AutomationElement settings = App.Find("Settings.Scroller");
        AppDriver.WaitUntil(() => settings.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout, () => "Settings does not scroll.");
        settings.Patterns.Scroll.Pattern.SetScrollPercent(-1, 50);
        AppDriver.WaitForSteady(() => settings.Patterns.Scroll.Pattern.VerticalScrollPercent.Value, "The Settings scroll");
        AssertStill("Settings", settings, () => Mouse.HorizontalScroll(2));
    }

    /// <summary>
    /// A sideways wheel still scrolls what scrolls sideways: the Gatekeeper strip and a wide mail.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task SidewaysWheelStillScrollsSideways()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--seed-extra", "40", "--seed-reader"]);
        App.Find("Card_priority");
        App.LaunchAgain("--new-senders", "3");
        AppDriver.WaitUntil(() => App.TryFind("Gatekeeper.Open")?.Name == "New senders, 4", AppDriver.DefaultTimeout,
            () => $"The strip is '{App.TryFind("Gatekeeper.Open")?.Name}'.");
        AutomationElement strip = App.Find("Gatekeeper.Scroller");
        AppDriver.WaitUntil(() => strip.Patterns.Scroll.Pattern.HorizontallyScrollable.Value, AppDriver.DefaultTimeout, () => "The strip does not scroll sideways.");
        AssertMovesSideways("the Gatekeeper strip", strip);

        App.ResizeWindow(800, 820);
        AutomationElement row = App.Find("SmartInboxList").FindAllDescendants()
            .First(row => (row.Properties.AutomationId.ValueOrDefault ?? "").StartsWith("Row_", StringComparison.Ordinal) && row.Name.Contains("Files for the review", StringComparison.Ordinal));
        string rowId = row.Properties.AutomationId.Value[(row.Properties.AutomationId.Value.LastIndexOf('_') + 1)..];
        row.Patterns.ScrollItem.Pattern.ScrollIntoView();
        row.Patterns.SelectionItem.Pattern.Select();
        AutomationElement attachments = App.Find("Attachments_" + rowId);
        AppDriver.WaitUntil(() => attachments.Patterns.Scroll.Pattern.HorizontallyScrollable.Value, AppDriver.DefaultTimeout,
            () => "The attachments do not scroll sideways.");
        AssertMovesSideways("the attachments", attachments);
    }

    // A wheel input over the middle of a scroller in view leaves its up-and-down place.
    private void AssertStill(string place, AutomationElement scroller, Action input)
    {
        Rectangle box = Rectangle.Intersect(scroller.BoundingRectangle, App.MainWindow.BoundingRectangle);
        double before = scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value;
        Mouse.MoveTo(new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2)));
        input();
        AppDriver.AssertHolds(() => Math.Abs(scroller.Patterns.Scroll.Pattern.VerticalScrollPercent.Value - before) <= 0.01, TimeSpan.FromMilliseconds(700),
            () => $"A sideways wheel moved {place} up or down.");
    }

    // A sideways wheel over the middle of a scroller in view scrolls it sideways.
    private void AssertMovesSideways(string place, AutomationElement scroller)
    {
        scroller.Patterns.Scroll.Pattern.SetScrollPercent(0, -1);
        AppDriver.WaitUntil(() => scroller.Patterns.Scroll.Pattern.HorizontalScrollPercent.Value <= 0.01, AppDriver.DefaultTimeout, () => $"{place} did not scroll to its left edge.");
        Rectangle box = Rectangle.Intersect(scroller.BoundingRectangle, App.MainWindow.BoundingRectangle);
        Mouse.MoveTo(new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2)));
        Mouse.HorizontalScroll(2);
        AppDriver.WaitUntil(() => scroller.Patterns.Scroll.Pattern.HorizontalScrollPercent.Value > 0, AppDriver.DefaultTimeout,
            () => $"A sideways wheel did not scroll {place} sideways.");
    }

    /// <summary>
    /// The installed build froze while the user resized the window on the Smart Inbox: a layout cycle stops all layout,
    /// so nothing can be clicked. The Smart Inbox with new sender cards, the Pinned block and the bundles, then every
    /// width from wide to narrow and back in one-pixel steps: the log has no layout cycle, and a click still works.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task SmartInboxResizeSweepKeepsLayout()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--seed-notifications", "12");
        ResizeSweep(App);
    }

    /// <summary>
    /// The freeze with many labels: the compact pane hides 60 label items. The sweep changes the width and the height
    /// together, so the pane height changes on every step.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ManyLabelsResizeSweepKeepsLayout()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(true, null, "--seed-notifications", "12", "--seed-labels", "60");
        ResizeSweep(App, height: true);
    }

    /// <summary>
    /// Adds new senders to the Smart Inbox, then sizes the window through every width in one-pixel steps, and fails on a
    /// layout cycle or when a click no longer works. ContactsTests runs it with photos.
    /// </summary>
    /// <param name="app">The app, on the Smart Inbox of the seed with the Notifications bundle.</param>
    /// <param name="height">True to change the height with the width.</param>
    internal static void ResizeSweep(AppDriver app, bool height = false)
    {
        app.Find("Card_priority");
        app.LaunchAgain("--new-senders", "3");
        AppDriver.WaitUntil(() => app.TryFind("Gatekeeper.Open")?.Name == "New senders, 4", AppDriver.DefaultTimeout,
            () => $"The strip is '{app.TryFind("Gatekeeper.Open")?.Name}'.");
        app.Find("Bundle_notifications");
        string log = Path.Combine(app.DataDir, "mail.log");
        string Cycle() => File.Exists(log) && File.ReadAllText(log) is { } text && text.Contains("LayoutCycle", StringComparison.Ordinal) ? text : "";

        foreach ((int from, int to, int step) in ((int, int, int)[])[(1500, 620, -1), (620, 1500, 1)])
        {
            for (int width = from; width != to; width += step)
            {
                app.ResizeWindow(width, height ? 500 + ((width * 7) % 500) : 922);

                // slopwatch-ignore: SW004 The sweep drags the edge at a hand's pace, so each size reaches the layout as a person's drag does.
                Thread.Sleep(30);
                if (width % 50 == 0)
                {
                    Assert.AreEqual("", Cycle(), $"The layout stopped at {width} px wide.");
                }
            }
        }

        AppDriver.AssertHolds(() => Cycle() == "", TimeSpan.FromSeconds(1), () => $"The layout stopped: {Cycle()}");
        app.Navigate("NavPinned");
        app.Find("Row_1_2");
    }

    // Checks the scrollers of a place, and fails when the target is not among them.
    private void RequireScrollers(string place, string target)
    {
        List<string> seen = CheckScrollers(place);
        TestContext.WriteLine($"{place}: {string.Join(", ", seen)}.");
        CollectionAssert.Contains(seen, target, $"{place}: the wheel check did not find {target}. It found: {string.Join(", ", seen)}.");
    }

    // Turns the wheel down over each scroller in view that can scroll sideways, and checks that it did not move sideways.
    // Returns the names of the scrollers checked.
    private List<string> CheckScrollers(string place)
    {
        App.EnsureForeground();
        App.WaitForStillWindow();
        var seen          = new List<string>();
        Rectangle window = App.MainWindow.BoundingRectangle;
        foreach (AutomationElement scroller in App.MainWindow.FindAllDescendants())
        {
            if (scroller.Patterns.Scroll.PatternOrDefault is not { } scroll || !scroll.HorizontallyScrollable.ValueOrDefault)
            {
                continue;
            }

            Rectangle box = Rectangle.Intersect(scroller.BoundingRectangle, window);
            if (box.Width < 20 || box.Height < 20 || scroller.IsOffscreen)
            {
                continue;
            }

            string name = scroller.Properties.AutomationId.ValueOrDefault is { Length: > 0 } id ? id : $"{scroller.ControlType} '{scroller.Name}'";
            seen.Add(name);
            scroll.SetScrollPercent(50, -1);
            double before = AppDriver.WaitForSteady(() => scroll.HorizontalScrollPercent.Value, $"{place}: the sideways scroll of {name}");
            Mouse.MoveTo(new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2)));
            Mouse.Scroll(-1);
            AppDriver.AssertHolds(() => Math.Abs(scroll.HorizontalScrollPercent.Value - before) <= 0.01, TimeSpan.FromMilliseconds(700),
                () => $"{place}: a wheel turn over {name} {box} scrolled it sideways.");
        }

        return seen;
    }

    // Types a long line into a one-line text box, shows its start and moves the focus on (Tab), so no caret blinks. Then
    // a wheel turn over the box must leave its text where it was: the pixels inside the box, read again at its bounds
    // after the turn (the page around it may scroll), stay the same.
    private void CheckTextBox(string place, string id)
    {
        AutomationElement box = App.Find(id);
        box.Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == id, AppDriver.DefaultTimeout,
            () => $"{place}: the focus is not in {id}.");
        App.Type(string.Join(" ", Enumerable.Range(1, 30).Select(i => $"word{i}")));
        App.Type(VirtualKeyShort.HOME);
        App.Type(VirtualKeyShort.TAB);
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault != id, AppDriver.DefaultTimeout,
            () => $"{place}: Tab left the focus in {id}.");

        Rectangle start = box.BoundingRectangle;
        Mouse.MoveTo(new Point(start.Left + (start.Width / 2), start.Top + (start.Height / 2)));
        AppDriver.WaitForSteadyPixels(() => App.Find(id).BoundingRectangle);
        using Bitmap before = Inside(App.Find(id));
        Mouse.Scroll(-1);
        AppDriver.WaitForSteadyPixels(() => App.Find(id).BoundingRectangle);
        using Bitmap after = Inside(App.Find(id));

        int changed = 0;
        for (int x = 0; x < Math.Min(before.Width, after.Width); x++)
        {
            for (int y = 0; y < Math.Min(before.Height, after.Height); y++)
            {
                Color a = before.GetPixel(x, y);
                Color b = after.GetPixel(x, y);
                changed += Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B) > 30 ? 1 : 0;
            }
        }

        App.Screenshot($"LayoutTests-wheel-{place.ToLowerInvariant()}.png");
        Assert.IsTrue(changed < 20, $"{place}: a wheel turn over {id} moved its text: {changed} pixels changed.");

        // The text of the box, 8 px in from each side, in physical pixels.
        static Bitmap Inside(AutomationElement element) => DpiAware(() =>
        {
            Rectangle edge = element.BoundingRectangle;
            using CaptureImage image = Capture.Rectangle(new Rectangle(edge.Left + 8, edge.Top + 6, edge.Width - 16, edge.Height - 12));
            return new Bitmap(image.Bitmap);
        });
    }

    /// <summary>
    /// Gets the bounds that set the width of the Gatekeeper strip, in physical pixels, for a failure message: the list,
    /// the island, the strip, its parts, and if the list can scroll.
    /// </summary>
    private string StripLayout() => DpiAware(() =>
    {
        AutomationElement list = App.Find("SmartInboxList");
        bool scrollBar         = list.Patterns.Scroll.PatternOrDefault?.VerticallyScrollable.ValueOrDefault ?? false;
        return $"list {list.BoundingRectangle}, island {App.Find("Main.Island").BoundingRectangle}, "
            + $"strip {App.Find("Gatekeeper.Strip").BoundingRectangle}, open {App.Find("Gatekeeper.Open").BoundingRectangle}, "
            + $"more {App.Find("Gatekeeper.More").BoundingRectangle}, scroller {App.Find("Gatekeeper.Scroller").BoundingRectangle}, "
            + $"scrollable {scrollBar}.";
    });

    /// <summary>
    /// The closed sidebar is a compact rail: its items are narrow, in a column left of the island.
    /// </summary>
    [TestMethod]
    public void SidebarIsACompactRail()
    {
        App.ClosePane();
        Rectangle smart  = App.Find("NavSmart").BoundingRectangle;
        Rectangle done   = App.Find("NavDone").BoundingRectangle;
        Rectangle island = App.Find("Main.Island").BoundingRectangle;

        Assert.IsTrue(smart.Right <= island.Left, $"The rail {smart} runs into the island {island}.");
        Assert.IsTrue(smart.Width < island.Width / 10.0, $"The rail item {smart} is not compact.");
        Assert.IsTrue(Math.Abs(smart.Left - done.Left) <= 1 && done.Top > smart.Top, "The rail items are not in one column.");
    }

    /// <summary>
    /// At the start size, nothing of the top bar, the new-sender card or the rows is cut off by the island or the
    /// window, in the split view and in list mode.
    /// </summary>
    [TestMethod]
    public void NothingIsClippedAtStartSize()
    {
        foreach (bool list in (bool[])[false, true])
        {
            if (list)
            {
                App.SetViewMode("List");
                App.WaitForGone("Main.ReaderColumn");
            }

            Rectangle island = App.Find("Main.Island").BoundingRectangle;
            Rectangle lists  = App.Find("SmartInboxList").BoundingRectangle;
            Rectangle window = App.MainWindow.BoundingRectangle;
            Assert.IsTrue(window.Contains(App.Find("TopBar.Compose").BoundingRectangle), $"{(list ? "List" : "Split")}: Compose {App.Find("TopBar.Compose").BoundingRectangle} is cut off by the window {window}.");
            foreach (string id in (string[])["TopBar.Title", "TopBar.Subtitle"])
            {
                Assert.IsTrue(island.Contains(App.Find(id).BoundingRectangle), $"{(list ? "List" : "Split")}: {id} {App.Find(id).BoundingRectangle} is cut off by the island {island}.");
            }

            foreach (string id in (string[])["Gatekeeper.Open", "Gatekeeper.More", "GkCard_1_11", "GkAccept_1_11", "GkBlock_1_11", "Card_priority", "Row_1_3"])
            {
                Rectangle box = App.Find(id).BoundingRectangle;
                Assert.IsTrue(lists.Contains(box), $"{(list ? "List" : "Split")}: {id} {box} is cut off by the list {lists}.");
            }
        }
    }

    // The bounds of the text of a row with the given name.
    private static Rectangle Text(AutomationElement row, string name) =>
        row.FindFirstDescendant(cf => cf.ByControlType(ControlType.Text).And(cf.ByName(name)))?.BoundingRectangle
            ?? throw new AssertFailedException($"The row has no text '{name}'.");

    private static int CenterY(Rectangle box) => box.Top + (box.Height / 2);

    private static bool Near(Color a, Color b) => Math.Abs(a.R - b.R) <= 3 && Math.Abs(a.G - b.G) <= 3 && Math.Abs(a.B - b.B) <= 3;

    // Captures in physical pixels, as UI Automation gives the bounds.
    /// <summary>
    /// A 1 px line shows along the top edge of the reader, Settings and the list while each is scrolled past its top,
    /// and hides at the top again. In the split view the line of the list is as wide as the list column.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ScrollEdgeHiddenAtTopShownWhenScrolled()
    {
        // Reader: a small window makes the thread of Carol scroll.
        App.ResizeWindow(1100, 600);
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.Find("MailText_6");
        AutomationElement reader = App.Find("ReaderScroller");
        AppDriver.WaitUntil(() => reader.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout, () => "The thread does not scroll.");
        CheckEdge("ScrollEdge.Reader", reader, () =>
        {
            // The line is at the top of the scroller, under the subject, where the content leaves the view.
            Rectangle line = App.Find("ScrollEdge.Reader").BoundingRectangle;
            Assert.AreEqual(reader.BoundingRectangle.Top, line.Top, 1, $"The line is at {line.Top}, the scroller at {reader.BoundingRectangle.Top}.");
        });

        // Settings
        App.Navigate("NavSettings");
        AutomationElement settings = App.Find("Settings.Scroller");
        AppDriver.WaitUntil(() => settings.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout, () => "Settings does not scroll.");
        CheckEdge("ScrollEdge.Settings", settings);

        // List: extra mail makes it scroll.
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--seed-extra", "40"]);
        App.Find("Card_priority");
        AutomationElement list = App.Find("SmartInboxList");
        CheckEdge("ScrollEdge.List", list, () =>
        {
            Rectangle line = App.Find("ScrollEdge.List").BoundingRectangle;
            Rectangle box  = list.BoundingRectangle;
            Assert.AreEqual(1, line.Height, 1, $"The line is {line.Height} px high.");
            Assert.AreEqual(box.Left, line.Left, 1, $"The line starts at {line.Left}, the list at {box.Left}.");
            Assert.AreEqual(box.Width, line.Width, 1, $"The line is {line.Width} px wide, the list column {box.Width}.");
            Assert.AreEqual(box.Top, line.Top, 1, $"The line is at {line.Top}, the list at {box.Top}.");
            App.Screenshot("LayoutTests-scroll-edge.png");
        });
    }

    /// <summary>
    /// The reader scroller has no margin around it, so its scroll bar runs down to the bottom edge of the island, at
    /// most the round corner of the island short of it. In the split view and on a thread page.
    /// </summary>
    [TestMethod]
    public void ReaderScrollBarRunsFullHeight()
    {
        double scale = App.Find("TopBar.Compose").BoundingRectangle.Width / 40.0;
        App.Find("Row_1_6").Patterns.SelectionItem.Pattern.Select();
        App.Find("MailText_6");
        Check("Split");

        App.SetViewMode("List");
        App.WaitForGone("Main.ReaderColumn");
        AutomationElement row = App.Find("Row_1_6");
        row.Patterns.SelectionItem.Pattern.Select();
        row.Focus();
        App.Type(VirtualKeyShort.RETURN);
        App.Find("Page.Thread");
        App.Find("MailText_6");
        Check("Page");

        void Check(string mode)
        {
            App.WaitForSteadyBounds("ReaderScroller");
            int island = App.Find("Main.Island").BoundingRectangle.Bottom;
            int reader = App.Find("ReaderScroller").BoundingRectangle.Bottom;
            Assert.IsTrue(reader <= island + 1 && reader >= island - (8 * scale) - 1, $"{mode}: the reader ends at {reader}, the island at {island}.");
        }
    }

    /// <summary>
    /// A bundle page has the scroll line of the list too: hidden at the top, shown after a scroll down.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    public async Task ScrollEdgeOnBundlePage()
    {
        await App.DisposeAsync();
        _app = AppDriver.Start(seed: true, args: ["--seed-notifications", "30"]);
        AutomationElement bundle = App.Find("Bundle_notifications");
        bundle.Patterns.ScrollItem.Pattern.ScrollIntoView();
        bundle.Focus();
        AppDriver.WaitUntil(() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault == "Bundle_notifications", AppDriver.DefaultTimeout,
            () => "The focus is not on the Notifications row.");
        App.Type(VirtualKeyShort.RETURN);
        App.Find("Page.Bundle_notifications");

        AutomationElement list = App.Find("SmartInboxList");
        AppDriver.WaitUntil(() => list.Patterns.Scroll.Pattern.VerticallyScrollable.Value, AppDriver.DefaultTimeout, () => "The bundle page does not scroll.");
        CheckEdge("ScrollEdge.List", list);
    }

    // Checks the line of a scroller: hidden at the top, shown after a scroll down, hidden at the top again.
    private void CheckEdge(string lineId, AutomationElement scroller, Action? whileShown = null)
    {
        var scroll = scroller.Patterns.Scroll.Pattern;
        scroll.SetScrollPercent(-1, 0);
        AppDriver.WaitUntil(() => !Shown(lineId), AppDriver.DefaultTimeout, () => $"{lineId} shows at the top.");

        scroll.SetScrollPercent(-1, 30);
        AppDriver.WaitUntil(() => Shown(lineId), AppDriver.DefaultTimeout, () => $"{lineId} does not show after a scroll.");
        whileShown?.Invoke();

        scroll.SetScrollPercent(-1, 0);
        AppDriver.WaitUntil(() => !Shown(lineId), AppDriver.DefaultTimeout, () => $"{lineId} still shows at the top.");
    }

    private bool Shown(string automationId) => App.TryFind(automationId) is { IsOffscreen: false } line && !line.BoundingRectangle.IsEmpty;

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

    private const nint PerMonitorAwareV2 = -4;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);
}
