using System.Net;
using System.Text.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Contracts.Steam;

namespace GamesDatabase.Api.Application.Services;

/// <summary>Reads Steam's public wishlistdata pages; only a successfully observed terminal page is complete.</summary>
public sealed partial class SteamWishlistReader(HttpClient httpClient) : ISteamWishlistReader
{
    private const int MaxPages = 40;
    private const int MaxItems = 2000;

    public async Task<SteamWishlistReadResult> ReadAsync(string steamId, CancellationToken cancellationToken = default)
    {
        var result = new SteamWishlistReadResult();
        if (steamId.Length != 17 || !steamId.All(char.IsAsciiDigit))
        {
            result.Status = "failed";
            return result;
        }

        var seen = new HashSet<int>();
        for (var page = 0; page < MaxPages; page++)
        {
            try
            {
                using var response = await httpClient.GetAsync(
                    $"https://store.steampowered.com/wishlist/profiles/{steamId}/wishlistdata/?p={page}",
                    cancellationToken);
                if (page == 0 && response.StatusCode is HttpStatusCode.Found or HttpStatusCode.MovedPermanently or HttpStatusCode.NotFound)
                    return await ReadCurrentAsync(steamId, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    result.Status = response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests
                        ? "blocked" : result.PagesRead == 0 ? "failed" : "partial";
                    return result;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    result.Status = result.PagesRead == 0 ? "failed" : "partial";
                    return result;
                }

                result.PagesRead++;
                var pageItems = document.RootElement.EnumerateObject().ToArray();
                if (pageItems.Length == 0)
                {
                    // An empty first page can also be returned for inaccessible or private lists.
                    // Do not turn that ambiguity into deletion of an existing wishlist.
                    if (page == 0)
                    {
                        result.Status = "unknown";
                        return result;
                    }
                    result.Complete = true;
                    result.Status = "complete";
                    return result;
                }

                foreach (var property in pageItems)
                {
                    if (!int.TryParse(property.Name, out var appId) || appId <= 0 ||
                        property.Value.ValueKind != JsonValueKind.Object ||
                        !property.Value.TryGetProperty("name", out var nameElement) ||
                        nameElement.ValueKind != JsonValueKind.String)
                    {
                        result.Status = result.Items.Count == 0 ? "failed" : "partial";
                        return result;
                    }

                    var name = nameElement.GetString()?.Trim();
                    if (string.IsNullOrWhiteSpace(name) || name.Length > 300)
                    {
                        result.Status = result.Items.Count == 0 ? "failed" : "partial";
                        return result;
                    }
                    if (!seen.Add(appId))
                    {
                        result.Status = "partial";
                        return result;
                    }
                    result.Items.Add(new SteamWishlistImportItem
                    {
                        AppId = appId,
                        Name = name,
                        Position = result.Items.Count
                    });
                }
                if (result.Items.Count > MaxItems)
                {
                    result.Items = result.Items.Take(MaxItems).ToList();
                    result.Status = "partial";
                    return result;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or IOException)
            {
                result.Status = result.Items.Count == 0 ? "failed" : "partial";
                return result;
            }
        }

        result.Status = "partial";
        return result;
    }
}
