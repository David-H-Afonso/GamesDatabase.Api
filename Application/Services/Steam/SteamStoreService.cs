using GamesDatabase.Api.Application.Interfaces;
using System.Text.Json;
using System.Text.RegularExpressions;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Infrastructure.Persistence;
using GamesDatabase.Api.Contracts.Steam;
using GamesDatabase.Api.Application.Mapping;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GamesDatabase.Api.Application.Services.Steam;

public class SteamStoreService : ISteamStoreService
{
    private readonly HttpClient _httpClient;
    private readonly SteamSettings _settings;
    private readonly GamesDbContext _context;
    private readonly ILogger<SteamStoreService> _logger;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    // Steam serves community/library icons from two different CDN path patterns.
    // Old format:  .../steamcommunity/public/images/apps/{appId}/{hash}.jpg
    // New format:  .../community_assets/images/apps/{appId}/{hash}.jpg  (Akamai CDN, ~2025)
    private static readonly Regex CommunityIconUrlRegex = new(
        @"https?://[^""'\s<>]+/(?:steamcommunity/public/images|community_assets/images)/apps/(?<appId>\d+)/(?<hash>[a-f0-9]{32,64})\.jpg",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public SteamStoreService(IHttpClientFactory httpClientFactory, IOptions<SteamSettings> settings, GamesDbContext context, ILogger<SteamStoreService> logger)
    {
        _httpClient = httpClientFactory.CreateClient();
        _settings = settings.Value;
        _context = context;
        _logger = logger;
    }

    public async Task<SteamAppDetailsDto?> GetOrCacheAppDetailsAsync(int appId)
    {
        var cached = await _context.SteamAppCaches.FindAsync(appId);
        var ttl = TimeSpan.FromDays(_settings.AppCacheTtlDays);

        if (cached != null && DateTime.UtcNow - cached.LastFetched < ttl)
        {
            return MapToDto(cached);
        }

        var fresh = await FetchFromStoreAsync(appId);
        if (fresh == null) return cached != null ? MapToDto(cached) : null;

        if (cached == null)
        {
            _context.SteamAppCaches.Add(fresh);
        }
        else
        {
            cached.Name = fresh.Name;
            cached.Developer = fresh.Developer;
            cached.Publisher = fresh.Publisher;
            cached.GenresJson = fresh.GenresJson;
            cached.CategoriesJson = fresh.CategoriesJson;
            cached.ReleaseDate = fresh.ReleaseDate;
            cached.MetacriticScore = fresh.MetacriticScore;
            cached.HeaderImageUrl = fresh.HeaderImageUrl;
            cached.BackgroundImageUrl = fresh.BackgroundImageUrl;
            cached.Price = fresh.Price;
            cached.IsFree = fresh.IsFree;
            cached.LastFetched = fresh.LastFetched;
        }

        await _context.SaveChangesAsync();
        return MapToDto(fresh);
    }

    /// <summary>Fresh public metadata without reading or writing the persistent app cache.</summary>
    public async Task<SteamAppDetailsDto?> GetAppDetailsAsync(int appId, CancellationToken cancellationToken = default)
    {
        var details = await FetchFromStoreAsync(appId, cancellationToken);
        return details is null ? null : MapToDto(details);
    }

    public async Task<SteamStoreAppData?> GetAppDetailsForCountryAsync(int appId, string country, CancellationToken cancellationToken = default)
    {
        if (appId <= 0 || !Regex.IsMatch(country, "^[A-Z]{2}$", RegexOptions.CultureInvariant))
            return null;

        var url = $"{_settings.StoreApiBaseUrl}/api/appdetails?appids={appId}&cc={Uri.EscapeDataString(country)}&l=english";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await _httpClient.GetAsync(url, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                {
                    var retryAfter = response.Headers.RetryAfter?.Delta is { } delay
                        ? (int)Math.Ceiling(delay.TotalSeconds)
                        : response.Headers.RetryAfter?.Date is { } retryDate
                            ? (int)Math.Ceiling((retryDate - DateTimeOffset.UtcNow).TotalSeconds)
                            : (int?)null;
                    throw new SteamStoreTransientException(retryAfter, (int)response.StatusCode);
                }
                return null;
            }
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            if (!doc.RootElement.TryGetProperty(appId.ToString(), out var appElement)) return null;
            var wrapper = JsonSerializer.Deserialize<SteamStoreAppDetailsWrapper>(appElement.GetRawText(), _jsonOptions);
            return wrapper?.Success == true ? wrapper.Data : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new SteamStoreTransientException(null, 0); }
        catch (SteamStoreTransientException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning("Steam price lookup failed for AppID {AppId} in {Country}: {FailureType}", appId, country, ex.GetType().Name);
            return null;
        }
    }

