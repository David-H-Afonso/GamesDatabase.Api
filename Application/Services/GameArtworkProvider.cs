using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Contracts;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace GamesDatabase.Api.Application.Services;

/// <summary>Verified, role-specific public artwork. No credentials in URLs or browser responses.</summary>
public sealed partial class GameArtworkProvider(IHttpClientFactory clients, IMemoryCache cache, TimeProvider clock, IOptions<GameArtworkSettings> settings) : IGameArtworkProvider
{
    private readonly HttpClient client = clients.CreateClient("game-artwork");
    private static readonly string[] Roles = ["logo", "hero", "cover"];
    private static readonly SemaphoreSlim DecodeSlots = new(2, 2);
    private static readonly SemaphoreSlim ReviewDecodeSlots = new(6, 6);

    private sealed class ArtworkSearch(bool refresh, CancellationToken callerToken)
    {
        public GameArtworkLookup Result { get; } = new();
        public bool Refresh { get; } = refresh;
        public CancellationToken CallerToken { get; } = callerToken;
        public ConcurrentDictionary<(string Role, string Url), ArtworkQuality?> Measured { get; } = new();
        public Dictionary<string, ArtworkQuality> References { get; } = new(StringComparer.Ordinal);
    }

    private static string? Text(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private async Task<byte[]?> ReadAsync(string url, int limit, string kind, CancellationToken token, string? apiKey = null, bool allowIcon = false)
    {
        var uri = new Uri(url);
        var allowed = kind == "image" ? PublicArtworkUrl.Valid(url)
            : uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
                && (uri.Host == "www.steamgriddb.com" && uri.AbsolutePath.StartsWith("/api/v2/", StringComparison.Ordinal)
                    || uri.Host == "gamesdb.launchbox-app.com" && uri.AbsolutePath.StartsWith("/games/", StringComparison.Ordinal)
                    || uri.Host == "commons.wikimedia.org" && uri.AbsolutePath == "/w/api.php"
                    || NintendoPage(url));
        if (!allowed || apiKey is not null && uri.Host != "www.steamgriddb.com") throw new InvalidOperationException("Untrusted artwork destination.");
        var cooldown = "artwork-cooldown:" + uri.Host;
        if (cache.TryGetValue<DateTimeOffset>(cooldown, out var until) && until > clock.GetUtcNow())
            throw new MetadataSourceUnavailableException(uri.Host, (int)Math.Ceiling((until - clock.GetUtcNow()).TotalSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd(kind == "json" ? "application/json" : kind == "html" ? "text/html" : "image/png,image/jpeg,image/webp");
        if (allowIcon) request.Headers.Accept.ParseAdd("image/vnd.microsoft.icon,image/x-icon");
        if (apiKey is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if ((int)response.StatusCode is 429 or >= 500 || response.StatusCode == HttpStatusCode.Forbidden && kind != "image")
        {
            var delay = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date is { } date ? date - clock.GetUtcNow() : TimeSpan.FromMinutes(1));
            delay = TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 1, 3600));
            cache.Set(cooldown, clock.GetUtcNow() + delay, delay);
            throw new MetadataSourceUnavailableException(uri.Host, (int)Math.Ceiling(delay.TotalSeconds));
        }
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        var type = response.Content.Headers.ContentType?.MediaType;
        if (!response.IsSuccessStatusCode || response.RequestMessage?.RequestUri is { } actual && actual != uri
            || response.Content.Headers.ContentLength > limit || (kind switch { "json" => type != "application/json", "html" => type is not ("text/html" or "application/xhtml+xml"), _ => type is not ("image/png" or "image/jpeg" or "image/webp") && !(allowIcon && type is "image/vnd.microsoft.icon" or "image/x-icon" or "application/octet-stream") }))
            throw new MetadataSourceUnavailableException(uri.Host);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream(); var block = new byte[8192]; int count;
        while ((count = await stream.ReadAsync(block, token)) > 0)
        {
            if (buffer.Length + count > limit) throw new MetadataSourceUnavailableException(uri.Host);
            buffer.Write(block, 0, count);
        }
        return buffer.ToArray();
    }

    private async Task<string?> HtmlAsync(string url, CancellationToken token, bool refresh)
    {
        var key = "artwork-html-v1:" + url;
        if (!refresh && cache.TryGetValue<byte[]>(key, out var cached) && cached is not null) return await UnpackAsync(cached);
        var bytes = await ReadAsync(url, 1_500_000, "html", token);
        if (bytes is null) return null;
        // Catalog pages are large and a batch reads two per game: keep them compressed and briefly.
        cache.Set(key, await PackAsync(bytes), TimeSpan.FromMinutes(30));
        return Encoding.UTF8.GetString(bytes);
    }

    private static async Task<byte[]> PackAsync(byte[] bytes)
    {
        using var packed = new MemoryStream();
        await using (var gzip = new GZipStream(packed, CompressionLevel.Fastest)) await gzip.WriteAsync(bytes);
        return packed.ToArray();
    }

    private static async Task<string> UnpackAsync(byte[] bytes)
    {
        await using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private async Task<JsonDocument?> JsonAsync(string url, CancellationToken token, bool refresh, string? key = null)
    {
        // The key is a request header: it is never part of the address, the cache key or the cached body.
        var cacheKey = "artwork-json-v1:" + url;
        if (!refresh && cache.TryGetValue<byte[]>(cacheKey, out var cached) && cached is not null) return JsonDocument.Parse(await UnpackAsync(cached));
        var bytes = await ReadAsync(url, 1_000_000, "json", token, key);
        if (bytes is null) return null;
        var data = JsonDocument.Parse(bytes);
        if (data.RootElement.ValueKind == JsonValueKind.Object)
        {
            cache.Set(cacheKey, await PackAsync(bytes), TimeSpan.FromMinutes(30));
            return data;
        }
        data.Dispose(); throw new JsonException("Invalid artwork source response.");
    }

    private async Task<ArtworkQuality?> MeasureAsync(string url, string role, ArtworkSearch search, CancellationToken token, bool review = false, bool manualIcon = false)
    {
        if (!PublicArtworkUrl.Valid(url)) return null;
        var imageKey = (role, url);
        if (search.Measured.TryGetValue(imageKey, out var measured)) return measured;
        var measurementRole = manualIcon ? "icon" : role;
        var key = "artwork-quality-v1:" + measurementRole + ":" + url;
        if (!search.Refresh && cache.TryGetValue<ArtworkQuality?>(key, out measured))
            return search.Measured[imageKey] = measured;
        try
        {
            var slots = review ? ReviewDecodeSlots : DecodeSlots;
            await slots.WaitAsync(token);
            try
            {
                var bytes = await ReadAsync(url, 8_000_000, "image", token, allowIcon: manualIcon);
                ArtworkQuality? quality = null;
                if (bytes is not null && VerifiedImageContent.TryReadRaster(bytes, out var image, 20_000_000,
                        bitmap => quality = ArtworkQuality.Measure(measurementRole, bitmap))
                    && image!.MediaType is not ("image/png" or "image/jpeg" or "image/webp") && !(manualIcon && image.MediaType == "image/x-icon"))
                    quality = null;
                token.ThrowIfCancellationRequested();
                cache.Set(key, quality, quality is null ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(24));
                return search.Measured[imageKey] = quality;
            }
            finally { slots.Release(); }
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !search.CallerToken.IsCancellationRequested)
        {
            Failed(search.Result, error);
            return search.Measured[imageKey] = null;
        }
    }

    private static void Failed(GameArtworkLookup result, Exception error)
    {
        lock (result)
        {
            result.Unavailable = true;
            if (error is MetadataSourceUnavailableException { RetryAfterSeconds: { } delay }) result.RetryAfterSeconds = Math.Max(result.RetryAfterSeconds ?? 0, delay);
        }
    }

    private async Task<string?> BestImageAsync(IEnumerable<string> urls, string role, ArtworkSearch search, CancellationToken token, bool ranked = false)
    {
        string? bestUrl = null;
        ArtworkQuality? best = null;
        search.References.TryGetValue(role, out var reference);
        var candidates = urls.Distinct(StringComparer.Ordinal).Take(5).ToList();
        // A hero, or a list already in order, takes the first valid image; the rest compare every candidate, so read those together.
        ranked |= role == "hero";
        if (!ranked && candidates.Count > 1) await Task.WhenAll(candidates.Select(url => MeasureAsync(url, role, search, token)));
        foreach (var url in candidates)
        {
            if (token.IsCancellationRequested) break;
            var quality = await MeasureAsync(url, role, search, token);
            if (quality is null || best is not null && !quality.BetterThan(best)) continue;
            if (reference is not null && (!quality.BetterThan(reference) || role == "cover" && !quality.MatchesCover(reference))) continue;
            bestUrl = url;
            best = quality;
            if (ranked) break;
        }
        return bestUrl;
    }

    public async Task<GameArtworkLookup> LookupAsync(IReadOnlyList<PublicGameMetadata> editionSources, IReadOnlyCollection<string> fields, CancellationToken cancellationToken, bool forceRefresh = false, int? selectedLaunchBoxId = null, int? selectedSteamGridDbId = null, string? selectedProvider = null, bool includeArtworkOptions = false, IReadOnlySet<string>? selectedProviders = null, bool includeWordmarks = false)
    {
        if (selectedProvider == "all")
        {
            var catalogs = await Task.WhenAll(new[] { "steamgriddb", "launchbox", "official" }
                .Where(provider => selectedProviders is null || selectedProviders.Contains(provider))
                .Select(provider => LookupAsync(editionSources, fields, cancellationToken, forceRefresh,
                    selectedLaunchBoxId: provider == "launchbox" ? selectedLaunchBoxId : null,
                    selectedSteamGridDbId: provider == "steamgriddb" ? selectedSteamGridDbId : null,
                    selectedProvider: provider, includeArtworkOptions: provider == "steamgriddb", includeWordmarks: includeWordmarks)));
            return new GameArtworkLookup
            {
                Sources = catalogs.SelectMany(catalog => catalog.Sources).ToList(),
                Matches = catalogs.SelectMany(catalog => catalog.Matches).ToList(),
                ArtworkOptions = catalogs.SelectMany(catalog => catalog.ArtworkOptions).ToDictionary(),
                Unavailable = catalogs.Any(catalog => catalog.Unavailable),
                RetryAfterSeconds = catalogs.Max(catalog => catalog.RetryAfterSeconds),
            };
        }
        var search = new ArtworkSearch(forceRefresh, cancellationToken);
        var result = search.Result;
        var requested = fields.Where(Roles.Contains).ToHashSet(StringComparer.Ordinal);
        if (editionSources.Count == 0 || requested.Count == 0 || selectedProvider is not (null or "steamgriddb" or "launchbox" or "official")) return result;
        var identity = editionSources[0].Identity;
        var edition = new GameMetadataIdentityDto
        {
            Name = identity.Name,
            SteamAppId = identity.SteamAppId,
            ReleaseYear = editionSources.Select(source => source.Identity.ReleaseYear).FirstOrDefault(year => year.HasValue),
            Platforms = editionSources.Select(source => source.Identity.Platforms).FirstOrDefault(platforms => platforms.Count > 0) ?? []
        };
        var remaining = requested.ToHashSet(StringComparer.Ordinal);
        var available = requested.Where(role => editionSources.Any(source => source.Fields.GetValueOrDefault(role) is string url && PublicArtworkUrl.Valid(url))).ToHashSet(StringComparer.Ordinal);
        var steam = editionSources.FirstOrDefault(source => source.Identity.Source == "steam");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(includeArtworkOptions ? 14 : 8));
        var token = deadline.Token;
        if (selectedProvider is null && requested.Contains("cover") && steam?.Fields.GetValueOrDefault("cover") is string steamCover && PublicArtworkUrl.Valid(steamCover))
        {
            var reference = await MeasureAsync(steamCover, "cover", search, token);
            if (reference is not null) search.References["cover"] = reference;
            else remaining.Remove("cover"); // Keep the published cover when we cannot verify an upgrade.
        }
        if (selectedProvider is null && requested.Contains("logo") && steam?.Fields.GetValueOrDefault("logo") is string steamLogo
            && PublicArtworkUrl.Valid(steamLogo) && !PublicArtworkUrl.IsSteamCommunityIcon(steamLogo)
            && await MeasureAsync(steamLogo, "logo", search, token) is { } referenceLogo)
            search.References["logo"] = referenceLogo;

        var winners = new Dictionary<string, (GameMetadataIdentityDto Identity, string Url, ArtworkQuality Quality)>(StringComparer.Ordinal);
        var attempts = new List<(Task<PublicGameMetadata?> Lookup, bool ExplicitSelection)>();
        // Catalogs do not depend on each other. Read them together and merge them in their order of preference.
        void Attempt(Func<Task<PublicGameMetadata?>> lookup, bool explicitSelection = false)
        {
            if (remaining.Count > 0) attempts.Add((ReadCatalog(lookup), explicitSelection));
        }
        async Task<PublicGameMetadata?> ReadCatalog(Func<Task<PublicGameMetadata?>> lookup)
        {
            try { return token.IsCancellationRequested ? null : await lookup(); }
            catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                Failed(result, error);
                return null;
            }
        }
        void Merge(PublicGameMetadata? source, bool explicitSelection)
        {
            if (source is null) return;
            foreach (var (role, value) in source.Fields.Where(pair => remaining.Contains(pair.Key)))
            {
                if (value is not string url || search.Measured.GetValueOrDefault((role, url)) is not { } quality) continue;
                if (winners.TryGetValue(role, out var current) && !quality.BetterThan(current.Quality)) continue;
                winners[role] = (source.Identity, url, quality);
                if (role == "hero" || explicitSelection) remaining.Remove(role);
            }
        }
        // An explicit artwork identity is a choice, not a request to prefer a
        // similarly named result from another artwork catalog.
        var steamGridDbOnly = selectedProvider == "steamgriddb";
        var launchBoxOnly = selectedProvider == "launchbox";
        var officialOnly = selectedProvider == "official";
        if (!officialOnly && !launchBoxOnly && selectedLaunchBoxId is null)
            Attempt(() => SteamGridDbAsync(edition, remaining, search, token, selectedSteamGridDbId, includeArtworkOptions, includeWordmarks), selectedSteamGridDbId.HasValue);
        if ((selectedProvider is null || launchBoxOnly) && selectedSteamGridDbId is null)
            Attempt(() => LaunchBoxAsync(edition, remaining, search, selectedLaunchBoxId, token), selectedLaunchBoxId.HasValue);
        if (!steamGridDbOnly && !launchBoxOnly)
        {
            Attempt(() => NintendoAsync(editionSources, edition, remaining, search, token));
            foreach (var source in editionSources)
            {
                if (source.CommonsLogo is { } file && remaining.Contains("logo"))
                    Attempt(() => CommonsAsync(source, file, search, token));
                if (source.ArtworkCandidates.Count == 0) continue;
                Attempt(async () =>
                {
                    var verified = new PublicGameMetadata { Identity = source.Identity };
                    foreach (var (role, url) in source.ArtworkCandidates.Where(pair => remaining.Contains(pair.Key)))
                        if (await BestImageAsync([url], role, search, token) is { } best) verified.Fields[role] = best;
                    return verified;
                });
            }
        }
        await Task.WhenAll(attempts.Select(attempt => attempt.Lookup));
        foreach (var (lookup, explicitSelection) in attempts) Merge(await lookup, explicitSelection);
        foreach (var group in winners.GroupBy(pair => pair.Value.Identity))
        {
            var source = new PublicGameMetadata { Identity = group.Key, Fields = group.ToDictionary(pair => pair.Key, pair => (object)pair.Value.Url) };
            foreach (var (role, _) in group)
                if (result.ArtworkOptions.TryGetValue(role, out var options)) source.ArtworkOptions[role] = options;
            result.Sources.Add(source);
        }
        result.Unavailable = (result.Unavailable || token.IsCancellationRequested) && requested.Any(role => !available.Contains(role) && !winners.ContainsKey(role));
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private async Task<PublicGameMetadata?> CommonsAsync(PublicGameMetadata source, string file, ArtworkSearch search, CancellationToken token)
    {
        using var data = await JsonAsync("https://commons.wikimedia.org/w/api.php?action=query&format=json&prop=imageinfo&iiprop=url&iiurlwidth=1000&titles=" + Uri.EscapeDataString("File:" + file), token, search.Refresh);
        if (data is null || !data.RootElement.TryGetProperty("query", out var query) || query.ValueKind != JsonValueKind.Object || !query.TryGetProperty("pages", out var pages) || pages.ValueKind != JsonValueKind.Object) return null;
        foreach (var page in pages.EnumerateObject())
        {
            if (page.Value.ValueKind != JsonValueKind.Object || !page.Value.TryGetProperty("imageinfo", out var infos) || infos.ValueKind != JsonValueKind.Array) continue;
            foreach (var info in infos.EnumerateArray().Take(1))
            {
                var urls = new[] { Text(info, "url"), Text(info, "thumburl") }.OfType<string>();
                if (await BestImageAsync(urls, "logo", search, token) is { } best)
                    return new() { Identity = source.Identity, Fields = new() { ["logo"] = best } };
            }
        }
        return null;
    }
}
