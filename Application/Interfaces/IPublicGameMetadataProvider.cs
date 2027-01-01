using GamesDatabase.Api.Contracts;

namespace GamesDatabase.Api.Application.Interfaces;

public sealed class PublicGameMetadata
{
    public GameMetadataIdentityDto Identity { get; set; } = new();
    public Dictionary<string, object> Fields { get; set; } = [];
    public Dictionary<string, List<GameArtworkAsset>> ArtworkOptions { get; set; } = [];
    public Dictionary<string, decimal> SourceHours { get; set; } = [];
    public string? CriticProvider { get; set; }
    public string? CriticUrl { get; set; }
    public string? CriticScope { get; set; }
    // Server-side discovery evidence, never accepted as arbitrary client URLs.
    public List<string> OfficialUrls { get; set; } = [];
    /// <summary>Steam pages a catalog links to. They confirm an identity; another ID can be a different package of the same game.</summary>
    public List<int> SteamAppIds { get; set; } = [];
    public string? ListedDeveloper { get; set; }
    public string? CommonsLogo { get; set; }
    public Dictionary<string, string> ArtworkCandidates { get; set; } = [];
    public List<string> Aliases { get; set; } = [];
    public List<string> Notices { get; set; } = [];
}
public interface IPublicGameMetadataProvider
{
    Task<List<GameMetadataIdentityDto>> SearchSteamAsync(string name, CancellationToken cancellationToken);
    Task<PublicGameMetadata?> SteamAsync(int appId, bool artwork, CancellationToken cancellationToken, bool includeArtworkAlternatives = false);
    Task<List<PublicGameMetadata>> WikidataAsync(string name, int? appId, CancellationToken cancellationToken, string? selectedId = null, bool forceRefresh = false);
    /// <summary>The Metacritic score of one platform, or null when no public article states it for that platform.</summary>
    Task<PublicGameMetadata?> PlatformCriticAsync(int? appId, string? wikidataId, string platform, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<PublicGameMetadata?>(null);
    /// <summary>SteamDB's rating, calculated from Steam's own review figures: SteamDB itself is never read.</summary>
    Task<PublicGameMetadata?> SteamDbRatingAsync(int appId, CancellationToken cancellationToken, bool forceRefresh = false) => Task.FromResult<PublicGameMetadata?>(null);
}
