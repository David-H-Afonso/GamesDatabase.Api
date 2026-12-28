namespace GamesDatabase.Api.Contracts;

public enum PlaylistExportReference
{
    Id,
    Name
}

public sealed class PlaylistDto
{
    public bool IsSample { get; set; }
    public int? GroupId { get; set; }
    public int? MaxLength { get; set; }
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? HeroUrl { get; set; }
    public string? CoverUrl { get; set; }
    public string? LogoUrl { get; set; }
    public string? HeroUrlOverride { get; set; }
    public string? CoverUrlOverride { get; set; }
    public string? LogoUrlOverride { get; set; }
    public bool IsAutomatic { get; set; }
    public PlaylistRulesDto? Rules { get; set; }
    public int SortOrder { get; set; }
    public bool Pinned { get; set; }
    public DateTime? LastOpenedAt { get; set; }
    public int GameCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public List<PlaylistItemDto> Items { get; set; } = [];
}

public sealed class PlaylistSummaryDto
{
    public bool IsSample { get; set; }
    public int? GroupId { get; set; }
    public int? MaxLength { get; set; }
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? HeroUrl { get; set; }
    public string? CoverUrl { get; set; }
    public string? LogoUrl { get; set; }
    public string? HeroUrlOverride { get; set; }
    public string? CoverUrlOverride { get; set; }
    public string? LogoUrlOverride { get; set; }
    public bool IsAutomatic { get; set; }
    public PlaylistRulesDto? Rules { get; set; }
    public int SortOrder { get; set; }
    public bool Pinned { get; set; }
    public DateTime? LastOpenedAt { get; set; }
    public int GameCount { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Every playlist with its first games. A game in several lists travels once, in <see cref="Games"/>.</summary>
public sealed class PlaylistShelvesDto
{
    public List<PlaylistShelfDto> Shelves { get; set; } = [];
    public List<GameDto> Games { get; set; } = [];
}

public sealed class PlaylistShelfDto
{
    public PlaylistSummaryDto Playlist { get; set; } = null!;
    public List<int> GameIds { get; set; } = [];
}

public sealed class PlaylistItemDto
{
    public int Id { get; set; }
    public int GameId { get; set; }
    public int Position { get; set; }
    public GameDto Game { get; set; } = null!;
}

public sealed class PlaylistCreateDto
{
    [System.ComponentModel.DataAnnotations.Range(1, int.MaxValue)]
    public int? MaxLength { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? HeroUrl { get; set; }
    public string? CoverUrl { get; set; }
    public string? LogoUrl { get; set; }
    public bool IsAutomatic { get; set; }
    public PlaylistRulesDto? Rules { get; set; }
}

public sealed class PlaylistUpdateDto
{
    private int? maxLength;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool MaxLengthSpecified { get; private set; }
    [System.ComponentModel.DataAnnotations.Range(1, int.MaxValue)]
    public int? MaxLength { get => maxLength; set { maxLength = value; MaxLengthSpecified = true; } }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string? HeroUrl { get; set; }
    public string? CoverUrl { get; set; }
    public string? LogoUrl { get; set; }
    public bool? IsAutomatic { get; set; }
    public PlaylistRulesDto? Rules { get; set; }
}

/// <summary>What a game must meet. Everything set here has to hold; the values of one list are alternatives.</summary>
public class PlaylistConditionsDto
{
    public NameSearchDto? NameSearch { get; set; }
    public string? Search { get; set; }
    public List<int> StatusIds { get; set; } = [];
    public List<int> ExcludedStatusIds { get; set; } = [];
    public List<int> PlatformIds { get; set; } = [];
    public List<int> PlayedStatusIds { get; set; } = [];
    public List<int> PlayWithIds { get; set; } = [];
    public bool? Favorite { get; set; }
    public bool PlayingNow { get; set; }
    public bool UpcomingReleases { get; set; }
    public string? ReleaseTimeZone { get; set; }
    public int? GotyYear { get; set; }
    public int? PlayedYear { get; set; }
    public int? ReleaseYear { get; set; }
    public bool? HasGrade { get; set; }
    public int? MinGrade { get; set; }
    public int? MaxGrade { get; set; }
    public int? MinCritic { get; set; }
    public int? MaxCritic { get; set; }
    public decimal? MinScore { get; set; }
    public decimal? MaxScore { get; set; }
    /// <summary>Estimated hours to finish the story.</summary>
    public int? MinStory { get; set; }
    public int? MaxStory { get; set; }
    /// <summary>Estimated hours to complete the game.</summary>
    public int? MinCompletion { get; set; }
    public int? MaxCompletion { get; set; }
    /// <summary>Hours played: Steam time and the manual adjustment, as shown in the library.</summary>
    public int? MinHours { get; set; }
    public int? MaxHours { get; set; }
    public int? ReleasedFromYear { get; set; }
    public int? ReleasedToYear { get; set; }
    /// <summary>Inclusive yyyy-MM-dd dates. Started and finished also look at replays.</summary>
    public string? StartedFrom { get; set; }
    public string? StartedTo { get; set; }
    public string? FinishedFrom { get; set; }
    public string? FinishedTo { get; set; }
    public string? AddedFrom { get; set; }
    public string? AddedTo { get; set; }
    public bool? HasReview { get; set; }
    public bool? HasReplays { get; set; }
    public bool? HasAllArtwork { get; set; }
    public bool? HasSteam { get; set; }
    public bool? FullCompletion { get; set; }
    public bool? AllAchievements { get; set; }
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? AdditionalProperties { get; set; }
}

public sealed class PlaylistRulesDto : PlaylistConditionsDto
{
    /// <summary>More sets of conditions: a game enters when it meets the ones above or any of these.</summary>
    public List<PlaylistConditionsDto> AnyOf { get; set; } = [];
    public string SortBy { get; set; } = "Position";
    public bool SortDescending { get; set; }
    public int? Limit { get; set; }
    public List<int> OrderedGameIds { get; set; } = [];
    public List<int> StatusPriorityIds { get; set; } = [];
    public bool GroupByStatus { get; set; }
    public List<int> ExcludedGameIds { get; set; } = [];
    /// <summary>Games added by hand: they belong to the list even when they do not meet its conditions.</summary>
    public List<int> IncludedGameIds { get; set; } = [];
}

public sealed class PlaylistPinDto
{
    public bool Pinned { get; set; }
}

public sealed class PlaylistPreviewRequest
{
    public PlaylistRulesDto Rules { get; set; } = new();
    public int? MaxLength { get; set; }
    public int PreviewCount { get; set; } = 5;
}

public sealed class PlaylistPreviewDto
{
    public int TotalMatches { get; set; }
    public int ReturnedCount { get; set; }
    public List<GameDto> Games { get; set; } = [];
}

public sealed class AddPlaylistItemDto
{
    public int GameId { get; set; }
    public int? StatusId { get; set; }
    /// <summary>Puts the game in an automatic playlist by hand, without asking it to meet the rules or changing it.</summary>
    public bool AlwaysInclude { get; set; }
}

/// <summary>Whether a game belongs in an automatic playlist and, if it does not, why.</summary>
public sealed class PlaylistFitDto
{
    public bool Matches { get; set; }
    /// <summary>The game was taken off the list by hand.</summary>
    public bool Excluded { get; set; }
    /// <summary>Active statuses that would make the game meet the rules.</summary>
    public List<int> StatusIds { get; set; } = [];
    /// <summary>For each set of conditions, in order, the rule fields that the game does not meet.</summary>
    public List<List<string>> Unmet { get; set; } = [];
}

/// <summary>Several games at once, by their game ID in manual and automatic playlists alike.</summary>
public sealed class PlaylistGamesDto
{
    public List<int> GameIds { get; set; } = [];
}

public sealed class ReorderPlaylistItemsDto
{
    public List<int> OrderedIds { get; set; } = [];
}

public sealed class ReorderPlaylistsDto
{
    public List<int> OrderedIds { get; set; } = [];
}

public sealed class PlaylistTransferDto
{
    [System.ComponentModel.DataAnnotations.Range(1, int.MaxValue)]
    public int? MaxLength { get; set; }
    public string Format { get; set; } = "games-database-playlist";
    public int Version { get; set; } = 1;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? HeroUrl { get; set; }
    public string? CoverUrl { get; set; }
    public string? LogoUrl { get; set; }
    public List<PlaylistGameReferenceDto> Games { get; set; } = [];
}

public sealed class PlaylistGameReferenceDto
{
    public int? GameId { get; set; }
    public string? Name { get; set; }
}
