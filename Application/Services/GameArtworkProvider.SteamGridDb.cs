using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Contracts;

namespace GamesDatabase.Api.Application.Services;

public sealed partial class GameArtworkProvider
{
    private async Task<PublicGameMetadata?> SteamGridDbAsync(GameMetadataIdentityDto edition, HashSet<string> roles, ArtworkSearch search, CancellationToken token, int? selectedId = null, bool includeArtworkOptions = false)
    {
        var key = settings.Value.SteamGridDbApiKey;
        // The documented API requires an owner's key. Never scrape a session key
        // from their website or ship a shared credential to the frontend.
        if (key is null || !Regex.IsMatch(key, "^[A-Za-z0-9_-]{16,128}$")) return null;
        const string origin = "https://www.steamgriddb.com/api/v2";
        var path = edition.SteamAppId.HasValue ? "/games/steam/" + edition.SteamAppId.Value.ToString(CultureInfo.InvariantCulture) : "/search/autocomplete/" + Uri.EscapeDataString(edition.Name);
        using var response = await JsonAsync(origin + path, token, key);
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
            search.Result.Matches.AddRange(candidates.Select(candidate => candidate.Identity));
        var selected = selectedId.HasValue
            ? candidates.SingleOrDefault(candidate => candidate.Id == selectedId.Value)
            : edition.SteamAppId.HasValue || candidates.Count == 1 ? candidates.FirstOrDefault() : default;
        if (selected.Identity is null) return null;
        var result = new PublicGameMetadata { Identity = selected.Identity };
        foreach (var (role, resource) in new[] { ("logo", "icons"), ("hero", "heroes"), ("cover", "grids") }.Where(pair => roles.Contains(pair.Item1)))
        {
            if (token.IsCancellationRequested) break;
            var manualIcon = includeArtworkOptions && role == "logo";
            var limit = manualIcon ? 12 : 5;
            var filters = $"?types=static&nsfw=false&humor=false&epilepsy=false&limit={limit}";
            try
            {
                using var assets = await JsonAsync(origin + "/" + resource + "/game/" + selected.Id.ToString(CultureInfo.InvariantCulture) + filters, token, key);
                if (assets is null || assets.RootElement.ValueKind != JsonValueKind.Object || !assets.RootElement.TryGetProperty("success", out var ok) || ok.ValueKind != JsonValueKind.True || !assets.RootElement.TryGetProperty("data", out var items) || items.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid SteamGridDB artwork response.");
                var assetCandidates = items.EnumerateArray().Take(limit)
                    .Where(item => item.ValueKind == JsonValueKind.Object)
                    .Where(asset => !new[] { "nsfw", "humor", "epilepsy" }.Any(flag => asset.TryGetProperty(flag, out var value) && value.ValueKind == JsonValueKind.True))
                    .Select(asset => (Asset: asset, Url: Text(asset, "url"), Id: asset.TryGetProperty("id", out var assetId) && assetId.ValueKind == JsonValueKind.Number && assetId.TryGetInt32(out var id) && id > 0 ? id : 0))
                    .Where(candidate => (!includeArtworkOptions || candidate.Id > 0) && candidate.Url is { } url
                        && PublicArtworkUrl.Valid(url) && new Uri(url).Host is "cdn.steamgriddb.com" or "cdn2.steamgriddb.com")
                    .DistinctBy(candidate => includeArtworkOptions ? candidate.Id.ToString(CultureInfo.InvariantCulture) : candidate.Url!)
                    .ToList();
                if (includeArtworkOptions)
                {
                    var verified = new List<(int Id, string Url, ArtworkQuality Quality)>();
                    foreach (var candidate in assetCandidates)
                    {
                        if (token.IsCancellationRequested) break;
                        if (await MeasureAsync(candidate.Url!, role, search, token, manualIcon) is { } quality)
                            verified.Add((candidate.Id, candidate.Url!, quality));
                    }
                    var ordered = verified
                        .OrderByDescending(candidate => candidate.Quality.Transparent)
                        .ThenByDescending(candidate => candidate.Quality.VisiblePixels)
                        .ThenBy(candidate => candidate.Id)
                        .Take(manualIcon ? 8 : 5)
                        .ToList();
                    var options = ordered.Select(candidate => new GameArtworkAsset
                    {
                        AssetId = candidate.Id.ToString(CultureInfo.InvariantCulture),
                        Value = candidate.Url,
                        Source = "steamgriddb",
                        Url = selected.Identity.Url,
                        SteamGridDbId = selected.Id,
                        Width = candidate.Quality.Width,
                        Height = candidate.Quality.Height
                    }).ToList();
                    if (options.Count > 0)
                    {
                        search.Result.ArtworkOptions[role] = options;
                        result.ArtworkOptions[role] = options;
                        result.Fields[role] = options[0].Value;
                    }
                }
                else if (await BestImageAsync(assetCandidates.Select(candidate => candidate.Url!), role, search, token) is { } best)
                    result.Fields[role] = best;
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !search.CallerToken.IsCancellationRequested) { Failed(search.Result, error); }
        }
        return result;
    }
}
