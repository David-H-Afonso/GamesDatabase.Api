using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Application.Services.Steam;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Contracts.Steam;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class SteamArtworkTests
{
    private sealed class Store : ISteamStoreService
    {
        public SteamAssetUrlsDto? Assets { get; set; }
        public SteamAppDetailsDto? Details { get; set; }
        public string? Icon { get; set; }
        public Action? OnAssets { get; set; }
        public int AssetCalls { get; private set; }
        public int DetailCalls { get; private set; }
        public int IconCalls { get; private set; }
        public Task<SteamAssetUrlsDto?> GetAssetUrlsAsync(int appId, CancellationToken cancellationToken = default) { AssetCalls++; OnAssets?.Invoke(); return Task.FromResult(Assets); }
        public Task<SteamAppDetailsDto?> GetOrCacheAppDetailsAsync(int appId) => throw new InvalidOperationException("Artwork must not populate the persistent metadata cache.");
        public Task<SteamAppDetailsDto?> GetAppDetailsAsync(int appId, CancellationToken cancellationToken = default) { DetailCalls++; return Task.FromResult(Details); }
        public Task<SteamStoreAppData?> GetAppDetailsForCountryAsync(int appId, string country, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<string?> GetCommunityIconUrlAsync(int appId, CancellationToken cancellationToken = default) { IconCalls++; return Task.FromResult(Icon); }
        public Task<SteamReviewSummaryDto?> GetReviewSummaryAsync(int appId, CancellationToken cancellationToken = default) => Task.FromResult<SteamReviewSummaryDto?>(null);
        public Task<List<SteamStoreSearchItemDto>> SearchStoreAsync(string query) => Task.FromResult(new List<SteamStoreSearchItemDto>());
        public Task<string?> GetLibraryCoverUrlAsync(int appId) => Task.FromResult(Assets?.CoverUrl);
    }

    [Fact]
    public async Task Resolved_hashed_roles_are_returned_without_changing_provider_objects_or_syncing_a_game()
    {
        var assets = new SteamAssetUrlsDto { LogoUrl = "https://shared.akamai.steamstatic.com/community_assets/images/apps/100/hash.jpg", HeroUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/content-hash/header.jpg", CoverUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/content-hash/library_600x900.jpg" };
        var store = new Store { Assets = assets };
        var result = await new SteamArtworkService(store).GetAsync(100);
        Assert.NotSame(assets, result);
        Assert.Equal(assets.HeroUrl, result!.HeroUrl);
        Assert.Equal(assets.CoverUrl, result.CoverUrl);
        Assert.Equal(assets.LogoUrl, result.LogoUrl);
        Assert.Equal(1, store.AssetCalls);
        Assert.Equal(0, store.DetailCalls);
        Assert.Equal(0, store.IconCalls);
    }

    [Fact]
    public async Task Explicit_logo_lookup_returns_distinct_AppID_verified_Steam_icon_candidates_in_order()
    {
        const string primary = "https://shared.akamai.steamstatic.com/community_assets/images/apps/100/11111111111111111111111111111111.jpg";
        const string fallback = "https://shared.akamai.steamstatic.com/community_assets/images/apps/100/22222222222222222222222222222222.jpg";
        var store = new Store { Assets = new() { LogoUrl = primary }, Icon = fallback };

        var result = await new SteamArtworkService(store).GetAsync(100, includeAlternatives: true);

        Assert.Equal(primary, result!.LogoUrl);
        Assert.Collection(result.LogoOptions!,
            option => { Assert.Equal("community-icon", option.Kind); Assert.Equal(primary, option.Url); },
            option => { Assert.Equal("store-page", option.Kind); Assert.Equal(fallback, option.Url); });
        Assert.Equal(1, store.IconCalls);
    }

    [Fact]
    public async Task Steam_icon_candidates_from_another_AppID_are_rejected()
    {
        var store = new Store
        {
            Assets = new() { LogoUrl = "https://shared.akamai.steamstatic.com/community_assets/images/apps/101/11111111111111111111111111111111.jpg" },
            Icon = "https://shared.akamai.steamstatic.com/community_assets/images/apps/101/22222222222222222222222222222222.jpg"
        };

        Assert.Null(await new SteamArtworkService(store).GetAsync(100));
    }

    [Fact]
    public async Task Missing_logo_and_hero_use_the_original_provider_fallbacks_but_do_not_mutate_cached_assets()
    {
        var assets = new SteamAssetUrlsDto { CoverUrl = "https://cdn.test/cover.jpg" };
        var icon = "https://shared.akamai.steamstatic.com/community_assets/images/apps/100/icon-hash.jpg";
        var store = new Store { Assets = assets, Icon = icon, Details = new() { HeaderImageUrl = "https://cdn.test/real-hash/header.jpg" } };
        var result = await new SteamArtworkService(store).GetAsync(100);
        Assert.Equal(icon, result!.LogoUrl);
        Assert.Equal("https://cdn.test/real-hash/header.jpg", result.HeroUrl);
        Assert.Equal(assets.CoverUrl, result.CoverUrl);
        Assert.Null(assets.LogoUrl);
        Assert.Null(assets.HeroUrl);
    }

    [Fact]
    public async Task A_cover_cannot_be_substituted_for_missing_hero_or_logo_and_urls_are_not_guessed()
    {
        var store = new Store { Assets = new() { CoverUrl = "https://cdn.test/cover.jpg" } };
        var result = await new SteamArtworkService(store).GetAsync(100);
        Assert.Null(result!.HeroUrl);
        Assert.Null(result.LogoUrl);
        Assert.Equal("https://cdn.test/cover.jpg", result.CoverUrl);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///private/image.png")]
    [InlineData("https://user:password@cdn.test/image.png")]
    [InlineData("not-a-url")]
    public async Task Unusable_or_credentialed_provider_urls_are_not_exposed_as_candidates(string url)
    {
        var store = new Store { Assets = new() { LogoUrl = url, HeroUrl = url, CoverUrl = url }, Icon = url, Details = new() { HeaderImageUrl = url } };
        Assert.Null(await new SteamArtworkService(store).GetAsync(100));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Invalid_app_ids_do_not_contact_providers(int id)
    {
        var store = new Store();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new SteamArtworkService(store).GetAsync(id));
        Assert.Equal(0, store.AssetCalls);
    }

    [Fact]
    public async Task Cancellation_prevents_fallback_requests()
    {
        using var cancellation = new CancellationTokenSource();
        var store = new Store { OnAssets = cancellation.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SteamArtworkService(store).GetAsync(100, cancellation.Token));
        Assert.Equal(0, store.IconCalls);
        Assert.Equal(0, store.DetailCalls);
    }
}

public sealed class SteamArtworkEndpointTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private sealed class Artwork : ISteamArtworkService
    {
        public int Calls { get; private set; }
        public bool LastIncludeAlternatives { get; private set; }
        public Task<SteamAssetUrlsDto?> GetAsync(int appId, CancellationToken cancellationToken = default, string? preferredRole = null, bool includeAlternatives = false)
        {
            Calls++;
            LastIncludeAlternatives = includeAlternatives;
            return Task.FromResult<SteamAssetUrlsDto?>(new()
            {
                HeroUrl = "https://cdn.test/content-hash/header.jpg",
                HeroOptions = [new("store", "https://cdn.test/content-hash/header.jpg"), new("panorama", "https://cdn.test/content-hash/library_hero_2x.jpg")],
            });
        }
    }

    [Fact]
    public async Task Candidate_endpoint_is_authenticated_read_only_and_non_cacheable()
    {
        var artwork = new Artwork();
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => { services.RemoveAll<ISteamArtworkService>(); services.AddSingleton<ISteamArtworkService>(artwork); }));
        var client = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/steam/app/100/artwork")).StatusCode);
        Assert.Equal(0, artwork.Calls);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync("HouseholdUserA"));
        var response = await client.GetAsync("/api/steam/app/100/artwork");
        response.EnsureSuccessStatusCode();
        var assets = (await response.Content.ReadFromJsonAsync<SteamAssetUrlsDto>())!;
        Assert.Equal("https://cdn.test/content-hash/header.jpg", assets.HeroUrl);
        Assert.Collection(assets.HeroOptions!, option => Assert.Equal("store", option.Kind), option => Assert.Equal("panorama", option.Kind));
        Assert.True(response.Headers.CacheControl!.NoStore);
        using var logoResponse = await client.GetAsync("/api/steam/app/100/artwork?role=logo");
        logoResponse.EnsureSuccessStatusCode();
        Assert.True(artwork.LastIncludeAlternatives);
        Assert.Equal(2, artwork.Calls);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.PostAsJsonAsync("/api/steam/app/100/artwork", new { })).StatusCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task Invalid_route_ids_fail_before_provider_resolution(int id)
    {
        var artwork = new Artwork();
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => { services.RemoveAll<ISteamArtworkService>(); services.AddSingleton<ISteamArtworkService>(artwork); }));
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync("HouseholdUserA"));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/steam/app/{id}/artwork")).StatusCode);
        Assert.Equal(0, artwork.Calls);
    }
}

