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
    public int GameCount { get; set; }
    public DateTime UpdatedAt { get; set; }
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

public sealed class PlaylistRulesDto
{
    public NameSearchDto? NameSearch { get; set; }
    public string? Search { get; set; }
    public List<int> StatusIds { get; set; } = [];
    public List<int> PlatformIds { get; set; } = [];
    public List<int> PlayedStatusIds { get; set; } = [];
    public bool? Favorite { get; set; }
    public bool PlayingNow { get; set; }
    public bool UpcomingReleases { get; set; }
    public string? ReleaseTimeZone { get; set; }
    public int? GotyYear { get; set; }
    public int? PlayedYear { get; set; }
    public int? ReleaseYear { get; set; }
    public int? MinGrade { get; set; }
    public int? MaxGrade { get; set; }
    public int? MinCritic { get; set; }
    public int? MaxCritic { get; set; }
    public decimal? MinScore { get; set; }
    public decimal? MaxScore { get; set; }
    public int? ReleasedFromYear { get; set; }
    public int? ReleasedToYear { get; set; }
    public bool? HasSteam { get; set; }
    public bool? FullCompletion { get; set; }
    public bool? AllAchievements { get; set; }
    public string SortBy { get; set; } = "Position";
    public bool SortDescending { get; set; }
    public int? Limit { get; set; }
    public List<int> OrderedGameIds { get; set; } = [];
    public List<int> StatusPriorityIds { get; set; } = [];
    public bool GroupByStatus { get; set; }
    public List<int> ExcludedGameIds { get; set; } = [];
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? AdditionalProperties { get; set; }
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
