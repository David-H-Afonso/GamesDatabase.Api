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
            foreach (var batch in positions.Keys.Chunk(50))
            {
                var input = JsonSerializer.Serialize(new
                {
                    ids = batch.Select(appid => new { appid }),
                    context = new { language = "english", country_code = "ES" },
                    data_request = new { }
                });
                using var names = await httpClient.GetAsync(
                    $"https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json={Uri.EscapeDataString(input)}", token);
                if (!names.IsSuccessStatusCode) continue;
                using var payload = JsonDocument.Parse(await names.Content.ReadAsStringAsync(token));
                if (!payload.RootElement.TryGetProperty("response", out var found) ||
                    !found.TryGetProperty("store_items", out var storeItems) || storeItems.ValueKind != JsonValueKind.Array) continue;
                var expected = batch.ToHashSet();
                foreach (var item in storeItems.EnumerateArray())
                {
                    if (!item.TryGetProperty("appid", out var app) || !app.TryGetInt32(out var id) ||
                        !expected.Remove(id) || !item.TryGetProperty("name", out var nameElement) ||
                        nameElement.ValueKind != JsonValueKind.String) continue;
                    var name = nameElement.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(name) && name.Length <= 300)
                        result.Items.Add(new() { AppId = id, Name = name, Position = positions[id] });
                }
            }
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
}
