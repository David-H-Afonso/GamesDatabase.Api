namespace GamesDatabase.Api.Configuration;

/// <summary>A PC stays connected for a year from its last use, unless someone removes it.</summary>
public static class CompanionLifetime
{
    public const int InactivityDays = 365;
    public const int PreviousRefreshGraceMinutes = 2;
    public static DateTime UnusedSince(DateTime now) => now.AddDays(-InactivityDays);
}
