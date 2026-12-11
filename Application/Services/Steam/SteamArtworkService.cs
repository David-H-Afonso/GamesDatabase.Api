using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Contracts.Steam;

namespace GamesDatabase.Api.Application.Services.Steam;

/// <summary>Resolves candidates, never clears/saves a game or starts a player-data sync.</summary>
public sealed class SteamArtworkService(ISteamStoreService store) : ISteamArtworkService
{
    public async Task<SteamAssetUrlsDto?> GetAsync(int appId, CancellationToken cancellationToken = default, string? preferredRole = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(appId);
        cancellationToken.ThrowIfCancellationRequested();
        var assets = await store.GetAssetUrlsAsync(appId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var result = new SteamAssetUrlsDto
        {
            LogoUrl = Candidate(assets?.LogoUrl),
            HeroUrl = Candidate(assets?.HeroUrl),
            CoverUrl = Candidate(assets?.CoverUrl)
        };
        if (assets?.HeroOptions is [var storeHero, var panorama] &&
            PublicArtworkUrl.Valid(storeHero.Url) && PublicArtworkUrl.Valid(panorama.Url))
        {
            result.HeroOptions = [storeHero, panorama];
        }
        if (result.LogoUrl is null)
        {
            result.LogoUrl = Candidate(await store.GetCommunityIconUrlAsync(appId, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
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
}
