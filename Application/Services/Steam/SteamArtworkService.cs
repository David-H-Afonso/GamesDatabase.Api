using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Contracts.Steam;

namespace GamesDatabase.Api.Application.Services.Steam;

/// <summary>Resolves candidates, never clears/saves a game or starts a player-data sync.</summary>
public sealed class SteamArtworkService(ISteamStoreService store) : ISteamArtworkService
{
    public async Task<SteamAssetUrlsDto?> GetAsync(int appId, CancellationToken cancellationToken = default, string? preferredRole = null, bool includeAlternatives = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(appId);
        cancellationToken.ThrowIfCancellationRequested();
        // Alternatives always need the store page too: ask for both at once.
        var storePage = includeAlternatives ? store.GetCommunityIconUrlAsync(appId, cancellationToken) : null;
        var published = store.GetAssetUrlsAsync(appId, cancellationToken);
        if (storePage is not null) await Task.WhenAll(published, storePage);
        var assets = await published;
        cancellationToken.ThrowIfCancellationRequested();
        var result = new SteamAssetUrlsDto
        {
            LogoUrl = LogoCandidate(assets?.LogoUrl, appId),
            HeroUrl = Candidate(assets?.HeroUrl),
            CoverUrl = Candidate(assets?.CoverUrl)
        };
        var logoOptions = new List<SteamLogoOptionDto>();
        foreach (var option in assets?.LogoOptions ?? [])
            if (LogoCandidate(option.Url, appId) is { } candidate && logoOptions.All(existing => existing.Url != candidate))
                logoOptions.Add(new(option.Kind, candidate));
        if (result.LogoUrl is { } primaryLogo && logoOptions.All(option => option.Url != primaryLogo))
            logoOptions.Insert(0, new("community-icon", primaryLogo));
        if (includeAlternatives || result.LogoUrl is null)
        {
            var fallbackLogo = LogoCandidate(await (storePage ?? store.GetCommunityIconUrlAsync(appId, cancellationToken)), appId);
            cancellationToken.ThrowIfCancellationRequested();
            if (fallbackLogo is not null && logoOptions.All(option => option.Url != fallbackLogo))
                logoOptions.Add(new("store-page", fallbackLogo));
        }
        result.LogoUrl ??= logoOptions.FirstOrDefault()?.Url;
        if (logoOptions.Count > 0) result.LogoOptions = logoOptions;
        if (assets?.HeroOptions is [var storeHero, var panorama] &&
            PublicArtworkUrl.Valid(storeHero.Url) && PublicArtworkUrl.Valid(panorama.Url))
        {
            result.HeroOptions = [storeHero, panorama];
        }
        SteamAppDetailsDto? details = null;
        if (result.HeroUrl is null)
        {
            details = await store.GetAppDetailsAsync(appId, cancellationToken);
            result.HeroUrl = Candidate(details?.HeaderImageUrl);
            cancellationToken.ThrowIfCancellationRequested();
        }
        // A missing role stays missing. Cover must not silently become Hero,
        // nor may a modern content-hashed CDN path be guessed from an App ID.
        return result.LogoUrl is null && result.HeroUrl is null && result.CoverUrl is null ? null : result;
    }

    private static string? Candidate(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "https" or "http" && string.IsNullOrEmpty(uri.UserInfo)
            ? uri.AbsoluteUri : null;

    private static string? LogoCandidate(string? value, int appId)
    {
        var candidate = Candidate(value);
        if (candidate is null || !PublicArtworkUrl.Valid(candidate) || !PublicArtworkUrl.IsSteamCommunityIcon(candidate)) return null;
        var path = new Uri(candidate).AbsolutePath;
        return path.Contains($"/images/apps/{appId}/", StringComparison.OrdinalIgnoreCase) ? candidate : null;
    }
}
