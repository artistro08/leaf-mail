using System.Drawing;
using System.Globalization;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using Mail.App.UITests.Driver;
using Mail.App.Views;

namespace Mail.App.UITests;

/// <summary>
/// The date groups of the list. The source is linked into this project, so the label tests run without the app. Each
/// test gives its own today, so the result does not depend on the clock. The header tests start the app: "Mark all as
/// done" at the right end of a date header, shown only for the pointer or the keyboard focus.
/// </summary>
[TestClass]
public sealed class DateBucketsTests
{
    // en-US starts the week on Sunday, en-GB on Monday.
    private static readonly CultureInfo SundayStart = CultureInfo.GetCultureInfo("en-US");
    private static readonly CultureInfo MondayStart = CultureInfo.GetCultureInfo("en-GB");

    /// <summary>
    /// Today starts at local midnight. The second before it is Yesterday.
    /// </summary>
    /// <param name="date">The date of the row, <c>yyyy-MM-dd HH:mm:ss</c>.</param>
    /// <param name="expected">The expected label.</param>
    [TestMethod]
    [DataRow("2026-12-11 00:00:00", "Today")]
    [DataRow("2026-12-11 23:59:59", "Today")]
    [DataRow("2026-12-10 23:59:59", "Yesterday")]
    [DataRow("2026-12-10 00:00:00", "Yesterday")]
    [DataRow("2026-12-09 23:59:59", "This Week")]
    public void MidnightSplitsTodayAndYesterday(string date, string expected) =>
        Assert.AreEqual(expected, DateBuckets.Label(At(date), Day("2026-12-11"), SundayStart));

    /// <summary>
    /// A week that starts on Sunday. On Sunday itself, Saturday is Yesterday and the days before are Last Week.
    /// </summary>
    /// <param name="today">Today, <c>yyyy-MM-dd</c>.</param>
    /// <param name="date">The date of the row.</param>
    /// <param name="expected">The expected label.</param>
    [TestMethod]
    [DataRow("2026-12-11", "2026-12-06 09:00:00", "This Week")]
    [DataRow("2026-12-11", "2026-12-05 09:00:00", "Last Week")]
    [DataRow("2026-12-11", "2026-11-29 09:00:00", "Last Week")]
    [DataRow("2026-12-11", "2026-11-28 09:00:00", "November 2026")]
    [DataRow("2026-12-13", "2026-12-12 09:00:00", "Yesterday")]
    [DataRow("2026-12-13", "2026-12-11 09:00:00", "Last Week")]
    [DataRow("2026-12-13", "2026-12-06 09:00:00", "Last Week")]
    [DataRow("2026-12-13", "2026-12-05 09:00:00", "December 2026")]
    public void SundayStartWeeks(string today, string date, string expected) =>
        Assert.AreEqual(expected, DateBuckets.Label(At(date), Day(today), SundayStart));

    /// <summary>
    /// A week that starts on Monday. On Monday itself, Sunday is Yesterday and the days before are Last Week.
    /// </summary>
    /// <param name="today">Today, <c>yyyy-MM-dd</c>.</param>
    /// <param name="date">The date of the row.</param>
    /// <param name="expected">The expected label.</param>
    [TestMethod]
    [DataRow("2026-12-11", "2026-12-07 09:00:00", "This Week")]
    [DataRow("2026-12-11", "2026-12-06 09:00:00", "Last Week")]
    [DataRow("2026-12-11", "2026-11-30 09:00:00", "Last Week")]
    [DataRow("2026-12-11", "2026-11-29 09:00:00", "November 2026")]
    [DataRow("2026-12-14", "2026-12-13 09:00:00", "Yesterday")]
    [DataRow("2026-12-14", "2026-12-12 09:00:00", "Last Week")]
    [DataRow("2026-12-14", "2026-12-07 09:00:00", "Last Week")]
    [DataRow("2026-12-14", "2026-12-06 09:00:00", "December 2026")]
    public void MondayStartWeeks(string today, string date, string expected) =>
        Assert.AreEqual(expected, DateBuckets.Label(At(date), Day(today), MondayStart));

