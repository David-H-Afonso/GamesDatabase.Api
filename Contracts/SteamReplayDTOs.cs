namespace GamesDatabase.Api.Contracts.Steam;

/// <summary>What GDB keeps of a Steam Replay. Shares are hundredths of a percent, as Steam gives them.</summary>
public sealed class SteamReplaySummary
{
    public long Seconds { get; set; }
    public int Sessions { get; set; }
    public int NewGames { get; set; }
    public int Demos { get; set; }
    public int Achievements { get; set; }
    public int RareAchievements { get; set; }
    public int GamesWithAchievements { get; set; }
    public int LongestStreakDays { get; set; }
    public DateOnly? StreakStart { get; set; }
    public SteamReplayShares Shares { get; set; } = new();
    /// <summary>The average Steam player, when Steam gives it.</summary>
    public SteamReplayAverage? Average { get; set; }
    public SteamReplayReleases? Releases { get; set; }
    public List<SteamReplayMonth> Months { get; set; } = [];
    public List<SteamReplayGame> Games { get; set; } = [];
}

public sealed class SteamReplayShares
{
    public int Deck { get; set; }
    public int Controller { get; set; }
    public int Linux { get; set; }
    public int Windows { get; set; }
    public int Mac { get; set; }
    public int Vr { get; set; }
}

public sealed record SteamReplayAverage(int Games, int Achievements, int StreakDays);

/// <summary>Share of the time in games released that year, in the <paramref name="RecentYears"/> before it, and older ones.</summary>
public sealed record SteamReplayReleases(int New, int Recent, int Classic, int RecentYears);

public sealed class SteamReplayMonth
{
    public int Month { get; set; }
    public long Seconds { get; set; }
    public int Sessions { get; set; }
    /// <summary>Seconds played by AppID.</summary>
    public Dictionary<int, long> Games { get; set; } = [];
}

public sealed class SteamReplayGame
{
    public int AppId { get; set; }
    public string? Name { get; set; }
    public string? HeaderImageUrl { get; set; }
    public long Seconds { get; set; }
    public int Sessions { get; set; }
    public bool IsNew { get; set; }
    public bool IsDemo { get; set; }
}

public sealed class SteamReplayDto
{
    public int Year { get; set; }
    public DateTime FetchedAt { get; set; }
    public SteamReplaySummary Replay { get; set; } = new();
    /// <summary>The user's GDB game by AppID, for the ones that are in the library. One without an AppID is found by its title.</summary>
    public Dictionary<int, int> GameIds { get; set; } = [];
}

/// <summary>Status: saved, notShared (Steam answers with nothing), blocked or failed. Only saved changes what was kept.</summary>
public sealed record SteamReplayImportResult(int Year, string Status);