    private async Task<SteamAppCache?> FetchFromStoreAsync(int appId, CancellationToken cancellationToken = default)
    {
        var url = $"{_settings.StoreApiBaseUrl}/api/appdetails?appids={appId}&l=english";

        try
        {
            using var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty(appId.ToString(), out var appElement)) return null;

            var wrapper = JsonSerializer.Deserialize<SteamStoreAppDetailsWrapper>(appElement.GetRawText(), _jsonOptions);
            if (wrapper?.Success != true || wrapper.Data == null) return null;

            var data = wrapper.Data;

            return new SteamAppCache
            {
                AppId = appId,
                Name = data.Name,
                IsFree = data.IsFree,
                Developer = data.Developers?.FirstOrDefault(),
                Publisher = data.Publishers?.FirstOrDefault(),
                GenresJson = data.Genres != null ? JsonSerializer.Serialize(data.Genres.Select(g => g.Description)) : null,
                CategoriesJson = data.Categories != null ? JsonSerializer.Serialize(data.Categories.Select(c => c.Description)) : null,
                ReleaseDate = GameDateNormalizer.NormalizeSteamReleaseDate(data.ReleaseDate?.Date),
                MetacriticScore = data.Metacritic?.Score,
                HeaderImageUrl = data.HeaderImage,
                BackgroundImageUrl = data.Background,
                Price = data.IsFree ? "Free" : data.PriceOverview?.FinalFormatted,
                LastFetched = DateTime.UtcNow
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching store details for AppID {AppId}", appId);
            return null;
        }
    }

    private static SteamAppDetailsDto MapToDto(SteamAppCache cache) => new()
    {
        AppId = cache.AppId,
        Name = cache.Name,
        IsFree = cache.IsFree,
        Developer = cache.Developer,
        Publisher = cache.Publisher,
        GenresJson = cache.GenresJson,
        CategoriesJson = cache.CategoriesJson,
        ReleaseDate = GameDateNormalizer.NormalizeSteamReleaseDate(cache.ReleaseDate),
        MetacriticScore = cache.MetacriticScore,
        HeaderImageUrl = cache.HeaderImageUrl,
        BackgroundImageUrl = cache.BackgroundImageUrl,
        Price = cache.Price
    };

    /// <summary>The store's old "appreviews" address redirects to its home page. Null when the game has no reviews.</summary>
    public async Task<SteamReviewSummaryDto?> GetReviewSummaryAsync(int appId, CancellationToken cancellationToken = default)
    {
        var requestJson = JsonSerializer.Serialize(new
        {
            ids = new[] { new { appid = appId } },
            context = new { language = "english", country_code = "ES" },
            data_request = new { include_reviews = true }
        });
        using var response = await _httpClient.GetAsync($"https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json={Uri.EscapeDataString(requestJson)}", cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (!document.RootElement.TryGetProperty("response", out var body)
            || !body.TryGetProperty("store_items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0
            || !items[0].TryGetProperty("reviews", out var reviews)
            || !reviews.TryGetProperty("summary_filtered", out var summary)
            || !summary.TryGetProperty("review_count", out var count) || !count.TryGetInt32(out var total)
            || !summary.TryGetProperty("percent_positive", out var share) || !share.TryGetInt32(out var percent)
            || total < 0 || percent is < 0 or > 100) return null;
        return new() { ReviewCount = total, PercentPositive = percent };
    }

    public async Task<List<SteamStoreSearchItemDto>> SearchStoreAsync(string query)
    {
        var encodedQuery = Uri.EscapeDataString(query);
        var url = $"https://store.steampowered.com/api/storesearch/?term={encodedQuery}&l=english&cc=US";
        try
        {
            var response = await _httpClient.GetAsync(url);
            if (!response.IsSuccessStatusCode) return [];

            var json = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<SteamStoreSearchResponse>(json, _jsonOptions);
            if (result?.Items == null) return [];

            var items = new List<SteamStoreSearchItemDto>();
            foreach (var item in result.Items)
            {
                var assets = await GetAssetUrlsAsync(item.Id);
                items.Add(new SteamStoreSearchItemDto
                {
                    AppId = item.Id,
                    Name = item.Name,
                    HeroUrl = assets?.HeroUrl,
                    CoverUrl = assets?.CoverUrl,
                    LogoUrl = assets?.LogoUrl ?? item.TinyImage,
                    Price = item.Price?.FinalFormatted,
                    DiscountPercent = item.Price?.DiscountPercent > 0 ? item.Price.DiscountPercent : null,
                    OriginalPrice = item.Price?.DiscountPercent > 0 ? item.Price.InitialFormatted : null,
                    Metascore = ParseMetascore(item.Metascore)
                });
            }

            return items;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error searching Steam Store for '{Query}'", query);
            return [];
        }
    }

    private static int? ParseMetascore(JsonElement? metascore)
    {
        if (metascore is not { } value) return null;
        var score = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number) => number,
            _ => 0
        };
        return score > 0 ? score : null;
    }

    public async Task<string?> GetCommunityIconUrlAsync(int appId, CancellationToken cancellationToken = default)
    {
        var url = $"https://store.steampowered.com/app/{appId}/?l=english";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Cookie", "birthtime=568022401; lastagecheckage=1-0-1988; wants_mature_content=1");
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;

            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            var appIconIndex = html.IndexOf("apphub_AppIcon", StringComparison.OrdinalIgnoreCase);
            if (appIconIndex >= 0)
            {
                var iconHtml = html.Substring(appIconIndex, Math.Min(1200, html.Length - appIconIndex));
                var appIconUrl = FindCommunityIconUrl(iconHtml, appId);
                if (appIconUrl != null) return appIconUrl;
            }

            return FindCommunityIconUrl(html, appId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error fetching Steam community icon for AppID {AppId}", appId);
            return null;
        }
    }

