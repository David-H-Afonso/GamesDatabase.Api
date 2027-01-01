using System.Text.Json;
using GamesDatabase.Sources;

namespace TestSources;

public sealed class TestSource : IWishlistSource
{
    private readonly Settings settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(
        Path.Combine(Path.GetDirectoryName(typeof(TestSource).Assembly.Location)!, "settings.json")),
        new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    public WishlistSourceInfo Info => new(settings.Id, "Test source", settings.SkipsDlc, []);
    public async Task<WishlistSourceResult> FindAsync(WishlistSourceQuery query, CancellationToken token)
    {
        if (settings.Mode == "throw") throw new InvalidOperationException();
        if (settings.Mode == "hang") await Task.Delay(Timeout.InfiniteTimeSpan);
        if (settings.Mode == "http") return new("found") { Url = "http://example.test/" };
        if (settings.Mode == "large") return new("found") { Size = new string('x', 1_000_000) };
        if (settings.Mode == "links") return new("found")
        {
            Links =
            [
                new("page", "Página", "Page", "https://example.test/game"),
                new("download", "Descargar", "Download", "opaque://open/42?part=1")
            ]
        };
        if (settings.Mode == "bad-link") return new("found") { Links = [new("bad", "Malo", "Bad", "javascript:alert(1)")] };
        return new("found") { Url = "https://example.test/", AlreadyAvailable = true };
    }

    private sealed record Settings(string Id, string Mode, bool SkipsDlc);
}
