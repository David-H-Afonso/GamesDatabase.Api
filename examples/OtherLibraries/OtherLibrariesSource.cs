using System.Text.Json;
using GamesDatabase.Sources;

namespace OtherLibraries;

public sealed class OtherLibrariesSource : IWishlistSource
{
    public WishlistSourceInfo Info { get; } = new("other-libraries", "Otras bibliotecas", false,
        [new("owned", "Disponible", "Available", "good")]);

    public async Task<WishlistSourceResult> FindAsync(WishlistSourceQuery query, CancellationToken token)
    {
        var path = Path.Combine(Path.GetDirectoryName(typeof(OtherLibrariesSource).Assembly.Location)!, "games.json");
        if (!File.Exists(path)) return new("unavailable");
        await using var stream = File.OpenRead(path);
        var rows = await JsonSerializer.DeserializeAsync<List<Game>>(stream,
            new JsonSerializerOptions(JsonSerializerDefaults.Web), token) ?? [];
        var matches = rows.Where(row => row.AppId == query.AppId ||
            row.AppId is null && string.Equals(row.Name, query.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) return new("missing");
        if (matches.Length > 1) return new("review");
        var match = matches[0];
        return new("found")
        {
            Url = match.Url, Size = match.Size, Edition = match.Store, BadgeId = "owned",
            AlreadyAvailable = true, CheckedAt = DateTime.UtcNow
        };
    }

    private sealed record Game(string Name, int? AppId, string Store, string? Url, string? Size);
}
