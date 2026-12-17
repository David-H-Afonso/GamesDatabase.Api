using System.Globalization;
using Microsoft.Data.Sqlite;

namespace GamesDatabase.Api.Common;

/// <summary>Calendar-date release rules, independent of stored time or the server's timezone.</summary>
public static class ReleaseDateMatching
{
    public static bool OnOrAfter(string? released, string today)
    {
        return TryParse(released, out var date)
            && DateOnly.TryParseExact(today, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var minimum)
            && date >= minimum;
    }

    public static bool InYear(string? released, int year) =>
        year is >= 1 and <= 9999 && TryParse(released, out var date) && date.Year == year;

    private static bool TryParse(string? released, out DateOnly date)
    {
        date = default;
        if (released is null || released.Length < 10 || released.Length > 10 && released[10] is not ('T' or ' ')) return false;
        return DateOnly.TryParseExact(released[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    public static TimeZoneInfo? FindTimeZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 100) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { return null; }
        catch (InvalidTimeZoneException) { return null; }
    }

    public static string Today(TimeZoneInfo zone, DateTimeOffset now) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static void Register(SqliteConnection connection)
    {
        connection.CreateFunction<string?, string, bool>("gdb_release_on_or_after", OnOrAfter, isDeterministic: true);
        connection.CreateFunction<string?, int, bool>("gdb_release_in_year", InYear, isDeterministic: true);
    }
}