    /// <summary>
    /// Last Week runs across New Year. Older mail of the old year shows its year, and older mail of this year its
    /// month.
    /// </summary>
    /// <param name="today">Today, <c>yyyy-MM-dd</c>.</param>
    /// <param name="date">The date of the row.</param>
    /// <param name="expected">The expected label.</param>
    [TestMethod]
    [DataRow("2027-01-05", "2026-12-28 09:00:00", "Last Week")]
    [DataRow("2027-01-05", "2026-12-26 09:00:00", "2026")]
    [DataRow("2027-01-20", "2027-01-02 09:00:00", "January 2027")]
    [DataRow("2027-01-20", "2026-12-15 09:00:00", "2026")]
    [DataRow("2026-12-20", "2026-01-15 09:00:00", "January 2026")]
    [DataRow("2026-12-20", "2025-12-31 09:00:00", "2025")]
    public void NewYearAndMonths(string today, string date, string expected) =>
        Assert.AreEqual(expected, DateBuckets.Label(At(date), Day(today), SundayStart));

    /// <summary>
    /// Mail dated after today, from a wrong clock of a sender, is in Today.
    /// </summary>
    /// <param name="date">The date of the row.</param>
    [TestMethod]
    [DataRow("2026-12-12 10:00:00")]
    [DataRow("2027-06-01 10:00:00")]
    public void FutureDatesAreToday(string date) =>
        Assert.AreEqual("Today", DateBuckets.Label(At(date), Day("2026-12-11"), SundayStart));

    /// <summary>
    /// A real hover on the first date header shows "Mark all as done" at its right end, on the right edge of the rows
    ///, as on the Priority header. Nothing
    /// shows left of the label.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    [TestCategory("UI")]
    [DoNotParallelize]
    public async Task MarkAllAsDoneAtRightOfDateHeader()
    {
        await using AppDriver app = StartApp();
        Rectangle row   = RowBounds(app, "Row_1_6");
        (AutomationElement header, AutomationElement sweep) = FirstDateHeader(app);
        HoverUntilShown(app, header, sweep);

        double scale    = Scale(app);
        Rectangle box   = sweep.BoundingRectangle;
        Rectangle label = header.FindFirstDescendant(cf => cf.ByName(header.Name).And(cf.ByControlType(FlaUI.Core.Definitions.ControlType.Text)))!.BoundingRectangle;
        Assert.AreEqual(row.Right, box.Right, 4 * scale, $"Mark all as done {box} does not end where the rows end {row}.");
        Assert.IsNotNull(sweep.FindFirstDescendant(cf => cf.ByName("Mark all as done")), "The control has no text 'Mark all as done'.");
        Assert.IsTrue(box.Left > label.Right, $"Mark all as done {box} is not right of the label {label}.");
    }

    /// <summary>
    /// After the pointer moves from the header to a row, "Mark all as done" goes within 300 ms.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    [TestCategory("UI")]
    [DoNotParallelize]
    public async Task HeaderSweepHidesAfterPointerLeaves()
    {
        await using AppDriver app = StartApp();
        Rectangle row = RowBounds(app, "Row_1_6");
        (AutomationElement header, AutomationElement sweep) = FirstDateHeader(app);
        HoverUntilShown(app, header, sweep);

        AppDriver.Hover(new Point(row.Left + (row.Width / 2), row.Top + (row.Height / 2)));
        WaitShown(sweep, false, TimeSpan.FromMilliseconds(300));
    }

