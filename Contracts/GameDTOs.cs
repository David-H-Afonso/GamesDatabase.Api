namespace GamesDatabase.Api.Contracts;

public class GameDto
{
    public int Id { get; set; }
    public int StatusId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Developer { get; set; }
    public int? Grade { get; set; }
    public int? Critic { get; set; }
    public string? CriticProvider { get; set; }
    public int? Story { get; set; }
    public int? Completion { get; set; }
    public decimal? Score { get; set; }
    public int? PlatformId { get; set; }
    public string? Released { get; set; }
    public string? Started { get; set; }
    public string? Finished { get; set; }
    public string? Comment { get; set; }
    public List<int> PlayWithIds { get; set; } = new List<int>();
    public int? PlayedStatusId { get; set; }
    public string? Logo { get; set; }
    public string? Hero { get; set; }
    public string? Cover { get; set; }

    // Price comparison fields
    public bool? IsCheaperByKey { get; set; }
    public string? KeyStoreUrl { get; set; }
    public bool Favorite { get; set; }
    public bool IsSample { get; set; }
    public string? SampleArtworkKey { get; set; }

    // Steam integration
    public int? SteamAppId { get; set; }
    public int? SteamPlaytimeForever { get; set; }
    public int? SteamPlaytime2Weeks { get; set; }
    public DateTime? SteamLastSynced { get; set; }
    public int SteamAchievementsUnlocked { get; set; }
    public int SteamAchievementsTotal { get; set; }
    public int SteamSetsCompleted { get; set; }
    public int SteamSetsTotal { get; set; }
    public bool SteamCompletionPreserved { get; set; }
    public bool IsCompleted { get; set; }
    public bool IsFullyCompleted { get; set; }
    public string? SteamFinishedSource { get; set; }
    public string? SteamFinishedLastValue { get; set; }
    public DateTime? SteamFinishedSyncedAt { get; set; }
    public string? SteamFinishedRejectedValue { get; set; }
    public string? SteamStartedRejectedValue { get; set; }
    public int? ManualPlaytimeMinutes { get; set; }
    public bool ManualPlaytimeIsAdditive { get; set; }

    // Manual declaration, independent of achievement counts.
    public bool IsManuallyCompleted { get; set; }
    public string? ManualCompletion { get; set; }

    // Audit fields
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    // Navigation properties simplificadas (solo datos básicos)
    public string? StatusName { get; set; }
    public string? PlatformName { get; set; }
    public string? PlatformLogo { get; set; }
    public List<string> PlayWithNames { get; set; } = new List<string>();
    public string? PlayedStatusName { get; set; }
}

public class GameCreateDto
{
    /// <summary>Optional client-generated UUID. Retrying the same row returns its game, never a duplicate.</summary>
    public Guid? CreationRequestId { get; set; }
    public int StatusId { get; set; }
    public string Name { get; set; } = string.Empty;
    [System.ComponentModel.DataAnnotations.MaxLength(150)]
    public string? Developer { get; set; }
    public int? Grade { get; set; }
    public int? Critic { get; set; }
    public string? CriticProvider { get; set; }
    public int? Story { get; set; }
    public int? Completion { get; set; }
    public int? PlatformId { get; set; }
    public string? Released { get; set; }
    public string? Started { get; set; }
    public string? Finished { get; set; }
    public string? Comment { get; set; }
    public List<int> PlayWithIds { get; set; } = new List<int>();
    public int? PlayedStatusId { get; set; }
    public string? Logo { get; set; }
    public string? Hero { get; set; }
    public string? Cover { get; set; }

    // Price comparison fields
    public bool? IsCheaperByKey { get; set; }
    public string? KeyStoreUrl { get; set; }
    public bool? Favorite { get; set; }

    // Steam integration
    public int? SteamAppId { get; set; }
    public int? ManualPlaytimeMinutes { get; set; }
    public bool ManualPlaytimeIsAdditive { get; set; }

    public bool? IsManuallyCompleted { get; set; }
    // Omit when unused so existing create-request fingerprints stay valid.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ManualCompletion { get; set; }
}

public class GameUpdateDto
{
    public int? StatusId { get; set; }
    public string? Name { get; set; }
    [System.ComponentModel.DataAnnotations.MaxLength(150)]
    public string? Developer { get; set; }
    public int? Grade { get; set; }
    public int? Critic { get; set; }
    public string? CriticProvider { get; set; }
    public int? Story { get; set; }
    public int? Completion { get; set; }

    public int? PlatformId { get; set; }
    public string? Released { get; set; }
    public string? Started { get; set; }
    public string? Finished { get; set; }
    public string? Comment { get; set; }
    public List<int>? PlayWithIds { get; set; }
    public int? PlayedStatusId { get; set; }
    public string? Logo { get; set; }
    public string? Hero { get; set; }
    public string? Cover { get; set; }

    // Price comparison fields
    public bool? IsCheaperByKey { get; set; }
    public string? KeyStoreUrl { get; set; }
    public bool? Favorite { get; set; }

    // Steam integration
    public int? SteamAppId { get; set; }
    public int? ManualPlaytimeMinutes { get; set; }
    public bool? ManualPlaytimeIsAdditive { get; set; }

    public bool? IsManuallyCompleted { get; set; }
    public string? ManualCompletion { get; set; }
}

public class BulkUpdateGameDto
{
    public int[]? GameIds { get; set; }
    public int? StatusId { get; set; }
    public int? PlatformId { get; set; }
    public int[]? PlayWithIds { get; set; }
    /// <summary>What to do with PlayWithIds: replace (default), add or remove.</summary>
    public string? PlayWithMode { get; set; }
    public int? PlayedStatusId { get; set; }
    public bool? IsCheaperByKey { get; set; }
    public bool? Favorite { get; set; }
    public int? Grade { get; set; }
    public string? Started { get; set; }
    public string? Finished { get; set; }
    public string? Released { get; set; }
    public string? Developer { get; set; }
    public string? ManualCompletion { get; set; }
    public string? Comment { get; set; }
    /// <summary>What to do with Comment: replace (default) or append below the existing one.</summary>
    public string? CommentMode { get; set; }
    /// <summary>Fields to empty, by JSON name. A null or missing value above means "leave as it is".</summary>
    public string[]? Clear { get; set; }
}

public class GameSummaryDto
{
    public int TotalGames { get; set; }
    public DateTime? LastUpdatedAt { get; set; }
    public List<GameSummaryStatusDto> ByStatus { get; set; } = new();
}

public class GameSummaryStatusDto
{
    public int StatusId { get; set; }
    public string StatusName { get; set; } = string.Empty;
    public int Count { get; set; }
}

public class GameStatusPatchDto
{
    [System.ComponentModel.DataAnnotations.Range(1, int.MaxValue)]
    public int StatusId { get; set; }
}

public class BulkUpdateResult
{
    public int UpdatedCount { get; set; }
    public int TotalRequested { get; set; }
}
