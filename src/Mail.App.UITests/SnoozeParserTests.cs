using Mail.App.Views;

namespace Mail.App.UITests;

/// <summary>
/// The typed dates of the snooze picker. The parser source is linked into this project, so these tests run without the
/// app.
/// </summary>
[TestClass]
public sealed class SnoozeParserTests
{
    // Wednesday, 10:30 local time.
    private static readonly DateTime Wednesday = new(2026, 12, 9, 10, 30, 0);

    private static readonly string[] PresetIds = ["SnoozeLaterToday", "SnoozeTomorrow", "SnoozeWeekend", "SnoozeNextWeek"];

    // Friday, 10:30 local time.
    private static readonly DateTime Friday = new(2026, 12, 11, 10, 30, 0);

    /// <summary>
    /// Each typed text gives its local time.
    /// </summary>
    /// <param name="text">The typed text.</param>
    /// <param name="expected">The expected time, in the invariant format <c>yyyy-MM-dd HH:mm</c>.</param>
    [TestMethod]
    [DataRow("tomorrow", "2026-12-10 08:00")]
    [DataRow("Tomorrow 9am", "2026-12-10 09:00")]
    [DataRow("tonight", "2026-12-09 20:00")]
    [DataRow("fri 9am", "2026-12-11 09:00")]
    [DataRow("friday", "2026-12-11 08:00")]
    [DataRow("wed 9am", "2026-12-16 09:00")]
    [DataRow("wed 4pm", "2026-12-09 16:00")]
    [DataRow("in 2 hours", "2026-12-09 12:30")]
    [DataRow("in 45 min", "2026-12-09 11:15")]
    [DataRow("in 3 days", "2026-12-12 10:30")]
    [DataRow("next week", "2026-12-14 08:00")]
    [DataRow("this weekend", "2026-12-12 08:00")]
    [DataRow("2026-12-24 8:00", "2026-12-24 08:00")]
    [DataRow("2026-12-24", "2026-12-24 08:00")]
    [DataRow("9pm", "2026-12-09 21:00")]
    [DataRow("9am", "2026-12-10 09:00")]
    [DataRow("today 14:15", "2026-12-09 14:15")]
    public void ParsesTypedDates(string text, string expected) =>
        Assert.AreEqual(expected, SnoozeParser.Parse(text, Wednesday)?.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// A weekday that is today and a time already past go to the next week.
    /// </summary>
    [TestMethod]
    public void SameWeekdayAfterTheTimeIsNextWeek() =>
        Assert.AreEqual(new DateTime(2026, 12, 18, 9, 0, 0), SnoozeParser.Parse("fri 9am", Friday));

    /// <summary>
    /// Text that is not a date, and a time that has passed, give null.
    /// </summary>
    /// <param name="text">The typed text.</param>
    [TestMethod]
    [DataRow("")]
    [DataRow("someday maybe")]
    [DataRow("2026-12-01 8:00")]
    [DataRow("in 0 hours")]
    [DataRow("13pm")]
    [DataRow("2026-02-30")]
    [DataRow("today 9am")]
    public void RefusesOtherText(string text) => Assert.IsNull(SnoozeParser.Parse(text, Wednesday));

    /// <summary>
    /// The presets: Later today until 17:00, Tomorrow, This weekend and Next week.
    /// </summary>
    [TestMethod]
    public void PresetsFollowTheClock()
    {
        CollectionAssert.AreEqual(PresetIds, SnoozeParser.Presets(Wednesday).Select(preset => preset.Id).ToArray());
        Assert.AreEqual(new DateTime(2026, 12, 12, 8, 0, 0), SnoozeParser.Presets(Wednesday).Single(preset => preset.Id == "SnoozeWeekend").At);
        Assert.IsFalse(SnoozeParser.Presets(Wednesday.Date.AddHours(18)).Any(preset => preset.Id == "SnoozeLaterToday"));
    }

    /// <summary>
    /// Minutes and hours count real time over a change of daylight saving time. Days keep the clock time.
    /// </summary>
    [TestMethod]
    public void HoursCountRealTimeOverDaylightSaving()
    {
        TimeZoneInfo pacific = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
        var night            = new DateTime(2026, 3, 8, 1, 30, 0);
        Assert.AreEqual(new DateTime(2026, 3, 8, 3, 30, 0), SnoozeParser.Parse("in 1 hour", night, out _, pacific));
        Assert.AreEqual(new DateTime(2026, 3, 8, 3, 0, 0), SnoozeParser.Parse("in 30 min", night, out _, pacific));
        Assert.AreEqual(new DateTime(2026, 3, 9, 1, 30, 0), SnoozeParser.Parse("in 1 day", night, out _, pacific));
    }

    /// <summary>
    /// A time that has passed is told apart from text that is no time, so the picker can say which.
    /// </summary>
    [TestMethod]
    public void TellsPastFromUnreadable()
    {
        Assert.IsNull(SnoozeParser.Parse("2026-12-01 8:00", Wednesday, out bool past));
        Assert.IsTrue(past);
        Assert.IsNull(SnoozeParser.Parse("today 9am", Wednesday, out past));
        Assert.IsTrue(past);
        Assert.IsNull(SnoozeParser.Parse("someday maybe", Wednesday, out past));
        Assert.IsFalse(past);
        Assert.IsNotNull(SnoozeParser.Parse("tomorrow", Wednesday, out past));
        Assert.IsFalse(past);
    }
}
