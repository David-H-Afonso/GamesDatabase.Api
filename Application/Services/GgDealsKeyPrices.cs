using System.Globalization;
using System.Text.Json;
using GamesDatabase.Api.Contracts.Steam;

namespace GamesDatabase.Api.Application.Services;

/// <summary>
/// Cheapest key prices from the official gg.deals API, a hundred games per request. It is off without
/// GGDEALS_API_KEY. Its terms ask for a visible link to gg.deals wherever the prices are shown.
/// </summary>
public sealed class GgDealsKeyPrices(IConfiguration configuration, IHttpClientFactory clients, TimeProvider clock, ILogger<GgDealsKeyPrices> logger)
{
    public const string ClientName = "gg-deals";
    public const int BatchSize = 100;
    private static readonly HashSet<string> Markets = ["ES", "DE", "FR", "GB", "US"];
    private readonly string? key = configuration["GGDEALS_API_KEY"]?.Trim();

    public bool Supports(string country) => !string.IsNullOrEmpty(key) && Markets.Contains(country);

    /// <summary>Every AppID asked for; one without prices was looked up and has none. Null: gg.deals did not answer.</summary>
    public async Task<Dictionary<int, SteamWishlistKeyPrices>?> ReadAsync(IReadOnlyCollection<int> appIds, string country, CancellationToken token)
    {
        try
        {
            using var response = await clients.CreateClient(ClientName).GetAsync(
                $"https://api.gg.deals/v1/prices/by-steam-app-id/?ids={string.Join(',', appIds)}&key={Uri.EscapeDataString(key!)}&region={country.ToLowerInvariant()}", token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("gg.deals refused the key prices with status {Status}", (int)response.StatusCode);
                return null;
            }
            await using var body = await response.Content.ReadAsStreamAsync(token);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: token);
            var data = json.RootElement.GetProperty("data");
            return appIds.ToDictionary(id => id, id => data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty(id.ToString(CultureInfo.InvariantCulture), out var game) ? Read(game) : new() { CheckedAt = Now });
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            // The address of the request carries the key: never log the exception itself.
            logger.LogWarning("gg.deals key prices could not be read ({FailureType})", error.GetType().Name);
            return null;
        }
    }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private SteamWishlistKeyPrices Read(JsonElement game)
    {
        var none = new SteamWishlistKeyPrices { CheckedAt = Now };
        if (game.ValueKind != JsonValueKind.Object || !game.TryGetProperty("prices", out var prices) || prices.ValueKind != JsonValueKind.Object ||
            Text(prices, "currency") is not { Length: 3 } currency ||
            Text(game, "url") is not { Length: <= 500 } url || !url.StartsWith("https://gg.deals/", StringComparison.Ordinal)) return none;
        return new()
        {
            KeyshopMinor = Minor(prices, "currentKeyshops"),
            StoreMinor = Minor(prices, "currentRetail"),
            LowestKeyshopMinor = Minor(prices, "historicalKeyshops"),
            LowestStoreMinor = Minor(prices, "historicalRetail"),
            Currency = currency,
            SourceUrl = url,
            CheckedAt = Now
        };
    }

    private static string? Text(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Minor(JsonElement prices, string name) =>
        decimal.TryParse(Text(prices, name), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) && amount is > 0 and <= 100000
            ? (long)Math.Round(amount * 100) : null;
}