    public async Task<SteamAssetUrlsDto?> GetAssetUrlsAsync(int appId, CancellationToken cancellationToken = default)
    {
        var requestJson = JsonSerializer.Serialize(new
        {
            ids = new[] { new { appid = appId } },
            context = new { language = 0, country_code = "ES" },
            data_request = new { include_assets = true }
        });
        var url = $"https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json={Uri.EscapeDataString(requestJson)}";

        try
        {
            using var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (!document.RootElement.TryGetProperty("response", out var responseElement)
                || !responseElement.TryGetProperty("store_items", out var storeItems)
                || storeItems.ValueKind != JsonValueKind.Array
                || storeItems.GetArrayLength() == 0)
            {
                return null;
            }

            var item = storeItems[0];
            if (!item.TryGetProperty("assets", out var assets)
                || !assets.TryGetProperty("asset_url_format", out var formatElement))
            {
                return null;
            }

            var format = formatElement.GetString();
            if (string.IsNullOrWhiteSpace(format)) return null;

            string? BuildAsset(string property) => assets.TryGetProperty(property, out var element) && element.ValueKind == JsonValueKind.String
                ? BuildAssetUrl(format, element.GetString())
                : null;

            // During an event the store swaps its images for posters ("DLC out now"). They are the last choice.
            string? poster = null;
            string? BuildStoreAsset(string property)
            {
                var url = BuildAsset(property);
                if (url?.Contains("_alt_assets", StringComparison.OrdinalIgnoreCase) != true) return url;
                poster ??= url;
                return null;
            }

            var largeHeader = BuildStoreAsset("header_2x");
            var largeCapsule = BuildStoreAsset("main_capsule_2x");
            var capsule = BuildStoreAsset("main_capsule");
            var header = BuildStoreAsset("header");
            var panorama = BuildAsset("library_hero");
            var largePanorama = BuildAsset("library_hero_2x");
            var storeOption = largeHeader ?? largeCapsule ?? capsule ?? header;
            var original = storeOption is null && poster is not null ? await OriginalCapsuleAsync(appId, cancellationToken) : null;
            storeOption ??= original ?? poster;
            var panoramaOption = largePanorama ?? panorama;
            var communityIcon = assets.TryGetProperty("community_icon", out var iconElement) ? iconElement.GetString() : null;
            return new SteamAssetUrlsDto
            {
                // Prefer a high-resolution store image. The standard panorama is
                // the default fallback, while the editor can explicitly choose 2x.
                HeroUrl = largeHeader ?? largeCapsule ?? original ?? panorama ?? largePanorama ?? capsule ?? header ?? storeOption,
                HeroOptions = storeOption is not null && panoramaOption is not null && storeOption != panoramaOption
                    ? [new("store", storeOption), new("panorama", panoramaOption)] : null,
                CoverUrl = BuildAsset("library_capsule_2x") ?? BuildAsset("library_capsule"),
                LogoUrl = string.IsNullOrWhiteSpace(communityIcon)
                    ? null
                    : $"https://shared.akamai.steamstatic.com/community_assets/images/apps/{appId}/{communityIcon}.jpg",
                LogoOptions = string.IsNullOrWhiteSpace(communityIcon)
                    ? null
                    : [new("community-icon", $"https://shared.akamai.steamstatic.com/community_assets/images/apps/{appId}/{communityIcon}.jpg")]
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error fetching Steam library assets for AppID {AppId}", appId);
            return null;
        }
    }

    /// <summary>Steam keeps the usual capsule at its fixed address during an event. The header there can be an older poster.</summary>
    private async Task<string?> OriginalCapsuleAsync(int appId, CancellationToken cancellationToken)
    {
        var url = $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/capsule_616x353.jpg";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            return response.IsSuccessStatusCode ? url : null;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested) { return null; }
    }

    public async Task<string?> GetLibraryCoverUrlAsync(int appId)
    {
        return (await GetAssetUrlsAsync(appId))?.CoverUrl;
    }

    private static string? BuildAssetUrl(string format, string? assetPath)
    {
        if (string.IsNullOrWhiteSpace(assetPath)) return null;
        return $"https://shared.akamai.steamstatic.com/store_item_assets/{format.Replace("${FILENAME}", assetPath, StringComparison.Ordinal)}";
    }

    private static string? FindCommunityIconUrl(string html, int appId)
    {
        var matches = CommunityIconUrlRegex.Matches(html);

        foreach (Match match in matches)
        {
            if (!match.Success) continue;
            if (!int.TryParse(match.Groups["appId"].Value, out var matchedAppId)) continue;
            if (matchedAppId != appId) continue;

            return match.Value.Replace("&amp;", "&");
        }

        return null;
    }
}
