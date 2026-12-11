namespace GamesDatabase.Api.Application.Interfaces;

public sealed class GameArtworkLookup
{
    public List<PublicGameMetadata> Sources { get; set; } = [];
    public bool Unavailable { get; set; }
    public int? RetryAfterSeconds { get; set; }
    public List<Contracts.GameMetadataIdentityDto> Matches { get; set; } = [];
    public Dictionary<string, List<GameArtworkAsset>> ArtworkOptions { get; set; } = [];
}

public sealed class GameArtworkAsset
{
    public string AssetId { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public int? SteamGridDbId { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
}

public interface IGameArtworkProvider
{
    Task<GameArtworkLookup> LookupAsync(IReadOnlyList<PublicGameMetadata> editionSources, IReadOnlyCollection<string> fields, CancellationToken cancellationToken, bool forceRefresh = false, int? selectedLaunchBoxId = null, int? selectedSteamGridDbId = null, string? selectedProvider = null, bool includeArtworkOptions = false, IReadOnlySet<string>? selectedProviders = null, bool includeWordmarks = false);
}