    /// <summary>
    /// A wheel scroll under a still pointer leaves no "Mark all as done" showing, except under the pointer.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    [TestCategory("UI")]
    [DoNotParallelize]
    public async Task HeaderSweepHidesAfterScroll()
    {
        await using AppDriver app = StartApp("--seed-extra", "40");
        (AutomationElement header, AutomationElement sweep) = FirstDateHeader(app);
        HoverUntilShown(app, header, sweep);

        Mouse.Scroll(-3);
        AppDriver.WaitForSteadyPixels(() => app.Find("SmartInboxList").BoundingRectangle);
        Point pointer  = Mouse.Position;
        Rectangle list = app.Find("SmartInboxList").BoundingRectangle;
        foreach (AutomationElement other in app.Find("SmartInboxList").FindAllDescendants()
            .Where(element => element.Properties.AutomationId.ValueOrDefault?.StartsWith("Sweep_", StringComparison.Ordinal) == true))
        {
            // A recycled header off the list keeps old bounds; only the headers on the list count.
            Rectangle box = other.BoundingRectangle;
            if (!box.IsEmpty && list.Contains(box) && !box.Contains(pointer))
            {
                Assert.IsFalse(AppDriver.HasMark(() => other.BoundingRectangle), $"{other.Properties.AutomationId.ValueOrDefault} still shows after the scroll.");
            }
        }
    }

    /// <summary>
    /// A click near the header and then a click on a row leave no "Mark all as done": a pointer focus does not keep it.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    [TestCategory("UI")]
    [DoNotParallelize]
    public async Task HeaderSweepHidesAfterClickElsewhere()
    {
        await using AppDriver app = StartApp();
        (AutomationElement header, AutomationElement sweep) = FirstDateHeader(app);
        Rectangle box   = header.BoundingRectangle;
        Rectangle sweepBox = Rectangle.Empty;
        HoverUntilShown(app, header, sweep);
        sweepBox = sweep.BoundingRectangle;

        // The empty part of the header, between the label and the button
        app.Click(new Point(sweepBox.Left - 20, box.Top + (box.Height / 2)));
        AppDriver.WaitUntil(() => app.FocusStatus().EndsWith(":Pointer", StringComparison.Ordinal), AppDriver.DefaultTimeout,
            () => $"The click on the header did not land: the focus status is '{app.FocusStatus()}'.");
        Rectangle row = RowBounds(app, "Row_1_6");
        app.Click(new Point(row.Left + (row.Width / 2), row.Top + (row.Height / 2)));
        WaitShown(sweep, false, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// A press on "Mark all as done" that is dragged off the header and released there gives the button pointer focus
    /// and no click. Pointer focus does not keep the button: on a row it goes within 300 ms.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    [TestCategory("UI")]
    [DoNotParallelize]
    public async Task HeaderSweepHidesAfterPressDraggedOff()
    {
        await using AppDriver app = StartApp();
        Rectangle row = RowBounds(app, "Row_1_6");
        (AutomationElement header, AutomationElement sweep) = FirstDateHeader(app);
        HoverUntilShown(app, header, sweep);

        Rectangle box = sweep.BoundingRectangle;
        Point target  = new(row.Left + (row.Width / 2), row.Top + (row.Height / 2));
        AppDriver.Drag(new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2)), target);

        string id = sweep.Properties.AutomationId.Value;
        AppDriver.WaitUntil(() => app.FocusStatus() == $"focus:{id}:Pointer", AppDriver.DefaultTimeout,
            () => $"The focus status is '{app.FocusStatus()}'.");
        AppDriver.Hover(target);
        WaitShown(sweep, false, TimeSpan.FromMilliseconds(300));
        Assert.IsNotNull(app.TryFind("Row_2_1"), "The drag clicked Mark all as done: Ivy (Today) is gone.");
    }

