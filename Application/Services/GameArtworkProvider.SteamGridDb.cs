using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Contracts;

namespace GamesDatabase.Api.Application.Services;

public sealed partial class GameArtworkProvider
{
    private const int ManualArtworkLimit = 20;

    private async Task<PublicGameMetadata?> SteamGridDbAsync(GameMetadataIdentityDto edition, HashSet<string> roles, ArtworkSearch search, CancellationToken token, int? selectedId = null, bool includeArtworkOptions = false, bool includeWordmarks = false)
    {
        var key = settings.Value.SteamGridDbApiKey;
        // The documented API requires an owner's key. Never scrape a session key
        // from their website or ship a shared credential to the frontend.
        if (key is null || !Regex.IsMatch(key, "^[A-Za-z0-9_-]{16,128}$")) return null;
        const string origin = "https://www.steamgriddb.com/api/v2";
        var path = edition.SteamAppId.HasValue ? "/games/steam/" + edition.SteamAppId.Value.ToString(CultureInfo.InvariantCulture) : "/search/autocomplete/" + Uri.EscapeDataString(edition.Name);
        using var response = await JsonAsync(origin + path, token, search.Refresh, key);
        if (response is null || response.RootElement.ValueKind != JsonValueKind.Object || !response.RootElement.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True || !response.RootElement.TryGetProperty("data", out var data)) throw new JsonException("Invalid SteamGridDB search response.");
        var rows = data.ValueKind == JsonValueKind.Array ? data.EnumerateArray().Take(15).ToList() : data.ValueKind == JsonValueKind.Object ? [data] : [];
        var candidates = new List<(int Id, GameMetadataIdentityDto Identity)>();
        foreach (var row in rows)
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out var number) || number <= 0 || Text(row, "name") is not { Length: > 0 and <= 250 } name) continue;
            int? year = null;
            if (row.TryGetProperty("release_date", out var released) && released.ValueKind == JsonValueKind.Number && released.TryGetInt64(out var seconds) && seconds is >= -631152000 and <= 7289654400) year = DateTimeOffset.FromUnixTimeSeconds(seconds).Year;
            if (!edition.SteamAppId.HasValue && (edition.ReleaseYear.HasValue && year != edition.ReleaseYear || !MetadataEditionMatching.SameTitle(name, edition.Name))) continue;
            candidates.Add((number, new() { Source = "steamgriddb", Name = name, SteamGridDbId = number, Url = "https://www.steamgriddb.com/game/" + number.ToString(CultureInfo.InvariantCulture), ReleaseYear = year }));
        }
        candidates = candidates.DistinctBy(candidate => candidate.Id).Take(10).ToList();
        if (!edition.SteamAppId.HasValue)
            lock (search.Result) search.Result.Matches.AddRange(candidates.Select(candidate => candidate.Identity));
        var selected = selectedId.HasValue
            ? candidates.SingleOrDefault(candidate => candidate.Id == selectedId.Value)
            : edition.SteamAppId.HasValue || candidates.Count == 1 ? candidates.FirstOrDefault() : default;
        if (selected.Identity is null) return null;
        var result = new PublicGameMetadata { Identity = selected.Identity };
        var resources = new[] { (Role: "logo", Resource: "icons"), (Role: "hero", Resource: "heroes"), (Role: "cover", Resource: "grids") }
            .Where(item => roles.Contains(item.Role)).ToList();
        if (includeArtworkOptions && includeWordmarks && roles.Contains("logo")) resources.Add(("logo", "logos"));

        async Task<(string Role, List<GameArtworkAsset> Options, string? Best)> ReadAssets(string role, string resource)
        {
            var manualIcon = includeArtworkOptions && resource == "icons";
            var wordmark = resource == "logos";
            const int limit = 50;
            var filters = $"?types=static&nsfw=false&humor=false&epilepsy=false&limit={limit}"
                // Wide and square grids would use up the list without being covers.
                + (resource == "grids" ? "&dimensions=600x900,342x482,660x930" : "");
            try
            {
                using var assets = await JsonAsync(origin + "/" + resource + "/game/" + selected.Id.ToString(CultureInfo.InvariantCulture) + filters, token, search.Refresh, key);
                if (assets is null || assets.RootElement.ValueKind != JsonValueKind.Object || !assets.RootElement.TryGetProperty("success", out var ok) || ok.ValueKind != JsonValueKind.True || !assets.RootElement.TryGetProperty("data", out var items) || items.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid SteamGridDB artwork response.");
                var assetCandidates = items.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.Object)
                    .Where(asset => !new[] { "nsfw", "humor", "epilepsy" }.Any(flag => asset.TryGetProperty(flag, out var value) && value.ValueKind == JsonValueKind.True))
                    .Select((asset, position) => (Url: Text(asset, "url"), Id: Number(asset, "id"),
                        Rank: CommunityRank(asset, role, wordmark, position),
                        HasSize: Number(asset, "width") > 0 && Number(asset, "height") > 0,
                        Published: ArtworkQuality.Published(manualIcon ? "icon" : role, Number(asset, "width"), Number(asset, "height"))))
                    .Where(candidate => (!includeArtworkOptions || candidate.Id > 0) && candidate.Url is { } url
                        && SteamGridDbAssetUrl(url, resource, manualIcon))
                    .DistinctBy(candidate => includeArtworkOptions ? candidate.Id.ToString(CultureInfo.InvariantCulture) : candidate.Url!)
                    .OrderByDescending(candidate => candidate.Rank)
                    .Take(limit).ToList();
                if (!includeArtworkOptions)
                    return (role, [], await BestImageAsync(assetCandidates.Select(candidate => candidate.Url!), role, search, token, ranked: true));

                var ranks = assetCandidates.ToDictionary(candidate => candidate.Id, candidate => candidate.Rank);
                var verified = new List<(int Id, string Url, ArtworkQuality Quality)>();
                // SteamGridDB publishes the size of every image. A person looks at these alternatives before saving one,
                // so downloading up to fifty originals only to sort them made the review wait for seconds.
                verified.AddRange(assetCandidates.Where(candidate => candidate.Published is not null).Select(candidate => (candidate.Id, candidate.Url!, candidate.Published!)));
                // The merge drops any image without a measure, and with it the whole source: the published size is that measure.
                foreach (var (_, url, quality) in verified) search.Measured[(role, url)] = quality;
                foreach (var batch in assetCandidates.Where(candidate => !candidate.HasSize).Chunk(6))
                {
                    if (token.IsCancellationRequested || verified.Count >= ManualArtworkLimit) break;
                    var measured = await Task.WhenAll(batch.Select(async candidate =>
                        (candidate.Id, Url: candidate.Url!, Quality: await MeasureAsync(candidate.Url!, role, search, token, review: true, manualIcon: manualIcon))));
                    verified.AddRange(measured.Where(candidate => candidate.Quality is not null)
                        .Select(candidate => (candidate.Id, candidate.Url, candidate.Quality!)));
                }
                var options = verified.OrderByDescending(candidate => ranks[candidate.Id])
                    .Take(ManualArtworkLimit).Select(candidate => new GameArtworkAsset
                    {
                        AssetId = (wordmark ? "wordmark-" : "") + candidate.Id.ToString(CultureInfo.InvariantCulture),
                        Value = candidate.Url,
                        Source = "steamgriddb",
                        Url = selected.Identity.Url,
                        SteamGridDbId = selected.Id,
                        Width = candidate.Quality.Width,
                        Height = candidate.Quality.Height
                    }).ToList();
                return (role, options, options.FirstOrDefault()?.Value);
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !search.CallerToken.IsCancellationRequested) { Failed(search.Result, error); }
            return (role, [], null);
        }

        var results = includeArtworkOptions
            ? await Task.WhenAll(resources.Select(item => ReadAssets(item.Role, item.Resource)))
            : null;
        foreach (var (role, options, best) in results ?? await ReadAutomatic())
        {
            if (best is null) continue;
            result.Fields.TryAdd(role, best);
            if (options.Count == 0) continue;
            if (!result.ArtworkOptions.TryGetValue(role, out var combined))
                search.Result.ArtworkOptions[role] = result.ArtworkOptions[role] = combined = [];
            combined.AddRange(options);
        }
        return result;

        async Task<(string Role, List<GameArtworkAsset> Options, string? Best)[]> ReadAutomatic()
        {
            var automatic = new List<(string, List<GameArtworkAsset>, string?)>();
            foreach (var (role, resource) in resources)
            {
                if (token.IsCancellationRequested) break;
                automatic.Add(await ReadAssets(role, resource));
            }
            return automatic.ToArray();
        }
    }

    /// <summary>
    /// Best first: usual art, then votes, then official art, then enough pixels for its place, then the catalog's own order.
    /// More pixels than needed never count: the largest image is often an enlarged or unrelated drawing.
    /// </summary>
    private static (bool Usual, int Votes, bool Official, bool Sharp, int Order) CommunityRank(JsonElement asset, string role, bool wordmark, int position)
    {
        int Signed(string key) => asset.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var number) ? number : 0;
        var styles = !asset.TryGetProperty("style", out var style) ? [] : style.ValueKind switch
        {
            JsonValueKind.String => [style.GetString()!],
            JsonValueKind.Array => style.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray(),
            _ => Array.Empty<string>()
        };
        var width = Number(asset, "width");
        var (least, enough) = role switch { "hero" => (1200, 1920), "cover" => (300, 600), _ when wordmark => (200, 400), _ => (96, 256) };
        // An icon rarely carries text, so its language says nothing.
        var foreign = (role != "logo" || wordmark) && Text(asset, "language") is { Length: > 0 } language && language is not ("en" or "es");
        var usual = (width == 0 || width >= least) && !foreign && !styles.Any(value => value is "blurred" or "material" or "no_logo" or "white" or "black");
        return (usual, asset.TryGetProperty("score", out _) ? Signed("score") : Signed("upvotes") - Signed("downvotes"), styles.Contains("official"), width >= enough, -position);
    }

    private static int Number(JsonElement value, string key) =>
        value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var number) && number > 0 ? number : 0;

    private static bool SteamGridDbAssetUrl(string url, string resource, bool allowIcon)
    {
        if (!PublicArtworkUrl.Valid(url)) return false;
        var uri = new Uri(url);
        return (uri.Host is "cdn.steamgriddb.com" or "cdn2.steamgriddb.com")
            && uri.AbsolutePath.StartsWith(resource == "heroes" ? "/hero/" : $"/{resource[..^1]}/", StringComparison.Ordinal)
            && (allowIcon || !uri.AbsolutePath.EndsWith(".ico", StringComparison.OrdinalIgnoreCase));
    }
}
