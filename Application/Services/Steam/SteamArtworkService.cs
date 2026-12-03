using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Contracts.Steam;

namespace GamesDatabase.Api.Application.Services.Steam;

/// <summary>Resolves candidates, never clears/saves a game or starts a player-data sync.</summary>
public sealed class SteamArtworkService(ISteamStoreService store, IGameArtworkProvider? artwork = null) : ISteamArtworkService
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
        if (artwork is not null && preferredRole is "logo" or "cover")
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                details ??= await store.GetAppDetailsAsync(appId, deadline.Token);
                if (details is not null && !string.IsNullOrWhiteSpace(details.Name))
                {
                    var edition = new PublicGameMetadata
                    {
                        Identity = new GameMetadataIdentityDto { Source = "steam", Name = details.Name, SteamAppId = appId,
                            ReleaseYear = MetadataEditionMatching.Year(details.ReleaseDate), Platforms = ["PC"], Url = $"https://store.steampowered.com/app/{appId}/" }
                    };
                    var original = preferredRole == "logo" ? result.LogoUrl : result.CoverUrl;
                    if (original is not null) edition.Fields[preferredRole] = original;
                    var lookup = await artwork.LookupAsync([edition], [preferredRole], deadline.Token);
                    var selected = lookup.Sources.Select(source => source.Fields.GetValueOrDefault(preferredRole)).OfType<string>().FirstOrDefault();
                    if (PublicArtworkUrl.Valid(selected))
                    {
                        if (preferredRole == "logo") result.LogoUrl = selected;
                        else result.CoverUrl = selected;
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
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