public sealed class SteamArtworkProviderTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
    private sealed class Clients(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class PreferredArtwork(string logo, string cover) : IGameArtworkProvider
    {
        public List<string[]> Requests { get; } = [];

        public Task<GameArtworkLookup> LookupAsync(IReadOnlyList<PublicGameMetadata> editionSources, IReadOnlyCollection<string> fields,
            CancellationToken token, bool forceRefresh = false, int? selectedLaunchBoxId = null, int? selectedSteamGridDbId = null, string? selectedProvider = null, bool includeArtworkOptions = false, IReadOnlySet<string>? selectedProviders = null, bool includeWordmarks = false)
        {
            Requests.Add(fields.Order().ToArray());
            var source = new PublicGameMetadata
            {
                Identity = new()
                {
                    Source = "launchbox",
                    Name = editionSources[0].Identity.Name,
                    LaunchBoxId = 409727,
                    Platforms = ["Windows"],
                    ReleaseYear = 2024,
                    Url = "https://gamesdb.launchbox-app.com/games/details/409727-dragon-ball-sparking-zero"
                }
            };
            if (fields.Contains("logo")) source.Fields["logo"] = logo;
            if (fields.Contains("cover")) source.Fields["cover"] = cover;
            return Task.FromResult(new GameArtworkLookup { Sources = [source] });
        }
    }

    [Theory]
    [InlineData("main_capsule_2x library_hero library_hero_2x header", "main_capsule_2x", "main_capsule_2x", "library_hero_2x")]
    [InlineData("header_2x main_capsule_2x library_hero header", "header_2x", "header_2x", "library_hero")]
    [InlineData("library_hero library_hero_2x header", "library_hero", "header", "library_hero_2x")]
    [InlineData("library_hero_2x header", "library_hero_2x", "header", "library_hero_2x")]
    [InlineData("library_hero", "library_hero", null, null)]
    [InlineData("header_2x main_capsule header", "header_2x", null, null)]
    [InlineData("main_capsule header", "main_capsule", null, null)]
    [InlineData("header", "header", null, null)]
    public async Task StoreBrowse_resolves_published_hero_options_and_keeps_other_roles_separate(
        string advertised, string expectedHero, string? storeArt, string? panorama)
    {
        const int id = 100;
        var assets = advertised.Split(' ').ToDictionary(role => role, role => $"content-hash/{role}.jpg");
        assets["asset_url_format"] = "steam/apps/100/${FILENAME}?t=12345";
        assets["library_capsule_2x"] = "cover-hash/library_600x900_2x.jpg";
        assets["library_capsule"] = "cover-hash/library_600x900.jpg";
        assets["community_icon"] = "icon-hash";

        await using var scope = factory.Services.CreateAsyncScope();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal("/IStoreBrowseService/GetItems/v1/", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { response = new { store_items = new[] { new { appid = id, assets } } } })
            });
        }));
        var store = new SteamStoreService(new Clients(http), Options.Create(new SteamSettings()), scope.ServiceProvider.GetRequiredService<GamesDbContext>(), NullLogger<SteamStoreService>.Instance);

        var result = await new SteamArtworkService(store).GetAsync(id);

        Assert.NotNull(result);
        const string cdn = "https://shared.akamai.steamstatic.com";
        string Hero(string name) => $"{cdn}/store_item_assets/steam/apps/{id}/content-hash/{name}.jpg?t=12345";
        Assert.Equal(Hero(expectedHero), result.HeroUrl);
        Assert.Equal($"{cdn}/store_item_assets/steam/apps/{id}/cover-hash/library_600x900_2x.jpg?t=12345", result.CoverUrl);
        Assert.Equal($"{cdn}/community_assets/images/apps/{id}/icon-hash.jpg", result.LogoUrl);
        if (storeArt is null || panorama is null) Assert.Null(result.HeroOptions);
        else Assert.Equal([new SteamHeroOptionDto("store", Hero(storeArt)), new("panorama", Hero(panorama))], result.HeroOptions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_event_poster_never_becomes_the_hero_and_the_usual_capsule_replaces_it_when_Steam_keeps_one(bool kept)
    {
        const string root = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/";
        var heads = 0;
        await using var scope = factory.Services.CreateAsyncScope();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            if (request.Method == HttpMethod.Head)
            {
                heads++; Assert.Equal(root + "capsule_616x353.jpg", request.RequestUri!.AbsoluteUri);
                return Task.FromResult(new HttpResponseMessage(kept ? HttpStatusCode.OK : HttpStatusCode.NotFound));
            }
            var assets = new { asset_url_format = "steam/apps/100/${FILENAME}?t=1", header_2x = "a/header_alt_assets_4_2x.jpg", header = "a/header_alt_assets_4.jpg", main_capsule_2x = "b/capsule_616x353_alt_assets_4_2x.jpg", library_hero = "library_hero.jpg", library_hero_2x = "library_hero_2x.jpg" };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { response = new { store_items = new[] { new { appid = 100, assets } } } }) });
        }));
        var store = new SteamStoreService(new Clients(http), Options.Create(new SteamSettings()), scope.ServiceProvider.GetRequiredService<GamesDbContext>(), NullLogger<SteamStoreService>.Instance);
        var result = (await store.GetAssetUrlsAsync(100))!;
        Assert.Equal(root + (kept ? "capsule_616x353.jpg" : "library_hero.jpg?t=1"), result.HeroUrl); Assert.Equal(1, heads);
        Assert.Equal([new SteamHeroOptionDto("store", root + (kept ? "capsule_616x353.jpg" : "a/header_alt_assets_4_2x.jpg?t=1")), new("panorama", root + "library_hero_2x.jpg?t=1")], result.HeroOptions);
    }

    [Fact]
    public async Task Editor_review_and_automatic_batch_share_role_specific_high_quality_artwork()
    {
        const int appId = 1790600;
        const string title = "DRAGON BALL: Sparking! ZERO";
        const string root = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/1790600/";
        const string smallHeader = root + "header.jpg?t=12345";
        const string storeHero = root + "fixture-hash/capsule_616x353_2x.jpg?t=12345";
        const string panorama = root + "library_hero_2x.jpg?t=12345";
        const string savedLogo = "https://cdn.test/selected-logo.png";
        const string savedCover = "https://cdn.test/selected-cover.jpg";
        const string detailedLogo = "https://images.launchbox-app.com/11111111-1111-4111-8111-111111111111.png";
        const string detailedCover = "https://images.launchbox-app.com/22222222-2222-4222-8222-222222222222.jpg";
        var artwork = new PreferredArtwork(detailedLogo, detailedCover);
        using var upstream = new HttpClient(new Handler((request, _) =>
        {
            var content = request.RequestUri!.AbsolutePath switch
            {
                "/api/appdetails" => JsonContent.Create(new Dictionary<int, object>
                {
                    [appId] = new { success = true, data = new { name = title, developers = new[] { "Fixture studio" }, release_date = new { date = "10 Oct, 2024" }, metacritic = new { score = 93 }, header_image = smallHeader } }
                }),
                "/IStoreBrowseService/GetItems/v1/" => JsonContent.Create(new
                {
                    response = new
                    {
                        store_items = new[] { new { appid = appId, assets = new
                    {
                        asset_url_format = "steam/apps/1790600/${FILENAME}?t=12345", header = "header.jpg",
                        main_capsule_2x = "fixture-hash/capsule_616x353_2x.jpg", library_hero = "library_hero.jpg",
                        library_hero_2x = "library_hero_2x.jpg", library_capsule_2x = "library_600x900_2x.jpg", community_icon = "fixture-icon"
                    } } }
                    }
                }),
                _ => throw new InvalidOperationException("Unexpected request outside the synthetic Steam fixture.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }));
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(new Clients(upstream));
            services.RemoveAll<IGameArtworkProvider>();
            services.AddSingleton<IGameArtworkProvider>(artwork);
        }));
        using var client = host.CreateClient();
        using var batchClient = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync("HouseholdUserA"));
        batchClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync("HouseholdUserB"));
        var reviewId = factory.UserAGameId;
        var batchId = factory.UserBGameId;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            foreach (var game in await db.Games.Where(game => game.Id == reviewId || game.Id == batchId).ToListAsync())
            {
                game.Name = title;
                game.SteamAppId = appId;
                game.Released = "2024-10-10";
                game.Developer = "Fixture studio";
                game.Logo = game.Id == reviewId ? savedLogo : null;
                game.Cover = game.Id == reviewId ? savedCover : null;
                game.Hero = game.Id == reviewId ? smallHeader : null;
                game.Critic = 81;
                game.CriticProvider = "OpenCritic";
                game.Story = 20;
                game.Completion = 43;
                game.Comment = "Keep fixture notes";
                game.ManualPlaytimeMinutes = 145;
                game.Favorite = true;
            }
            await db.SaveChangesAsync();
        }

        var options = await client.GetFromJsonAsync<SteamAssetUrlsDto>($"/api/steam/app/{appId}/artwork");
        Assert.Equal(storeHero, options!.HeroUrl);
        Assert.Collection(options.HeroOptions!, option => Assert.Equal(storeHero, option.Url), option => Assert.Equal(panorama, option.Url));

        var route = $"/api/games/{reviewId}/metadata";
        using var fill = await client.PostAsJsonAsync($"{route}/preview", new GameMetadataLookupRequest { ReviewVersion = 2 });
        fill.EnsureSuccessStatusCode();
        Assert.DoesNotContain((await fill.Content.ReadFromJsonAsync<GameMetadataPreviewDto>())!.Fields, field => field.Field is "logo" or "cover" or "hero");
        Assert.Empty(artwork.Requests);

        var logo = (await client.GetFromJsonAsync<SteamAssetUrlsDto>($"/api/steam/app/{appId}/artwork?role=logo"))!;
        Assert.Equal($"https://shared.akamai.steamstatic.com/community_assets/images/apps/{appId}/fixture-icon.jpg", logo.LogoUrl);
        Assert.Equal(options.CoverUrl, logo.CoverUrl);
        var cover = (await client.GetFromJsonAsync<SteamAssetUrlsDto>($"/api/steam/app/{appId}/artwork?role=cover"))!;
        Assert.Equal(options.CoverUrl, cover.CoverUrl);
        Assert.Equal(options.LogoUrl, cover.LogoUrl);
        Assert.Empty(artwork.Requests);

        using var replace = await client.PostAsJsonAsync($"{route}/preview", new GameMetadataLookupRequest { ReviewVersion = 2, Overwrite = true });
        replace.EnsureSuccessStatusCode();
        var preview = (await replace.Content.ReadFromJsonAsync<GameMetadataPreviewDto>())!;
        var proposed = Assert.Single(preview.Fields, field => field.Field == "hero");
        Assert.Equal(smallHeader, proposed.Current.GetString());
        Assert.Equal(storeHero, proposed.Value.GetString());
        Assert.Equal("steam", proposed.Source);
        var suggestedLogo = Assert.Single(preview.Fields, field => field.Field == "logo");
        Assert.Equal(detailedLogo, suggestedLogo.Value.GetString());
        Assert.Equal("launchbox", suggestedLogo.Source);
        var suggestedCover = Assert.Single(preview.Fields, field => field.Field == "cover");
        Assert.Equal(detailedCover, suggestedCover.Value.GetString());
        Assert.Equal("launchbox", suggestedCover.Source);
        Assert.Collection(artwork.Requests, request => Assert.Equal(new[] { "cover", "logo" }, request.Order(StringComparer.Ordinal)));
        Assert.Equal(smallHeader, (await client.GetFromJsonAsync<GameDto>($"/api/games/{reviewId}"))!.Hero);

        using var apply = await client.PostAsJsonAsync($"{route}/apply", new GameMetadataApplyRequest { Token = preview.Token!, Fields = ["hero"] });
        apply.EnsureSuccessStatusCode();
        var receipt = (await apply.Content.ReadFromJsonAsync<GameMetadataApplyDto>())!;
        Assert.Equal("hero", Assert.Single(receipt.AppliedFields));

        const string jobsRoute = "/api/metadata-autofill/jobs";
        using var start = await batchClient.PostAsJsonAsync(jobsRoute, new MetadataAutofillStartRequest { ClientRequestId = Guid.NewGuid(), GameIds = [batchId] });
        Assert.Equal(HttpStatusCode.Accepted, start.StatusCode);
        var job = (await start.Content.ReadFromJsonAsync<MetadataAutofillJobDto>())!;
        await using (var worker = host.Services.CreateAsyncScope())
            Assert.True(await worker.ServiceProvider.GetRequiredService<IMetadataAutofillJobService>().ProcessNextAsync("steam-artwork-fixture"));
        var completed = (await batchClient.GetFromJsonAsync<MetadataAutofillJobDto>($"{jobsRoute}/{job.Id}"))!;
        Assert.Equal("completed", completed.State);
        Assert.Equal(new[] { "cover", "hero", "logo" }, Assert.Single(completed.Items).AppliedFields.Order());
        var batchGame = (await batchClient.GetFromJsonAsync<GameDto>($"/api/games/{batchId}"))!;
        Assert.Equal(savedLogo, receipt.Game.Logo);
        Assert.Equal(savedCover, receipt.Game.Cover);
        Assert.Equal(detailedLogo, batchGame.Logo);
        Assert.Equal(detailedCover, batchGame.Cover);

        Assert.All(new[] { receipt.Game, batchGame }, game =>
        {
            Assert.Equal(storeHero, game.Hero);
            Assert.Equal(appId, game.SteamAppId);
            Assert.Equal(81, game.Critic);
            Assert.Equal("OpenCritic", game.CriticProvider);
            Assert.Equal("Keep fixture notes", game.Comment);
            Assert.Equal(145, game.ManualPlaytimeMinutes);
            Assert.True(game.Favorite);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Even_header_fallback_does_not_read_or_write_the_persistent_metadata_cache_or_games(bool existingCache)
    {
        await factory.EnsureSeededAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var id = existingCache ? 111222 : 111223;
        if (existingCache)
        {
            db.SteamAppCaches.Add(new() { AppId = id, Name = "Keep original cached metadata", HeaderImageUrl = "https://cdn.test/cached.jpg", LastFetched = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var beforeCache = JsonSerializer.Serialize(await db.SteamAppCaches.AsNoTracking().OrderBy(item => item.AppId).ToListAsync());
        var beforeGames = JsonSerializer.Serialize(await db.Games.AsNoTracking().OrderBy(game => game.Id).ToListAsync());
        using var http = new HttpClient(new Handler((request, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = request.RequestUri!.AbsolutePath.Contains("appdetails")
                ? JsonContent.Create(new Dictionary<string, object> { [id.ToString()] = new { success = true, data = new { name = "Fresh provider name", header_image = "https://cdn.test/fresh-hash/header.jpg" } } })
                : new StringContent("{}")
        })));
        var store = new SteamStoreService(new Clients(http), Options.Create(new SteamSettings()), db, NullLogger<SteamStoreService>.Instance);
        var result = await new SteamArtworkService(store).GetAsync(id);
        Assert.Equal("https://cdn.test/fresh-hash/header.jpg", result!.HeroUrl);
        Assert.Null(result.CoverUrl);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(beforeCache, JsonSerializer.Serialize(await db.SteamAppCaches.AsNoTracking().OrderBy(item => item.AppId).ToListAsync()));
        Assert.Equal(beforeGames, JsonSerializer.Serialize(await db.Games.AsNoTracking().OrderBy(game => game.Id).ToListAsync()));
    }

    [Theory]
    [InlineData("assets")]
    [InlineData("icon")]
    [InlineData("metadata")]
    public async Task Request_cancellation_reaches_the_provider_HTTP_request(string method)
    {
        await factory.EnsureSeededAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Handler(async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var store = new SteamStoreService(new Clients(http), Options.Create(new SteamSettings()), scope.ServiceProvider.GetRequiredService<GamesDbContext>(), NullLogger<SteamStoreService>.Instance);
        Task request = method switch
        {
            "assets" => store.GetAssetUrlsAsync(100, cancellation.Token),
            "icon" => store.GetCommunityIconUrlAsync(100, cancellation.Token),
            _ => store.GetAppDetailsAsync(100, cancellation.Token)
        };
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
    }
}

public sealed class SteamAppIdEditorIntegrationTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    [Theory]
    [InlineData("same")]
    [InlineData("comment")]
    [InlineData("different")]
    [InlineData("unlink")]
    public async Task Only_a_saved_different_App_ID_invalidates_Steam_cache_while_preserving_personal_fields_and_artwork(string change)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync("HouseholdUserA"));
        int id;
        var syncedAt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var owner = await db.Games.AsNoTracking().SingleAsync(game => game.Id == factory.UserAGameId);
            var game = new Game
            {
                UserId = owner.UserId,
                StatusId = owner.StatusId,
                Name = $"Editor-{change}",
                SteamAppId = 100,
                SteamPlaytimeForever = 600,
                SteamPlaytime2Weeks = 30,
                SteamLastSynced = syncedAt,
                SteamCompletionPreserved = true,
                SteamAchievementsSource = "sets",
                SteamAchievementsSyncedAt = syncedAt,
                SteamAchievementsLastError = "network",
                SteamAchievementSchemaVersion = 2,
                SteamAchievementSchemaHash = 123,
                ManualPlaytimeMinutes = 0,
                IsManuallyCompleted = true,
                Favorite = true,
                Comment = "Personal note",
                Released = "2020-01-01",
                Started = "2021-01-01",
                Finished = "2021-03-01",
                Logo = "https://cdn.test/logo.jpg",
                Hero = "https://cdn.test/hero.jpg",
                Cover = "https://cdn.test/cover.jpg"
            };
            db.Games.Add(game); await db.SaveChangesAsync(); id = game.Id;
            db.SteamAchievements.Add(new() { UserId = game.UserId, GameId = id, SteamAppId = 100, ApiName = $"KEEP_UNLOCK_{change}", Achieved = true });
            await db.SaveChangesAsync();
        }
        var patch = change == "comment" ? new Dictionary<string, object?> { ["comment"] = "Updated note" }
            : new Dictionary<string, object?> { ["steamAppId"] = change == "unlink" ? null : change == "same" ? 100 : 200 };
        (await client.PutAsJsonAsync($"/api/games/{id}", patch)).EnsureSuccessStatusCode();
        await using var after = factory.Services.CreateAsyncScope();
        var context = after.ServiceProvider.GetRequiredService<GamesDbContext>();
        var saved = await context.Games.AsNoTracking().SingleAsync(game => game.Id == id);
        var changed = change is "different" or "unlink";
        Assert.Equal(changed ? (int?)null : 600, saved.SteamPlaytimeForever);
        Assert.Equal(changed ? (int?)null : 30, saved.SteamPlaytime2Weeks);
        Assert.Equal(changed ? (DateTime?)null : syncedAt, saved.SteamLastSynced);
        Assert.Equal(!changed, saved.SteamCompletionPreserved);
        Assert.Equal(changed ? null : "sets", saved.SteamAchievementsSource);
        Assert.Equal(changed ? (DateTime?)null : syncedAt, saved.SteamAchievementsSyncedAt);
        Assert.Equal(changed ? null : "network", saved.SteamAchievementsLastError);
        Assert.Equal(changed ? (int?)null : 2, saved.SteamAchievementSchemaVersion);
        Assert.Equal(changed ? (long?)null : 123, saved.SteamAchievementSchemaHash);
        Assert.Equal(0, saved.ManualPlaytimeMinutes); Assert.True(saved.IsManuallyCompleted); Assert.True(saved.Favorite);
        Assert.Equal(change == "comment" ? "Updated note" : "Personal note", saved.Comment);
        Assert.Equal("2020-01-01", saved.Released); Assert.Equal("2021-01-01", saved.Started); Assert.Equal("2021-03-01", saved.Finished);
        Assert.Equal("https://cdn.test/logo.jpg", saved.Logo); Assert.Equal("https://cdn.test/hero.jpg", saved.Hero); Assert.Equal("https://cdn.test/cover.jpg", saved.Cover);
        Assert.Equal(1, await context.SteamAchievements.CountAsync(achievement => achievement.GameId == id && achievement.Achieved));
    }
}
