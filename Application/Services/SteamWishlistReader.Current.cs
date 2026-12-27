using System.Net;
using System.Text.Json;
using GamesDatabase.Api.Contracts.Steam;

namespace GamesDatabase.Api.Application.Services;

public sealed partial class SteamWishlistReader
{
    private async Task<SteamWishlistReadResult> ReadCurrentAsync(string steamId, CancellationToken token)
    {
        var result = new SteamWishlistReadResult();
        try
        {
            using var response = await httpClient.GetAsync(
                $"https://api.steampowered.com/IWishlistService/GetWishlist/v1/?steamid={steamId}", token);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                    result.Status = "blocked";
                return result;
            }
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            if (!document.RootElement.TryGetProperty("response", out var body) ||
                !body.TryGetProperty("items", out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() == 0)
            {
                result.Status = "unknown";
                return result;
            }
            result.PagesRead = 1;
            var ids = new Dictionary<int, int>();
            var valid = true;
            foreach (var row in rows.EnumerateArray())
            {
                var position = 0;
                if (!row.TryGetProperty("appid", out var app) || !app.TryGetInt32(out var id) || id <= 0 ||
                    row.TryGetProperty("priority", out var priority) && !priority.TryGetInt32(out position) ||
                    position < 0 || !ids.TryAdd(id, position))
                    valid = false;
                if (ids.Count >= MaxItems) break;
            }

            var positions = ids.OrderBy(entry => entry.Value).ThenBy(entry => entry.Key)
                .Select((entry, index) => (entry.Key, index)).ToDictionary(entry => entry.Key, entry => entry.index);
            // The list of AppIDs says which games are wished. A name or a picture that Steam does not give
            // (a delisted game, one failed batch) must not turn the read into a partial one.
            var details = await ReadStoreItemsAsync(positions.Keys, token);
            foreach (var (id, position) in positions)
                result.Items.Add(new()
                {
                    AppId = id,
                    Position = position,
                    Name = details.TryGetValue(id, out var detail) ? detail.Name ?? string.Empty : string.Empty,
                    HeaderImageUrl = details.ContainsKey(id) ? details[id].Header : null
                });
            result.Complete = valid && result.Items.Count == rows.GetArrayLength() &&
                (!body.TryGetProperty("total", out var total) || total.TryGetInt32(out var count) && count == result.Items.Count);
            result.Status = result.Complete ? "complete" : "partial";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is JsonException or InvalidOperationException or HttpRequestException or OperationCanceledException)
        {
            result.Status = result.Items.Count == 0 ? "failed" : "partial";
        }
        return result;
    }

    public async Task<Dictionary<int, (string? Name, string Header)>> ReadStoreItemsAsync(IReadOnlyCollection<int> appIds, CancellationToken token = default)
    {
        var found = new Dictionary<int, (string? Name, string Header)>();
        foreach (var batch in appIds.Chunk(50))
        {
            var input = JsonSerializer.Serialize(new
            {
                ids = batch.Select(appid => new { appid }),
                context = new { language = "english", country_code = "ES" },
                data_request = new { include_assets = true }
            });
            try
            {
                using var response = await httpClient.GetAsync(
                    $"https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json={Uri.EscapeDataString(input)}", token);
                if (!response.IsSuccessStatusCode) continue;
                using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                if (!payload.RootElement.TryGetProperty("response", out var body) ||
                    !body.TryGetProperty("store_items", out var items) || items.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in items.EnumerateArray())
                {
                    if (!item.TryGetProperty("appid", out var app) || !app.TryGetInt32(out var id) || !batch.Contains(id)) continue;
                    var name = item.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                        ? nameElement.GetString()?.Trim() : null;
                    found.TryAdd(id, (name is { Length: > 0 and <= 300 } ? name : null, HeaderUrl(item)));
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is JsonException or InvalidOperationException or HttpRequestException or OperationCanceledException) { }
        }
        return found;
    }

    /// <summary>Newer games keep their art under a folder named by its hash, so the address cannot be guessed from the AppID.</summary>
    private static string HeaderUrl(JsonElement item)
    {
        if (!item.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Object ||
            !assets.TryGetProperty("asset_url_format", out var format) || format.ValueKind != JsonValueKind.String ||
            !assets.TryGetProperty("header", out var header) || header.ValueKind != JsonValueKind.String ||
            header.GetString() is not { Length: > 0 } file) return string.Empty;
        var url = $"https://shared.akamai.steamstatic.com/store_item_assets/{format.GetString()!.Replace("${FILENAME}", file, StringComparison.Ordinal)}";
        return url.Length <= 500 ? url : string.Empty;
    }
}
