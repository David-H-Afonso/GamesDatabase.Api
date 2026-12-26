using System.Text.Json;

namespace GamesDatabase.Api.Contracts;

public sealed class GameMetadataLookupRequest
{
    public bool Overwrite { get; set; }
    public bool IncludeArtwork { get; set; } = true;
    public bool IncludeDurations { get; set; } = true;
    public bool IncludeCritic { get; set; } = true;
    /// <summary>Version 2 explains critic provenance and requests a fresh replacement lookup.</summary>
    public int ReviewVersion { get; set; } = 1;
    public int? SteamAppId { get; set; }
    public string? WikidataId { get; set; }
    public string? DekuDealsSlug { get; set; }
    public int? LaunchBoxId { get; set; }
    public int? SteamGridDbId { get; set; }
    /// <summary>Explicit image source for a manual review; null preserves automatic batch selection.</summary>
    public string? ArtworkProvider { get; set; }
    public List<string>? ArtworkProviders { get; set; }
    public bool IncludeArtworkWordmarks { get; set; }
    public bool BestMatch { get; set; }
    /// <summary>One review for everything: resolves the game first, whatever the artwork source, and groups its candidates.</summary>
    public bool Unified { get; set; }
    /// <summary>Title to look up instead of the library name, which is never changed by searching.</summary>
    public string? SearchName { get; set; }
    /// <summary>The user says DekuDealsSlug is this same game, although years or platforms differ.</summary>
    public bool ConfirmDekuDeals { get; set; }
    /// <summary>Unified reviews reuse recent source reads unless a fresh one is requested.</summary>
    public bool Refresh { get; set; }
    /// <summary>Optional role scope for explicit artwork lookups; omitted keeps the legacy all-role behavior.</summary>
    public List<string>? ArtworkRoles { get; set; }
}
public sealed class GameMetadataIdentityDto
{
    public string Source { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public int? SteamAppId { get; set; }
    public string? WikidataId { get; set; }
    public string? DekuDealsSlug { get; set; }
    public int? LaunchBoxId { get; set; }
    public int? SteamGridDbId { get; set; }
    public int? ReleaseYear { get; set; }
    public List<string> Platforms { get; set; } = [];
    public string? ImageUrl { get; set; }
}
/// <summary>One game, with the identity each source gives it.</summary>
public sealed class GameMetadataCandidateDto
{
    public string Name { get; set; } = string.Empty;
    public int? ReleaseYear { get; set; }
    public List<string> Platforms { get; set; } = [];
    public string? ImageUrl { get; set; }
    /// <summary>The proposals in this preview come from this game.</summary>
    public bool Selected { get; set; }
    public List<GameMetadataIdentityDto> Sources { get; set; } = [];
}
public sealed class GameMetadataFieldDto
{
    public string Field { get; set; } = string.Empty;
    public JsonElement Value { get; set; }
    public JsonElement Current { get; set; }
    public string Source { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public decimal? SourceHours { get; set; }
    public string? CriticProvider { get; set; }
    public string? CurrentCriticProvider { get; set; }
    public string? CriticUrl { get; set; }
    public string? CriticScope { get; set; }
    public bool Unchanged { get; set; }
}
public sealed class GameMetadataPreviewDto
{
    public bool Overwrite { get; set; }
    public int ReviewVersion { get; set; } = 1;
    public string? Token { get; set; }
    public int? ReviewExpiresInSeconds { get; set; }
    public List<GameMetadataIdentityDto> Matches { get; set; } = [];
    public List<GameMetadataCandidateDto> Candidates { get; set; } = [];
    public List<GameMetadataFieldDto> Fields { get; set; } = [];
    public Dictionary<string, List<GameMetadataArtworkOptionDto>> ArtworkOptions { get; set; } = [];
    public List<string> Notices { get; set; } = [];
    public int? RetryAfterSeconds { get; set; }
}
public sealed class GameMetadataArtworkOptionDto
{
    public string AssetId { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public int? SteamGridDbId { get; set; }
    public string Value { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? SelectionToken { get; set; }
}
internal static class GameMetadataErrors
{
    public const string ReviewExpired = "metadataReviewExpired";
}
public sealed class GameMetadataApplyRequest
{
    public string Token { get; set; } = string.Empty;
    public List<string> Fields { get; set; } = [];
    /// <summary>Server-issued asset IDs, by artwork role; URLs are always resolved from the signed review.</summary>
    public Dictionary<string, string>? ArtworkChoices { get; set; }
}
public sealed class MetadataArtworkPreferenceRequest
{
    public string Token { get; set; } = string.Empty;
    public bool Dismissed { get; set; }
}
public sealed class GameMetadataApplyDto
{
    public GameDto Game { get; set; } = new();
    public List<string> AppliedFields { get; set; } = [];
    public List<string> UnchangedFields { get; set; } = [];
}
