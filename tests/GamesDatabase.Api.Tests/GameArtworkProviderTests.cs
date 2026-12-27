using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Contracts;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SkiaSharp;
using Xunit;

namespace GamesDatabase.Api.Tests;

/// <summary>Concrete public HTML parsing and bounded native image decoding, not live-source proof.</summary>
public sealed class GameArtworkProviderTests
{
    private const string Logo = "https://images.launchbox-app.com/11111111-1111-4111-8111-111111111111.png";
    private const string Hero = "https://images.launchbox-app.com/22222222-2222-4222-8222-222222222222.jpg";
    private const string Cover = "https://gamesdb-images.launchbox.gg/r2_33333333-3333-4333-8333-333333333333.png";
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
    private sealed class Clients(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) { Assert.Equal("game-artwork", name); return client; }
    }
    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK) { Content = new StringContent(html, System.Text.Encoding.UTF8, "text/html") };
    private static HttpResponseMessage Image(int width, int height, Action<SKBitmap>? draw = null)
    {
        using var bitmap = new SKBitmap(width, height);
        if (draw is null) bitmap.Erase(SKColors.CadetBlue);
        else draw(bitmap);
        using var image = SKImage.FromBitmap(bitmap); using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent(data.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } } };
    }
    private static GameArtworkProvider Provider(HttpClient client, MemoryCache cache, string? key = null) => new(new Clients(client), cache, TimeProvider.System, Options.Create(new GameArtworkSettings { SteamGridDbApiKey = key }));
    private static PublicGameMetadata Edition(string name, int? year = 2026, params string[] platforms) => new() { Identity = new() { Source = "wikidata", Name = name, WikidataId = "Q12345", Url = "https://www.wikidata.org/wiki/Q12345", ReleaseYear = year, Platforms = platforms.ToList() } };
    private static string Card(string name, int id, string platform, int year = 2026) => $"<a class='list-item link-no-underline' href='/games/details/{id}-verified-game'><div class='cardTitle'><h3>{name}</h3><p>{platform}</p></div><div class='releaseDate'><h5>November 5, {year}</h5></div></a>";
    private static string Search(params string[] cards) => "<div id='cardsContainer'>" + string.Join("", cards) + "</div>";
    private static string Page(string name, string platform, int year = 2026, string? cover = null) => $"<h1>{name}</h1><dl><dt>Release Date</dt><dd>November 5, {year}</dd><dt>Platform</dt><dd>{platform}</dd></dl><img src='{Logo}' alt='{name} - Clear Logo (World) - 600x180'><img src='{Hero}' alt='{name} - Fanart - Background (World) - 1280x720'><img src='{cover ?? Cover}' alt='{name} - Box - Front (North America) - 600x900'>";
    private static HttpResponseMessage Artwork(HttpRequestMessage request) => request.RequestUri!.AbsoluteUri == Logo ? Image(600, 180) : request.RequestUri.AbsoluteUri == Hero ? Image(1280, 720) : Image(600, 900);

    [Fact]
    public async Task Manual_SteamGridDB_logo_review_keeps_ICO_and_small_icons_and_caps_opt_in_wordmarks()
    {
        const string large = "https://cdn2.steamgriddb.com/icon/aaaaaaaa.png";
        const string small = "https://cdn2.steamgriddb.com/icon/bbbbbbbb.png";
        const string ico = "https://cdn2.steamgriddb.com/icon/cccccccc.ico";
        var wordmarks = Enumerable.Range(1, 21).Select(id => new { id, url = $"https://cdn2.steamgriddb.com/logo/{id:x8}.png" }).ToArray();
        using var http = new HttpClient(new Handler(async (request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/api/v2/games/steam/668580" => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data = new { id = 100, name = "Atomic Heart" } }) },
            "/api/v2/icons/game/100" => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data = new[] { new { id = 1, url = large }, new { id = 2, url = small }, new { id = 3, url = ico } } }) },
            "/api/v2/logos/game/100" => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data = wordmarks }) },
            "/icon/aaaaaaaa.png" => Image(256, 256),
            "/icon/bbbbbbbb.png" => Image(64, 64),
            "/icon/cccccccc.ico" => await Icon(),
            var path when path.StartsWith("/logo/", StringComparison.Ordinal) => Image(384, 96),
            _ => throw new InvalidOperationException("Unexpected artwork request.")
        }));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var provider = Provider(http, cache, "SYNTHETIC_KEY_NOT_A_REAL_CREDENTIAL");
        var edition = Edition("Atomic Heart", 2023, "PC");
        edition.Identity.SteamAppId = 668580;

        var automatic = await provider.LookupAsync([edition], ["logo"], default, selectedProvider: "steamgriddb");
        var reviewed = await provider.LookupAsync([edition], ["logo"], default, selectedProvider: "steamgriddb", includeArtworkOptions: true);
        var withWordmarks = await provider.LookupAsync([edition], ["logo"], default, selectedProvider: "steamgriddb", includeArtworkOptions: true, includeWordmarks: true);

        Assert.Equal(large, Assert.Single(automatic.Sources).Fields["logo"]);
        Assert.Equal(new[] { large, small, ico }, reviewed.ArtworkOptions["logo"].Select(option => option.Value));
        Assert.Equal(64, reviewed.ArtworkOptions["logo"][1].Width);
        Assert.Equal(23, withWordmarks.ArtworkOptions["logo"].Count);
        Assert.Contains(withWordmarks.ArtworkOptions["logo"], option => option.AssetId == "wordmark-1");

        static async Task<HttpResponseMessage> Icon()
        {
            using var png = Image(32, 32);
            var raster = await png.Content.ReadAsByteArrayAsync();
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)1);
            writer.Write((byte)32); writer.Write((byte)32); writer.Write((ushort)0);
            writer.Write((ushort)1); writer.Write((ushort)32); writer.Write(raster.Length); writer.Write(22);
            writer.Write(raster);
            return new(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(stream.ToArray()) { Headers = { ContentType = new("image/vnd.microsoft.icon") } }
            };
        }
    }

    [Fact]
    public async Task Manual_SteamGridDB_review_uses_published_sizes_without_downloading_images_and_reuses_the_list()
    {
        var requests = new List<string>();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal("www.steamgriddb.com", request.RequestUri!.Host);
            lock (requests) requests.Add(request.RequestUri.AbsolutePath);
            object data = request.RequestUri.AbsolutePath == "/api/v2/games/steam/100" ? new { id = 5, name = "Amber Trail" }
                : new[]
                {
                    new { id = 1, url = "https://cdn2.steamgriddb.com/hero/aaaaaaaa.png", width = 1920, height = 620 },
                    new { id = 2, url = "https://cdn2.steamgriddb.com/hero/bbbbbbbb.png", width = 3840, height = 1240 },
                    new { id = 3, url = "https://cdn2.steamgriddb.com/hero/cccccccc.png", width = 300, height = 900 },
                };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data }) });
        }));
        using var cache = new MemoryCache(new MemoryCacheOptions()); var provider = Provider(http, cache, "SYNTHETIC_KEY_NOT_A_REAL_CREDENTIAL");
        var edition = Edition("Amber Trail", 2023, "PC"); edition.Identity.SteamAppId = 100;
        for (var round = 0; round < 2; round++)
        {
            var found = await provider.LookupAsync([edition], ["hero"], default, selectedProvider: "steamgriddb", includeArtworkOptions: true); var options = found.ArtworkOptions["hero"];
            Assert.Equal(options[0].Value, Assert.Single(found.Sources).Fields["hero"]); Assert.Equal(2, found.Sources[0].ArtworkOptions["hero"].Count);
            Assert.Equal(new[] { "1", "2" }, options.Select(option => option.AssetId)); Assert.Equal(1920, options[0].Width);
        }
        Assert.Equal(2, requests.Count);
    }

    [Fact]
    public async Task Community_votes_go_before_size_and_stylised_or_tiny_images_go_last()
    {
        using var http = new HttpClient(new Handler((request, _) =>
        {
            object data = request.RequestUri!.AbsolutePath == "/api/v2/games/steam/100" ? new { id = 5, name = "Amber Trail" }
                : new object[]
                {
                    new { id = 1, url = "https://cdn2.steamgriddb.com/hero/aaaaaaaa.png", width = 3840, height = 1240, score = -2, style = "alternate" },
                    new { id = 2, url = "https://cdn2.steamgriddb.com/hero/bbbbbbbb.png", width = 1920, height = 620, score = 7, style = "alternate" },
                    new { id = 3, url = "https://cdn2.steamgriddb.com/hero/cccccccc.png", width = 3840, height = 1240, score = 30, style = "blurred" },
                    new { id = 4, url = "https://cdn2.steamgriddb.com/hero/dddddddd.png", width = 640, height = 207, score = 40, style = "alternate" },
                    new { id = 5, url = "https://cdn2.steamgriddb.com/hero/eeeeeeee.png", width = 3840, height = 1240, upvotes = 9, downvotes = 2 },
                };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data }) });
        }));
        using var cache = new MemoryCache(new MemoryCacheOptions()); var edition = Edition("Amber Trail", 2023, "PC"); edition.Identity.SteamAppId = 100;
        var found = await Provider(http, cache, "SYNTHETIC_KEY_NOT_A_REAL_CREDENTIAL").LookupAsync([edition], ["hero"], default, selectedProvider: "steamgriddb", includeArtworkOptions: true);
        Assert.Equal(new[] { "2", "5", "1", "4", "3" }, found.ArtworkOptions["hero"].Select(option => option.AssetId));
    }

    [Fact]
    public async Task Logos_with_equal_votes_prefer_official_then_sharp_icons_and_ignore_extra_pixels()
    {
        using var http = new HttpClient(new Handler((request, _) =>
        {
            object data = request.RequestUri!.AbsolutePath switch
            {
                "/api/v2/games/steam/100" => new { id = 5, name = "Amber Trail" },
                "/api/v2/icons/game/5" => new object[]
                {
                    new { id = 1, url = "https://cdn2.steamgriddb.com/icon/aaaaaaaa.png", width = 32, height = 32, score = 9, style = "official" },
                    new { id = 2, url = "https://cdn2.steamgriddb.com/icon/bbbbbbbb.png", width = 128, height = 128, score = 0, style = "custom" },
                    new { id = 3, url = "https://cdn2.steamgriddb.com/icon/cccccccc.png", width = 256, height = 256, score = 0, style = "custom" },
                    new { id = 4, url = "https://cdn2.steamgriddb.com/icon/dddddddd.png", width = 1024, height = 1024, score = 0, style = "custom" },
                    new { id = 5, url = "https://cdn2.steamgriddb.com/icon/eeeeeeee.png", width = 256, height = 256, score = 0, style = "official", language = "ja" },
                    new { id = 6, url = "https://cdn2.steamgriddb.com/icon/ffffffff.png", width = 256, height = 256, score = 3, style = "custom" },
                },
                _ => new object[]
                {
                    new { id = 7, url = "https://cdn2.steamgriddb.com/logo/aaaaaaaa.png", width = 900, height = 300, score = 5, style = "white" },
                    new { id = 8, url = "https://cdn2.steamgriddb.com/logo/bbbbbbbb.png", width = 900, height = 300, score = 5, style = "official", language = "ja" },
                    new { id = 9, url = "https://cdn2.steamgriddb.com/logo/cccccccc.png", width = 900, height = 300, score = 0, style = "official", language = "en" },
                }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data }) });
        }));
        using var cache = new MemoryCache(new MemoryCacheOptions()); var edition = Edition("Amber Trail", 2023, "PC"); edition.Identity.SteamAppId = 100;
        var found = await Provider(http, cache, "SYNTHETIC_KEY_NOT_A_REAL_CREDENTIAL").LookupAsync([edition], ["logo"], default, selectedProvider: "steamgriddb", includeArtworkOptions: true, includeWordmarks: true);
        Assert.Equal(new[] { "6", "5", "3", "4", "2", "1", "wordmark-9", "wordmark-8", "wordmark-7" }, found.ArtworkOptions["logo"].Select(option => option.AssetId));
    }

    [Fact]
    public async Task Every_role_keeps_SteamGridDB_in_a_full_review_when_it_publishes_the_sizes()
    {
        using var http = new HttpClient(new Handler((request, _) =>
        {
            if (request.RequestUri!.Host == "gamesdb.launchbox-app.com") return Task.FromResult(Html(Search()));
            Assert.Equal("www.steamgriddb.com", request.RequestUri.Host);
            object Images(string kind, int width, int height) => new[] { new { id = 1, url = $"https://cdn2.steamgriddb.com/{kind}/aaaaaaaa.png", width, height, score = 0 }, new { id = 2, url = $"https://cdn2.steamgriddb.com/{kind}/bbbbbbbb.png", width, height, score = 4 } };
            object data = request.RequestUri.AbsolutePath switch
            {
                "/api/v2/games/steam/100" => new { id = 5, name = "Amber Trail" },
                "/api/v2/icons/game/5" => Images("icon", 256, 256),
                "/api/v2/heroes/game/5" => Images("hero", 1920, 620),
                _ => Images("grid", 600, 900)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data }) });
        }));
        using var cache = new MemoryCache(new MemoryCacheOptions()); var edition = Edition("Amber Trail", 2023, "PC"); edition.Identity.SteamAppId = 100;
        var found = await Provider(http, cache, "SYNTHETIC_KEY_NOT_A_REAL_CREDENTIAL").LookupAsync([edition], ["logo", "hero", "cover"], default, selectedProvider: "all", includeArtworkOptions: true);
        var source = Assert.Single(found.Sources); Assert.Equal("steamgriddb", source.Identity.Source); Assert.False(found.Unavailable);
        foreach (var role in new[] { "logo", "hero", "cover" })
        {
            Assert.Equal(new[] { "2", "1" }, source.ArtworkOptions[role].Select(option => option.AssetId));
            Assert.Equal(source.ArtworkOptions[role][0].Value, source.Fields[role]);
        }
    }

    [Theory]
    [InlineData(2024, null, true)]
    [InlineData(2024, 2005, false)]
    [InlineData(2027, null, false)]
    public async Task LaunchBox_accepts_the_early_access_year_of_the_only_PC_game_with_that_title(int listedYear, int? otherYear, bool accepted)
    {
        const string name = "Amber Trail";
        var cards = new List<string> { Card(name, 10, "Windows", listedYear), Card(name, 11, "Sony Playstation 5", listedYear) };
        if (otherYear is { } other) cards.Add(Card(name, 12, "Windows", other));
        using var http = new HttpClient(new Handler((request, _) => Task.FromResult(request.RequestUri!.Host != "gamesdb.launchbox-app.com" ? Artwork(request)
            : Html(request.RequestUri.AbsolutePath.StartsWith("/games/results/", StringComparison.Ordinal) ? Search([.. cards]) : Page(name, "Windows", listedYear)))));
        using var cache = new MemoryCache(new MemoryCacheOptions()); var edition = Edition(name, 2026, "Steam"); edition.Identity.SteamAppId = 100;
        var found = await Provider(http, cache).LookupAsync([edition], ["cover", "hero"], default, selectedProvider: "launchbox");
        if (accepted) { var source = Assert.Single(found.Sources); Assert.Equal(10, source.Identity.LaunchBoxId); Assert.Equal(2, source.Fields.Count); }
        else Assert.Empty(found.Sources);
    }

    [Fact]
    public async Task Covers_ask_only_for_upright_images_and_leave_titles_in_other_languages_for_the_end()
    {
        using var http = new HttpClient(new Handler((request, _) =>
        {
            var identity = request.RequestUri!.AbsolutePath == "/api/v2/games/steam/100";
            if (!identity) Assert.Contains("&dimensions=600x900,342x482,660x930", request.RequestUri.Query);
            object data = identity ? new { id = 5, name = "Amber Trail" }
                : new object[]
                {
                    new { id = 1, url = "https://cdn2.steamgriddb.com/grid/aaaaaaaa.png", width = 660, height = 930, score = 12, style = "alternate", language = "ja" },
                    new { id = 2, url = "https://cdn2.steamgriddb.com/grid/bbbbbbbb.png", width = 660, height = 930, score = 1, style = "alternate", language = "en" },
                    new { id = 3, url = "https://cdn2.steamgriddb.com/grid/cccccccc.png", width = 600, height = 900, score = 8, style = "alternate", language = "en" },
                    new { id = 4, url = "https://cdn2.steamgriddb.com/grid/dddddddd.png", width = 660, height = 930, score = 20, style = "no_logo", language = "en" },
                };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data }) });
        }));
        using var cache = new MemoryCache(new MemoryCacheOptions()); var edition = Edition("Amber Trail", 2023, "PC"); edition.Identity.SteamAppId = 100;
        var found = await Provider(http, cache, "SYNTHETIC_KEY_NOT_A_REAL_CREDENTIAL").LookupAsync([edition], ["cover"], default, selectedProvider: "steamgriddb", includeArtworkOptions: true);
        Assert.Equal(new[] { "3", "2", "4", "1" }, found.ArtworkOptions["cover"].Select(option => option.AssetId));
    }

    [Theory]
    [InlineData("Tomodachi Life: Living the Dream", "Nintendo Switch", 2026)]
    [InlineData("Marvel’s Wolverine", "Sony Playstation 5", 2026)]
    [InlineData("Grand Theft Auto VI", "Sony Playstation 5", 2026)]
    [InlineData("The Legend of Zelda: Ocarina of Time", "Nintendo 64", 1998)]
    public async Task Keyless_fallback_supplies_three_distinct_verified_roles_without_a_Steam_release(string name, string platform, int year)
    {
        var requests = new List<Uri>();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method); Assert.Null(request.Headers.Authorization); Assert.False(request.Headers.Contains("Cookie")); requests.Add(request.RequestUri!);
            if (request.RequestUri!.AbsolutePath.StartsWith("/games/results/", StringComparison.Ordinal)) Assert.Equal(Uri.UnescapeDataString(request.RequestUri.AbsolutePath).ToLowerInvariant(), Uri.UnescapeDataString(request.RequestUri.AbsolutePath));
            return Task.FromResult(request.RequestUri!.Host == "gamesdb.launchbox-app.com" ? Html(request.RequestUri.AbsolutePath.StartsWith("/games/results/", StringComparison.Ordinal) ? Search(Card(name, 10, platform, year)) : Page(name, platform, year)) : Artwork(request));
        })); using var cache = new MemoryCache(new MemoryCacheOptions());
        var lookup = await Provider(http, cache).LookupAsync([Edition(name, year, platform)], ["logo", "hero", "cover"], default);
        var result = Assert.Single(lookup.Sources); Assert.Equal("launchbox", result.Identity.Source); Assert.Equal(new[] { "cover", "hero" }, result.Fields.Keys.Order()); Assert.Equal(2, result.Fields.Values.Distinct().Count()); Assert.False(lookup.Unavailable);
        Assert.DoesNotContain(requests, uri => uri.Host.Contains("steam", StringComparison.Ordinal)); Assert.DoesNotContain(requests, uri => uri.AbsoluteUri == Logo); Assert.Equal(4, requests.Count);
    }

    [Fact]
    public async Task Same_title_different_year_or_platform_never_supplies_the_other_editions_images()
    {
        var paths = new List<string>(); const string name = "The Legend of Zelda: Ocarina of Time";
        using var http = new HttpClient(new Handler((request, _) =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(request.RequestUri.Host != "gamesdb.launchbox-app.com" ? Artwork(request) : Html(request.RequestUri.AbsolutePath.StartsWith("/games/results/", StringComparison.Ordinal) ? Search(Card(name, 1, "Nintendo 64", 1998), Card(name, 2, "Nintendo Switch 2"), Card(name + " (Remake)", 3, "Windows")) : Page(name, "Nintendo Switch 2")));
        })); using var cache = new MemoryCache(new MemoryCacheOptions());
        var result = await Provider(http, cache).LookupAsync([Edition(name, 2026, "Switch 2")], ["cover"], default);
        Assert.Equal(2, Assert.Single(result.Sources).Identity.LaunchBoxId); Assert.Single(result.Matches); Assert.DoesNotContain("/games/details/1-verified-game", paths); Assert.DoesNotContain("/games/details/3-verified-game", paths);
    }

    [Fact]
    public async Task Ambiguous_platforms_require_an_explicit_in_search_choice_and_arbitrary_ids_are_not_requested()
    {
        const string name = "Grand Theft Auto VI"; var paths = new List<string>();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(request.RequestUri.Host != "gamesdb.launchbox-app.com" ? Artwork(request) : Html(request.RequestUri.AbsolutePath.StartsWith("/games/results/", StringComparison.Ordinal) ? Search(Card(name, 1, "Microsoft Xbox Series X/S"), Card(name, 2, "Sony Playstation 5")) : Page(name, "Sony Playstation 5")));
        })); using var cache = new MemoryCache(new MemoryCacheOptions()); var provider = Provider(http, cache); var evidence = new[] { Edition(name, 2026, "PS5", "Xbox Series X/S") };
        var ambiguous = await provider.LookupAsync(evidence, ["cover"], default); Assert.Empty(ambiguous.Sources); Assert.Equal(2, ambiguous.Matches.Count); Assert.Single(paths);
        Assert.Empty((await provider.LookupAsync(evidence, ["cover"], default, selectedLaunchBoxId: 999)).Sources); Assert.Single(paths);
        Assert.Equal(2, Assert.Single((await provider.LookupAsync(evidence, ["cover"], default, selectedLaunchBoxId: 2)).Sources).Identity.LaunchBoxId);
    }

    [Fact]
    public async Task Original_image_mapping_is_bound_to_the_selected_labelled_thumbnail_not_related_page_state()
    {
        const string name = "Verified game"; const string thumbnail = "https://gamesdb-images.launchbox.gg/r2_44444444-4444-4444-8444-444444444444.png"; var urls = new List<string>();
        var state = JsonSerializer.Serialize(new object[] { new { imageFileName = 1, fullGameImageFileName = 2 }, "r2_44444444-4444-4444-8444-444444444444.png", "r2_33333333-3333-4333-8333-333333333333.png", new { imageFileName = 4, fullGameImageFileName = 5 }, "unrelated.png", "r2_55555555-5555-4555-8555-555555555555.png" });
        using var http = new HttpClient(new Handler((request, _) => { urls.Add(request.RequestUri!.AbsoluteUri); return Task.FromResult(request.RequestUri.Host != "gamesdb.launchbox-app.com" ? Artwork(request) : Html(request.RequestUri.AbsolutePath.StartsWith("/games/results/", StringComparison.Ordinal) ? Search(Card(name, 10, "PS5")) : Page(name, "PS5", cover: thumbnail) + $"<script id='__NUXT_DATA__' type='application/json'>{state}</script>")); })); using var cache = new MemoryCache(new MemoryCacheOptions());
        Assert.Equal(Cover, Assert.Single((await Provider(http, cache).LookupAsync([Edition(name, 2026, "PS5")], ["cover"], default)).Sources).Fields["cover"]);
        Assert.DoesNotContain(thumbnail, urls); Assert.DoesNotContain(urls, url => url.Contains("55555555", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("html")]
    [InlineData("truncated")]
    [InlineData("landscape-cover")]
    [InlineData("untrusted-host")]
    public async Task Invalid_or_wrong_role_content_is_not_a_verified_image(string failure)
    {
        var cover = failure == "untrusted-host" ? "https://127.0.0.1/private.png" : Cover;
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Assert.NotEqual("127.0.0.1", request.RequestUri!.Host);
            if (request.RequestUri.Host == "gamesdb.launchbox-app.com") return Task.FromResult(Html(request.RequestUri.AbsolutePath.StartsWith("/games/results/", StringComparison.Ordinal) ? Search(Card("Verified game", 1, "PS5")) : Page("Verified game", "PS5", cover: cover)));
            if (failure == "landscape-cover") return Task.FromResult(Image(1280, 720));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(failure == "html" ? "<html>not an image</html>"u8.ToArray() : [137, 80, 78, 71, 13, 10, 26, 10]) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } } });
        })); using var cache = new MemoryCache(new MemoryCacheOptions());
        Assert.Empty((await Provider(http, cache).LookupAsync([Edition("Verified game", 2026, "PS5")], ["cover"], default)).Sources);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    public async Task Force_refresh_never_bypasses_a_public_host_cooldown(int status)
    {
        var calls = 0;
        using var http = new HttpClient(new Handler((_, _) => { calls++; return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2)) } }); })); using var cache = new MemoryCache(new MemoryCacheOptions()); var provider = Provider(http, cache);
        Assert.True((await provider.LookupAsync([Edition("Verified game")], ["cover"], default)).Unavailable);
        var second = await provider.LookupAsync([Edition("Verified game")], ["cover"], default, forceRefresh: true); Assert.True(second.Unavailable); Assert.InRange(second.RetryAfterSeconds!.Value, 119, 120); Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Optional_SteamGridDB_key_is_sent_only_to_the_documented_API_and_never_to_CDNs_or_results()
    {
        const string key = "SYNTHETIC_KEY_NOT_A_REAL_CREDENTIAL"; const string name = "Verified game";
        var apiReads = 0; var imageReads = 0;
        using var http = new HttpClient(new Handler((request, _) =>
        {
            if (request.RequestUri!.Host == "www.steamgriddb.com")
            {
                apiReads++; Assert.Equal("Bearer", request.Headers.Authorization?.Scheme); Assert.Equal(key, request.Headers.Authorization?.Parameter);
                if (request.RequestUri.AbsolutePath.Contains("/search/", StringComparison.Ordinal)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data = new[] { new { id = 100, name, release_date = new DateTimeOffset(2026, 11, 5, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds() } } }) });
                Assert.DoesNotContain("mimes=", request.RequestUri.Query, StringComparison.Ordinal);
                var resource = request.RequestUri.AbsolutePath.Split('/')[3]; var role = resource switch { "grids" => "grid", "heroes" => "hero", "icons" => "icon", _ => throw new InvalidOperationException($"Unexpected SteamGridDB resource: {resource}") };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data = new[] { new { url = $"https://cdn2.steamgriddb.com/{role}/1234567890abcdef.png", nsfw = false, humor = false, epilepsy = false } } }) });
            }
            if (request.RequestUri.Host == "gamesdb.launchbox-app.com")
            {
                Assert.Null(request.Headers.Authorization);
                return Task.FromResult(Html(Search()));
            }
            Assert.Equal("cdn2.steamgriddb.com", request.RequestUri.Host); Assert.Null(request.Headers.Authorization); imageReads++;
            return Task.FromResult(request.RequestUri.AbsolutePath.StartsWith("/icon/", StringComparison.Ordinal) ? Image(600, 600) : request.RequestUri.AbsolutePath.StartsWith("/hero/", StringComparison.Ordinal) ? Image(1280, 720) : Image(600, 900));
        })); using var cache = new MemoryCache(new MemoryCacheOptions());
        var result = await Provider(http, cache, key).LookupAsync([Edition(name)], ["logo", "hero", "cover"], default);
        var source = Assert.Single(result.Sources); Assert.Equal("steamgriddb", source.Identity.Source); Assert.Equal(100, source.Identity.SteamGridDbId); Assert.Equal(3, source.Fields.Count); Assert.Equal(4, apiReads); Assert.Equal(3, imageReads); Assert.DoesNotContain(key, JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task Ambiguous_name_search_requires_an_explicit_SteamGridDB_identity_before_loading_assets()
    {
        const string key = "SYNTHETIC_KEY_NOT_A_REAL_CREDENTIAL"; const string name = "Verified game";
        var paths = new List<string>(); var imageReads = 0;
        var release = new DateTimeOffset(2026, 11, 5, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            var uri = request.RequestUri!; paths.Add(uri.AbsolutePath);
            if (uri.Host == "www.steamgriddb.com")
            {
                if (uri.AbsolutePath.StartsWith("/api/v2/search/autocomplete/", StringComparison.Ordinal))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data = new[] { new { id = 101, name, release_date = release }, new { id = 102, name, release_date = release } } }) });
                Assert.StartsWith("/api/v2/icons/game/102", uri.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data = new[] { new { url = "https://cdn2.steamgriddb.com/icon/1234567890abcdef.png", nsfw = false, humor = false, epilepsy = false } } }) });
            }
            if (uri.Host == "gamesdb.launchbox-app.com") return Task.FromResult(Html(Search()));
            imageReads++;
            return Task.FromResult(Image(600, 600));
        }));
        using var cache = new MemoryCache(new MemoryCacheOptions()); var provider = Provider(http, cache, key); var edition = Edition(name, 2026);

        var ambiguous = await provider.LookupAsync([edition], ["logo"], default);

        Assert.Empty(ambiguous.Sources); Assert.Equal(new int?[] { 101, 102 }, ambiguous.Matches.Select(match => match.SteamGridDbId));
        Assert.Equal(0, imageReads); Assert.DoesNotContain(paths, path => path.StartsWith("/api/v2/icons/", StringComparison.Ordinal));

        var chosen = await provider.LookupAsync([edition], ["logo"], default, selectedSteamGridDbId: 102);

        var source = Assert.Single(chosen.Sources); Assert.Equal(102, source.Identity.SteamGridDbId); Assert.Single(source.Fields);
        Assert.DoesNotContain(paths.Skip(2), path => path.StartsWith("/games/results/", StringComparison.Ordinal));
        Assert.Equal(1, imageReads);
    }

    [Fact]
    public async Task A_Steam_App_ID_uses_the_linked_SteamGridDB_game_without_exposing_identity_choices()
    {
        const int appId = 100; const int steamGridDbId = 300; var paths = new List<string>();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            var uri = request.RequestUri!; paths.Add(uri.AbsolutePath);
            if (uri.Host == "www.steamgriddb.com" && uri.AbsolutePath == $"/api/v2/games/steam/{appId}")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data = new { id = steamGridDbId, name = "Verified game" } }) });
            if (uri.Host == "www.steamgriddb.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data = new[] { new { url = "https://cdn2.steamgriddb.com/icon/1234567890abcdef.png", nsfw = false, humor = false, epilepsy = false } } }) });
            if (uri.Host == "gamesdb.launchbox-app.com") return Task.FromResult(Html(Search()));
            return Task.FromResult(Image(600, 600));
        }));
        using var cache = new MemoryCache(new MemoryCacheOptions()); var edition = Edition("Verified game"); edition.Identity.Source = "steam"; edition.Identity.SteamAppId = appId;

        var result = await Provider(http, cache, "SYNTHETIC_KEY_NOT_A_REAL_CREDENTIAL").LookupAsync([edition], ["logo"], default, selectedProvider: "steamgriddb");

        var source = Assert.Single(result.Sources); Assert.Equal(steamGridDbId, source.Identity.SteamGridDbId);
        Assert.Empty(result.Matches); Assert.Contains($"/api/v2/games/steam/{appId}", paths);
        Assert.DoesNotContain(paths, path => path.StartsWith("/api/v2/search/autocomplete/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LaunchBox_clear_wordmark_is_not_used_as_a_game_icon()
    {
        const string name = "Verified game";
        const string steamCover = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/library_600x900_2x.jpg?t=12345";
        const string icon = "https://shared.akamai.steamstatic.com/community_assets/images/apps/100/fixture.jpg";
        const string deluxe = "https://images.launchbox-app.com/44444444-4444-4444-8444-444444444444.jpg";
        var requests = new List<string>();
        var body = Page(name, "Windows", cover: Cover)
            + $"<img src='{deluxe}' alt='{name} - Box - Front (World) - 1600x2400'>";
        static void BaseArtwork(SKBitmap bitmap)
        {
            bitmap.Erase(SKColors.SteelBlue);
            using var canvas = new SKCanvas(bitmap);
            using var paint = new SKPaint { Color = SKColors.Coral };
            canvas.DrawRect(0, 0, bitmap.Width, bitmap.Height / 2f, paint);
            paint.Color = SKColors.LimeGreen;
            canvas.DrawRect(0, bitmap.Height / 2f, bitmap.Width / 2f, bitmap.Height / 2f, paint);
        }
        using var http = new HttpClient(new Handler((request, _) =>
        {
            var uri = request.RequestUri!;
            requests.Add(uri.AbsoluteUri);
            return Task.FromResult(uri.AbsoluteUri switch
            {
                steamCover => Image(600, 900, BaseArtwork),
                Cover => Image(1440, 2160, BaseArtwork),
                deluxe => Image(1600, 2400, bitmap => bitmap.Erase(SKColors.DarkRed)),
                _ when uri.AbsolutePath.StartsWith("/games/results/", StringComparison.Ordinal) => Html(Search(Card(name, 10, "Windows"))),
                _ when uri.AbsolutePath.StartsWith("/games/details/", StringComparison.Ordinal) => Html(body),
                _ => throw new InvalidOperationException("Unexpected artwork fixture request.")
            });
        }));
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var steam = Edition(name, 2026, "PC"); steam.Identity.Source = "steam"; steam.Identity.SteamAppId = 100;
        steam.Fields["cover"] = steamCover; steam.Fields["logo"] = icon;

        var result = await Provider(http, cache).LookupAsync([steam], ["logo", "cover"], default);

        var selected = Assert.Single(result.Sources);
        Assert.Equal("launchbox", selected.Identity.Source);
        Assert.DoesNotContain("logo", selected.Fields.Keys);
        Assert.Equal(Cover, selected.Fields["cover"]);
        Assert.Contains(deluxe, requests);
        Assert.DoesNotContain(Logo, requests);
        Assert.DoesNotContain(icon, requests);
    }

    [Fact]
    public async Task An_independent_image_failure_keeps_the_other_verified_roles_and_reports_partial_availability()
    {
        using var http = new HttpClient(new Handler((request, _) =>
        {
            if (request.RequestUri!.Host == "gamesdb.launchbox-app.com") return Task.FromResult(Html(request.RequestUri.AbsolutePath.StartsWith("/games/results/", StringComparison.Ordinal) ? Search(Card("Verified game", 1, "PS5")) : Page("Verified game", "PS5")));
            return Task.FromResult(request.RequestUri.AbsoluteUri == Cover ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Artwork(request));
        })); using var cache = new MemoryCache(new MemoryCacheOptions());
        var result = await Provider(http, cache).LookupAsync([Edition("Verified game", 2026, "PS5")], ["logo", "hero", "cover"], default);
        Assert.True(result.Unavailable); Assert.Equal(new[] { "hero" }, Assert.Single(result.Sources).Fields.Keys.Order());
    }

    [Fact]
    public async Task A_Deku_screenshot_on_the_official_PlayStation_CDN_fills_only_the_missing_hero()
    {
        const string sony = "https://image.api.playstation.com/vulcan/ap/rnd/202505/0616/abcdef0123456789.jpg";
        using var http = new HttpClient(new Handler((request, _) => Task.FromResult(request.RequestUri!.Host == "gamesdb.launchbox-app.com" ? Html("<div id='cardsContainer'></div>") : Image(1920, 1080)))); using var cache = new MemoryCache(new MemoryCacheOptions());
        var edition = Edition("Grand Theft Auto VI", 2026, "PS5"); edition.Identity.Source = "dekudeals"; edition.Identity.Url = "https://www.dekudeals.com/items/grand-theft-auto-vi"; edition.ArtworkCandidates["hero"] = sony;
        var result = Assert.Single((await Provider(http, cache).LookupAsync([edition], ["hero"], default, selectedProvider: "official")).Sources); Assert.Equal(sony, result.Fields["hero"]); Assert.Equal("dekudeals", result.Identity.Source); Assert.Single(result.Fields);
    }

    [Theory]
    [InlineData("https://images.launchbox-app.com.evil.invalid/11111111-1111-4111-8111-111111111111.png")]
    [InlineData("https://fixture:password@images.launchbox-app.com/11111111-1111-4111-8111-111111111111.png")]
    [InlineData("http://images.launchbox-app.com/11111111-1111-4111-8111-111111111111.png")]
    [InlineData("https://images.launchbox-app.com/11111111-1111-4111-8111-111111111111.png?redirect=http://127.0.0.1")]
    [InlineData("https://assets.nintendo.com/image/fetch/https://127.0.0.1/private.png")]
    public void Artwork_URL_policy_rejects_credentials_queries_fetch_proxies_and_lookalike_hosts(string url) => Assert.False(PublicArtworkUrl.Valid(url));

    [Fact]
    public void Existing_Steam_timestamp_cache_busters_remain_valid_without_accepting_arbitrary_queries()
    {
        Assert.True(PublicArtworkUrl.Valid("https://shared.akamai.steamstatic.com/apps/100/logo.png?t=1760000000"));
        Assert.False(PublicArtworkUrl.Valid("https://shared.akamai.steamstatic.com/apps/100/logo.png?redirect=http://127.0.0.1"));
    }
}
