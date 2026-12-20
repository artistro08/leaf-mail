using System.Globalization;
using System.Text.RegularExpressions;

namespace Mail.App.Views;

/// <summary>
/// Reads the snooze times that the user types in the snooze picker, such as "tomorrow", "fri 9am", "in 2 hours" or
/// "2026-12-24 8:00", and gives the presets. All times are local.
/// </summary>
/// <remarks>
/// A day without a time means 8:00, and "tonight" means 20:00. A time alone means today, or tomorrow when it has
/// passed. A weekday means the next such day, or today when its time is still to come. Text that the parser cannot
/// read, and a time that is not in the future, give null. The UI test project links this file, so it uses no WinRT
/// type.
/// </remarks>
internal static partial class SnoozeParser
{
    private static readonly TimeSpan Morning = TimeSpan.FromHours(8);
    private static readonly TimeSpan Evening = TimeSpan.FromHours(20);

    private static readonly string[] Weekdays = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

    /// <summary>
    /// Gives the presets: Later today at 18:00 (until 17:00), Tomorrow at 8:00, This weekend (Saturday at 8:00) and
    /// Next week (Monday at 8:00).
    /// </summary>
    /// <param name="now">The local time now.</param>
    /// <returns>The AutomationId, the text and the local time of each preset.</returns>
    internal static IEnumerable<(string Id, string Text, DateTime At)> Presets(DateTime now)
    {
        DateTime today = now.Date;
        if (now <= today.AddHours(17))
        {
            yield return ("SnoozeLaterToday", "Later today", today.AddHours(18));
        }

        yield return ("SnoozeTomorrow", "Tomorrow", today.AddDays(1) + Morning);
        yield return ("SnoozeWeekend", "This weekend", Weekend(now));
        yield return ("SnoozeNextWeek", "Next week", NextWeek(today));
    }

    /// <summary>
    /// Reads a typed snooze time.
    /// </summary>
    /// <param name="text">The text, in any case.</param>
    /// <param name="now">The local time now.</param>
    /// <returns>The local time, or null when the text is not a time in the future.</returns>
    internal static DateTime? Parse(string text, DateTime now) => Parse(text, now, out _);

    /// <summary>
    /// Reads a typed snooze time, and tells a time that has passed from text that is no time.
    /// </summary>
    /// <param name="text">The text, in any case.</param>
    /// <param name="now">The local time now.</param>
    /// <param name="past">True when the text is a time that is not in the future.</param>
    /// <param name="zone">The time zone of <paramref name="now"/>, or null for the local zone. Minutes and hours count
    /// real time, so "in 2 hours" stays 2 hours over a change of daylight saving time.</param>
    /// <returns>The local time, or null when the text is not a time in the future.</returns>
    internal static DateTime? Parse(string text, DateTime now, out bool past, TimeZoneInfo? zone = null)
    {
        string input = Spaces().Replace(text.Trim().ToLowerInvariant(), " ");
        DateTime? at = ParseAny(input, now, zone ?? TimeZoneInfo.Local);
        past         = at <= now;
        return at > now ? at : null;
    }

    private static DateTime? ParseAny(string input, DateTime now, TimeZoneInfo zone)
    {
        DateTime today = now.Date;

        // In N units
        if (After().Match(input) is { Success: true } after)
        {
            int count = int.Parse(after.Groups[1].Value, CultureInfo.InvariantCulture);
            DateTime utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(now, DateTimeKind.Unspecified), zone);
            return after.Groups[2].Value[0] switch
            {
                'm' => TimeZoneInfo.ConvertTimeFromUtc(utc.AddMinutes(count), zone),
                'h' => TimeZoneInfo.ConvertTimeFromUtc(utc.AddHours(count), zone),
                'd' => now.AddDays(count),
                _   => now.AddDays(count * 7),
            };
        }

        switch (input)
        {
            case "tonight":
                return today + Evening;
            case "later today":
                return today.AddHours(18);
            case "next week":
                return NextWeek(today);
            case "this weekend" or "weekend":
                return Weekend(now);
        }

        // A day, then an optional time
        (string day, string rest) = input.IndexOf(' ', StringComparison.Ordinal) is int space and > 0 ? (input[..space], input[(space + 1)..]) : (input, "");
        TimeSpan? time = rest.Length > 0 ? ParseTime(rest) : Morning;
        if (time is null)
        {
            return TimeOnly(input, now);
        }

        if (day == "today")
        {
            return rest.Length > 0 ? today + time : null;
        }

        if (day == "tomorrow")
        {
            return today.AddDays(1) + time;
        }

        int weekday = Array.FindIndex(Weekdays, name => day.Length >= 3 && name == day[..3] && WeekdayName(name).StartsWith(day, StringComparison.Ordinal));
        if (weekday >= 0)
        {
            int ahead    = ((weekday - (int)today.DayOfWeek) + 7) % 7;
            DateTime at  = today.AddDays(ahead) + time.Value;
            return at > now ? at : at.AddDays(7);
        }

        if (DateTime.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date))
        {
            return date + time;
        }

        return TimeOnly(input, now);
    }

    // A time alone: today, or tomorrow when it has passed.
    private static DateTime? TimeOnly(string input, DateTime now)
    {
        if (ParseTime(input) is not { } time)
        {
            return null;
        }

        DateTime at = now.Date + time;
        return at > now ? at : at.AddDays(1);
    }

    // 9am, 9:30 pm, 21:00 or 8:00.
    private static TimeSpan? ParseTime(string text)
    {
        if (Clock().Match(text) is not { Success: true } match)
        {
            return null;
        }

        int hour      = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        int minute    = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        string suffix = match.Groups[3].Value;
        if (minute > 59 || (suffix.Length > 0 ? hour is < 1 or > 12 : hour > 23) || (suffix.Length == 0 && !match.Groups[2].Success))
        {
            return null;
        }

        if (suffix.Length > 0)
        {
            hour = (hour % 12) + (suffix == "pm" ? 12 : 0);
        }

        return new TimeSpan(hour, minute, 0);
    }

    // The coming Saturday at 8:00. On Saturday after 8:00, the next one.
    private static DateTime Weekend(DateTime now)
    {
        int ahead   = ((int)DayOfWeek.Saturday - (int)now.DayOfWeek + 7) % 7;
        DateTime at = now.Date.AddDays(ahead) + Morning;
        return at > now ? at : at.AddDays(7);
    }

    // Monday of next week at 8:00. On Sunday and Monday, next week starts on the Monday after the coming one.
    private static DateTime NextWeek(DateTime today)
    {
        int toMonday = ((int)DayOfWeek.Monday - (int)today.DayOfWeek + 7) % 7;
        return today.AddDays(toMonday <= 1 ? toMonday + 7 : toMonday) + Morning;
    }

    private static string WeekdayName(string shortName) => shortName switch
    {
        "sun" => "sunday",
        "mon" => "monday",
        "tue" => "tuesday",
        "wed" => "wednesday",
        "thu" => "thursday",
        "fri" => "friday",
        _     => "saturday",
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^in ([1-9]\d{0,3}) ?(m|min|mins|minutes?|h|hr|hrs|hours?|d|days?|w|weeks?)$")]
    private static partial Regex After();

    [GeneratedRegex(@"^(\d{1,2})(?::(\d{2}))? ?(am|pm)?$")]
    private static partial Regex Clock();
}