    /// <summary>
    /// A header's "Mark all as done" with keyboard focus shows, with the pointer away from the list. Tab from a row
    /// leaves the list (ListView tab navigation is Once), so a key press sets the keyboard mode and UI Automation
    /// moves the focus, as Narrator does.
    /// </summary>
    /// <returns>A task that completes when the test is done.</returns>
    [TestMethod]
    [TestCategory("UI")]
    [DoNotParallelize]
    public async Task HeaderSweepStaysForKeyboardFocus()
    {
        await using AppDriver app = StartApp();
        Rectangle box = RowBounds(app, "Row_1_6");
        app.Click(new Point(box.Left + (box.Width / 2), box.Top + (box.Height / 2)));
        Mouse.MoveTo(app.Find("Minimize").BoundingRectangle.Location);

        // Only Tab turns on the focus rings.
        app.Type(VirtualKeyShort.TAB);

        (_, AutomationElement sweep) = FirstDateHeader(app);
        sweep.Focus();
        AppDriver.WaitUntil(() => app.FocusStatus() == $"focus:{sweep.Properties.AutomationId.Value}:Keyboard", AppDriver.DefaultTimeout,
            () => $"The focus status is '{app.FocusStatus()}'.");
        WaitShown(sweep, true, AppDriver.DefaultTimeout);
    }

    private static AppDriver StartApp(params string[] args)
    {
        AppDriver app = AppDriver.Start(seed: true, args: args);
        app.Find("Card_priority");
        Mouse.MoveTo(app.Find("Minimize").BoundingRectangle.Location);
        return app;
    }

    // The first date header of the list and its "Mark all as done".
    private static (AutomationElement Header, AutomationElement Sweep) FirstDateHeader(AppDriver app)
    {
        AutomationElement header = app.Find("SmartInboxList").FindAllDescendants()
            .First(element => element.Properties.AutomationId.ValueOrDefault?.StartsWith("DateGroup_", StringComparison.Ordinal) == true);
        string label = header.Properties.AutomationId.Value["DateGroup_".Length..];
        return (header, app.Find("Sweep_" + label));
    }

    private static void Hover(AutomationElement element)
    {
        Rectangle box = element.BoundingRectangle;
        AppDriver.Hover(new Point(box.Left + (box.Width / 3), box.Top + (box.Height / 2)));
    }

    // Puts the real pointer on a header until its "Mark all as done" shows. A reload can put a new header under a
    // still pointer, so each try moves the pointer again.
    private static void HoverUntilShown(AppDriver app, AutomationElement header, AutomationElement sweep)
    {
        app.EnsureForeground();
        AppDriver.WaitUntil(
            () =>
            {
                Hover(header);
                return AppDriver.TryWaitUntil(() => AppDriver.HasMark(() => sweep.BoundingRectangle), TimeSpan.FromMilliseconds(200));
            },
            AppDriver.DefaultTimeout, () => $"{sweep.Properties.AutomationId.ValueOrDefault} does not show under the pointer.");
    }

    // The bounds of a row, after it is scrolled into view.
    private static Rectangle RowBounds(AppDriver app, string rowId)
    {
        app.Find(rowId).Patterns.ScrollItem.Pattern.ScrollIntoView();
        Rectangle box = Rectangle.Empty;
        AppDriver.WaitUntil(() => !(box = app.Find(rowId).BoundingRectangle).IsEmpty, AppDriver.DefaultTimeout, () => $"{rowId} has no bounds.");
        return box;
    }

    // Shown: the bounds of the button hold a mark, the glyph or the text.
    private static void WaitShown(AutomationElement sweep, bool shown, TimeSpan timeout) =>
        AppDriver.WaitUntil(() => AppDriver.HasMark(() => sweep.BoundingRectangle) == shown, timeout,
            () => $"{sweep.Properties.AutomationId.ValueOrDefault} is {(shown ? "hidden" : "still shown")}.");

    private static double Scale(AppDriver app) => app.Find("Main.MenuButton").BoundingRectangle.Width / 40.0;

    private static DateTime At(string date) => DateTime.ParseExact(date, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static DateTime Day(string date) => DateTime.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
