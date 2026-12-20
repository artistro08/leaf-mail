using System.Globalization;

namespace Mail.App.Views;

/// <summary>
/// Gives the date groups of the list, as Spark has them: Today, Yesterday, This Week, Last Week, the month and year
/// for older mail of this year, else the year.
/// </summary>
/// <remarks>
/// The UI tests compile this file too, for its unit tests. It must not use XAML.
/// </remarks>
internal static class DateBuckets
{
    /// <summary>
    /// Gives the date group of a date. The week starts on the first day of the week of the culture. A date after
    /// today, from a wrong clock of a sender, is in Today.
    /// </summary>
    /// <param name="date">The local date and time of the row.</param>
    /// <param name="today">The local date today, at midnight.</param>
    /// <param name="culture">The culture that gives the first day of the week and the month names.</param>
    /// <returns>The label, such as <c>Today</c>, <c>November 2026</c> or <c>2025</c>.</returns>
    internal static string Label(DateTime date, DateTime today, CultureInfo culture)
    {
        DateTime week = today.AddDays(-(((int)today.DayOfWeek - (int)culture.DateTimeFormat.FirstDayOfWeek + 7) % 7));
        return date >= today ? "Today"
            : date >= today.AddDays(-1) ? "Yesterday"
            : date >= week ? "This Week"
            : date >= week.AddDays(-7) ? "Last Week"
            : date.Year == today.Year ? date.ToString("MMMM yyyy", culture)
            : date.Year.ToString(culture);
    }
}
