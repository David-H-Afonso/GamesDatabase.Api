using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Contracts.Steam;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using GamesDatabase.Sources;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using OtherLibraries;
using TestSources;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class WishlistSourcesTests
{
    [Fact]
    public async Task Missing_directory_is_empty_and_sources_endpoint_requires_authentication()
    {
        var registry = new WishlistSourceRegistry(new ConfigurationBuilder().Build(), NullLogger<WishlistSourceRegistry>.Instance);
        Assert.Empty(registry.Sources);
        using var factory = new GamesDatabaseApiFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/steam/wishlist/sources")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/steam/wishlist/link-schemes")).StatusCode);
    }

    [Fact]
    public void Link_policy_defaults_to_https_and_only_enables_configured_safe_schemes()
    {
        var defaults = new WishlistLinkPolicy(new ConfigurationBuilder().Build());
        Assert.Equal(["https"], defaults.AllowedSchemes);
        Assert.True(defaults.ValidHref("https://example.test/game"));
        Assert.False(defaults.ValidHref("opaque://open/1"));
        Assert.False(defaults.ValidHref("steam://run/620"));
        Assert.False(defaults.ValidHref("vscode://file/c:/game"));
        Assert.False(defaults.ValidHref("ms-settings:display"));
        Assert.False(defaults.ValidHref("javascript:alert(1)"));
        Assert.False(defaults.ValidHref("http://example.test/"));

        var configured = new WishlistLinkPolicy(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Wishlist:Links:AllowedSchemes:0"] = "opaque",
            ["Wishlist:Links:AllowedSchemes:1"] = "steam",
            ["Wishlist:Links:AllowedSchemes:2"] = "VScode",
            ["Wishlist:Links:AllowedSchemes:3"] = "vscode",
            ["Wishlist:Links:AllowedSchemes:4"] = "javascript",
            ["Wishlist:Links:AllowedSchemes:5"] = "file",
            ["Wishlist:Links:AllowedSchemes:6"] = "data",
            ["Wishlist:Links:AllowedSchemes:7"] = "http",
            ["Wishlist:Links:AllowedSchemes:8"] = "vbscript",
            ["Wishlist:Links:AllowedSchemes:9"] = "blob"
        }).Build());
        Assert.Equal(["https", "opaque", "steam", "vscode"], configured.AllowedSchemes);
        Assert.True(configured.ValidHref("opaque://open/42?part=1"));
        Assert.True(configured.ValidHref("steam://run/620"));
        Assert.True(configured.ValidHref("vscode://file/c:/game"));
        foreach (var forbidden in new[] { "javascript:alert(1)", "file:///etc/passwd", "data:text/plain,hello", "http://example.test/", "vbscript:msgbox(1)", "blob:https://example.test/1" })
            Assert.False(configured.ValidHref(forbidden), forbidden);
        Assert.False(configured.ValidHref("opaque://open/1 with space"));

        var single = new WishlistLinkPolicy(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Wishlist:Links:AllowedSchemes"] = "steam, vscode"
        }).Build());
        Assert.Equal(["https", "steam", "vscode"], single.AllowedSchemes);
    }

    [Fact]
    public async Task Registry_hides_disabled_module_links_and_rejects_forbidden_links_even_if_configured()
    {
        using var modules = new Modules();
        modules.Test("links", "with-links", "links");
        modules.Test("bad", "bad-link", "bad-link");
        var query = new WishlistSourceQuery(1, "Game", null, false);
        var defaults = new WishlistSourceRegistry(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Sources:Directory"] = modules.Path }).Build(), NullLogger<WishlistSourceRegistry>.Instance);
        var defaultFound = await defaults.FindAsync("with-links", query, default);
        Assert.Equal("found", defaultFound.Status);
        Assert.Equal("https://example.test/game", Assert.Single(defaultFound.Links!).Href);
        Assert.Equal("unavailable", (await defaults.FindAsync("bad-link", query, default)).Status);

        var configured = new WishlistSourceRegistry(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sources:Directory"] = modules.Path,
            ["Wishlist:Links:AllowedSchemes:0"] = "opaque",
            ["Wishlist:Links:AllowedSchemes:1"] = "javascript"
        }).Build(), NullLogger<WishlistSourceRegistry>.Instance);
        var links = (await configured.FindAsync("with-links", query, default)).Links!;
        Assert.Equal(["page", "download"], links.Select(link => link.Id));
        Assert.Equal("opaque://open/42?part=1", links[1].Href);
        Assert.Equal("unavailable", (await configured.FindAsync("bad-link", query, default)).Status);
    }

    [Fact]
    public async Task Link_schemes_endpoint_lists_https_and_configured_schemes_for_the_owner()
    {
        using var factory = new GamesDatabaseApiFactory();
        await factory.EnsureSeededAsync();
        await using var app = factory.WithWebHostBuilder(builder => builder.UseSetting("Wishlist:Links:AllowedSchemes:0", "opaque"));
        using var owner = app.CreateClient();
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync("HouseholdUserA"));
        Assert.Equal(["https", "opaque"], await owner.GetFromJsonAsync<List<string>>("/api/steam/wishlist/link-schemes"));
    }

    [Fact]
    public async Task Registry_rejects_bad_modules_and_bounds_failures()
    {
        using var modules = new Modules();
        modules.Test("01-good", "valid-id", "ok");
        modules.Test("02-duplicate", "valid-id", "ok");
        modules.Test("03-invalid", "BAD", "ok");
        modules.Test("04-throw", "throws", "throw");
        modules.Test("05-hang", "hangs", "hang");
        modules.Test("06-http", "bad-url", "http");
        modules.Test("07-large", "large-text", "large");
        modules.Test("08-links", "with-links", "links");
        modules.Test("09-bad-link", "bad-link", "bad-link");
        var absent = Directory.CreateDirectory(Path.Combine(modules.Path, "10-absent")).FullName;
        File.WriteAllText(Path.Combine(absent, "module.json"), """{"assembly":"missing.dll"}""");
        var registry = modules.Registry();
        Assert.Equal(7, registry.Sources.Count);
        var query = new WishlistSourceQuery(1, "Game", null, false);
        Assert.Equal("found", (await registry.FindAsync("valid-id", query, default)).Status);
        foreach (var id in new[] { "throws", "hangs", "bad-url", "bad-link" })
        {
            for (var i = 0; i < 4; i++)
                Assert.Equal("unavailable", (await registry.FindAsync(id, query, default)).Status);
        }
        Assert.Equal(120, (await registry.FindAsync("large-text", query, default)).Size!.Length);
        var links = (await registry.FindAsync("with-links", query, default)).Links!;
        Assert.Equal(("page", "https://example.test/game"), (Assert.Single(links).Id, links[0].Href));
    }

    [Fact]
    public async Task Compiled_example_is_loaded_for_the_owner_and_processed_by_the_server()
    {
        using var modules = new Modules();
        modules.Example();
        modules.Test("throw", "throws", "throw");
        modules.Test("hang", "hangs", "hang");
        modules.Test("http", "bad-url", "http");
        modules.Test("large", "large-text", "large");
        using var factory = new GamesDatabaseApiFactory();
        await factory.EnsureSeededAsync();
        await using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Sources:Directory", modules.Path);
            builder.UseSetting("Sources:TimeoutMilliseconds", "40");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISteamStoreService>();
                services.AddSingleton<ISteamStoreService>(new Store());
            });
        });
        using var owner = app.CreateClient();
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync("HouseholdUserA"));
        using var other = app.CreateClient();
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync("HouseholdUserB"));
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var user = await db.Users.SingleAsync(x => x.Username == "HouseholdUserA");
            user.SteamId = "76561198000000001";
            db.SteamWishlistItems.Add(new SteamWishlistItem { UserId = user.Id, SteamAppId = 620, Name = "Game 620" });
            await db.SaveChangesAsync();
        }
        Assert.Equal(5, (await owner.GetFromJsonAsync<List<WishlistSourceInfo>>("/api/steam/wishlist/sources"))!.Count);
        var started = await owner.PostAsJsonAsync("/api/steam/wishlist/analysis-jobs",
            new SteamWishlistAnalysisStartRequest { ClientRequestId = Guid.NewGuid(), BrowserSources = true });
        started.EnsureSuccessStatusCode();
        var job = (await started.Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>())!;
        await using (var scope = app.Services.CreateAsyncScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<ISteamWishlistAnalysisJobService>().ProcessNextAsync("test"));
        var current = (await owner.GetFromJsonAsync<SteamWishlistAnalysisJobDto>($"/api/steam/wishlist/analysis-jobs/{job.Id}"))!;
        var source = Assert.Single(current.Items).Sources!["other-libraries"];
        Assert.Equal(("ok", "owned", "12 GB", true), (source.Status, source.BadgeId, source.Size, source.AlreadyAvailable));
        Assert.All(new[] { "throws", "hangs", "bad-url" },
            id => Assert.Equal("unavailable", current.Items[0].Sources![id].Status));
        Assert.Equal(120, current.Items[0].Sources!["large-text"].Size!.Length);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var userId = await db.Users.Where(x => x.Username == "HouseholdUserA").Select(x => x.Id).SingleAsync();
            var jobs = scope.ServiceProvider.GetRequiredService<SteamWishlistAnalysisJobService>();
            var task = (await jobs.ClaimBrowserAsync(userId, job.Id, default, "akp"))!;
            Assert.True(await jobs.ReportBrowserAsync(userId, job.Id,
                new(task.Lease, new() { Status = "unknown", Reason = "noExactMatch" }), default));
        }
        current = (await owner.GetFromJsonAsync<SteamWishlistAnalysisJobDto>($"/api/steam/wishlist/analysis-jobs/{job.Id}"))!;
        Assert.Equal("completedPartial", current.State);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/steam/wishlist/analysis-jobs/{job.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsJsonAsync("/api/steam/wishlist/620/source-override",
            new SteamWishlistSourceOverride("ES", "other-libraries", "found", "https://example.test/game"))).StatusCode);
        Assert.Empty((await other.GetFromJsonAsync<List<SteamWishlistAnalysisItemDto>>("/api/steam/wishlist/observations?country=ES"))!);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync("/api/steam/wishlist/620/source-override",
            new SteamWishlistSourceOverride("ES", "other-libraries", "found", "http://example.test/game"))).StatusCode);
        (await owner.PutAsJsonAsync("/api/steam/wishlist/620/source-override",
            new SteamWishlistSourceOverride("ES", "other-libraries", "found", "https://different.example/game"))).EnsureSuccessStatusCode();
        var observations = (await owner.GetFromJsonAsync<List<SteamWishlistAnalysisItemDto>>("/api/steam/wishlist/observations?country=ES"))!;
        Assert.Equal("https://different.example/game", observations.Single(x => x.AppId == 620).Sources!["other-libraries"].SourceUrl);
        (await owner.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Source = "steam-browser", AnalysisCountry = "ES",
            Items = [new()
            {
                AppId = 621, Name = "Another game",
                Sources = new()
                {
                    ["other-libraries"] = new() { Status = "ok", CheckedAt = DateTime.UtcNow.AddMinutes(-1),
                        SourceUrl = "https://other.example/game", BadgeId = "owned", Size = "7 GB", AlreadyAvailable = true,
                        Links = [
                            new() { Id = "part-1", LabelEs = "Descargar", LabelEn = "Download", Href = "https://other.example/part-1" },
                            new() { Id = "part-2", LabelEs = "Abrir", LabelEn = "Open", Href = "opaque://open/7" },
                            new() { Id = "bad", LabelEs = "Malo", LabelEn = "Bad", Href = "javascript:alert(1)" }
                        ] },
                    ["old-source"] = new() { Status = "ok", CheckedAt = DateTime.UtcNow.AddMinutes(-1) }
                }
            }]
        })).EnsureSuccessStatusCode();
        observations = (await owner.GetFromJsonAsync<List<SteamWishlistAnalysisItemDto>>("/api/steam/wishlist/observations?country=ES"))!;
        var imported = observations.Single(x => x.AppId == 621).Sources!;
        Assert.True(imported["other-libraries"].AlreadyAvailable);
        Assert.Equal("https://other.example/part-1", Assert.Single(imported["other-libraries"].Links!).Href);
        Assert.False(imported.ContainsKey("old-source"));
        (await owner.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Source = "steam-browser", AnalysisCountry = "ES",
            Items = [new()
            {
                AppId = 622, Name = "Unsafe link",
                Sources = new()
                {
                    ["other-libraries"] = new() { Status = "ok", CheckedAt = DateTime.UtcNow.AddMinutes(-1),
                        Links = [new() { Id = "bad", LabelEs = "Malo", LabelEn = "Bad", Href = "javascript:alert(1)" }] }
                }
            }]
        })).EnsureSuccessStatusCode();
        observations = (await owner.GetFromJsonAsync<List<SteamWishlistAnalysisItemDto>>("/api/steam/wishlist/observations?country=ES"))!;
        var unsafeImport = observations.Single(x => x.AppId == 622).Sources!["other-libraries"];
        Assert.Null(unsafeImport.Links);
    }

    [Fact]
    public async Task Saved_links_follow_the_current_policy_and_import_never_restores_non_https_links()
    {
        using var modules = new Modules();
        modules.Test("old", "old-source", "ok");
        using var factory = new GamesDatabaseApiFactory();
        await factory.EnsureSeededAsync();
        await using var defaultApp = factory.WithWebHostBuilder(builder => builder.UseSetting("Sources:Directory", modules.Path));
        using var owner = defaultApp.CreateClient();
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync("HouseholdUserA"));
        var id = Guid.NewGuid();
        await using (var scope = defaultApp.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var user = await db.Users.SingleAsync(x => x.Username == "HouseholdUserA");
            user.SteamId = "76561198000000001";
            db.SteamWishlistItems.Add(new SteamWishlistItem { UserId = user.Id, SteamAppId = 620, Name = "Game" });
            db.SteamWishlistAnalysisJobs.Add(new SteamWishlistAnalysisJob
            {
                Id = id, UserId = user.Id, ActiveUserId = null, ClientRequestId = Guid.NewGuid(),
                RequestHash = "saved-links", Country = "ES", State = "completed", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                FinishedAt = DateTime.UtcNow,
                ItemsJson = """[{"appId":620,"name":"Game","status":"ok","sources":{"old-source":{"status":"ok","checkedAt":"2026-01-01T00:00:00Z","links":[{"id":"page","labelEs":"Página","labelEn":"Page","href":"https://example.test/page"},{"id":"app","labelEs":"App","labelEn":"App","href":"opaque://open/7"},{"id":"steam","labelEs":"Steam","labelEn":"Steam","href":"steam://run/620"},{"id":"bad","labelEs":"Mal","labelEn":"Bad","href":"javascript:alert(1)"}]}}}]"""
            });
            await db.SaveChangesAsync();
        }
        Assert.Equal(["page"], (await owner.GetFromJsonAsync<List<SteamWishlistAnalysisItemDto>>("/api/steam/wishlist/observations?country=ES"))!.Single().Sources!["old-source"].Links!.Select(link => link.Id));
        var job = await owner.GetFromJsonAsync<SteamWishlistAnalysisJobDto>($"/api/steam/wishlist/analysis-jobs/{id}");
        Assert.Equal(["page"], job!.Items.Single().Sources!["old-source"].Links!.Select(link => link.Id));

        await using var configured = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Sources:Directory", modules.Path);
            builder.UseSetting("Wishlist:Links:AllowedSchemes:0", "opaque");
            builder.UseSetting("Wishlist:Links:AllowedSchemes:1", "steam");
            builder.UseSetting("Wishlist:Links:AllowedSchemes:2", "javascript");
        });
        using var configuredOwner = configured.CreateClient();
        configuredOwner.DefaultRequestHeaders.Authorization = owner.DefaultRequestHeaders.Authorization;
        var configuredLinks = (await configuredOwner.GetFromJsonAsync<List<SteamWishlistAnalysisItemDto>>("/api/steam/wishlist/observations?country=ES"))!
            .Single().Sources!["old-source"].Links!.Select(link => link.Id).ToArray();
        Assert.Equal(["page", "app", "steam"], configuredLinks);
        (await configuredOwner.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Source = "steam-browser", AnalysisCountry = "ES",
            Items = [new()
            {
                AppId = 621, Name = "Imported",
                Sources = new()
                {
                    ["old-source"] = new() { Status = "ok", CheckedAt = DateTime.UtcNow.AddMinutes(-1),
                        Links = [
                            new() { Id = "page", LabelEs = "Página", LabelEn = "Page", Href = "https://example.test/page" },
                            new() { Id = "app", LabelEs = "App", LabelEn = "App", Href = "opaque://open/7" },
                            new() { Id = "steam", LabelEs = "Steam", LabelEn = "Steam", Href = "steam://run/620" }
                        ] }
                }
            }]
        })).EnsureSuccessStatusCode();
        var imported = (await configuredOwner.GetFromJsonAsync<List<SteamWishlistAnalysisItemDto>>("/api/steam/wishlist/observations?country=ES"))!
            .Single(item => item.AppId == 621).Sources!["old-source"];
        Assert.Equal("https://example.test/page", Assert.Single(imported.Links!).Href);
    }

    [Fact]
    public async Task Unknown_observation_and_decision_fields_survive_rewrite_and_reappear_when_loaded()
    {
        using var empty = new Modules();
        using var loaded = new Modules();
        loaded.Test("old", "old-source", "ok");
        using var factory = new GamesDatabaseApiFactory();
        await factory.EnsureSeededAsync();
        await using var app = factory.WithWebHostBuilder(builder => builder.UseSetting("Sources:Directory", empty.Path));
        using var owner = app.CreateClient();
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync("HouseholdUserA"));
        var id = Guid.NewGuid();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var user = await db.Users.SingleAsync(x => x.Username == "HouseholdUserA");
            db.SteamWishlistItems.Add(new SteamWishlistItem
            {
                UserId = user.Id, SteamAppId = 620, Name = "Game",
                DecisionJson = """{"action":"wait","country":"ES","futureDecision":{"value":42}}"""
            });
            db.SteamWishlistAnalysisJobs.Add(new SteamWishlistAnalysisJob
            {
                Id = id, UserId = user.Id, ActiveUserId = user.Id, ClientRequestId = Guid.NewGuid(),
                RequestHash = "test", Country = "ES", State = "queued", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                ItemsJson = """[{"appId":620,"name":"Game","status":"pending","sources":{"old-source":{"status":"ok","checkedAt":"2026-01-01T00:00:00Z","futureObservation":{"value":42}}}}]"""
            });
            await db.SaveChangesAsync();
        }
        var before = await owner.GetStringAsync($"/api/steam/wishlist/analysis-jobs/{id}");
        Assert.DoesNotContain("old-source", before);
        Assert.DoesNotContain("futureObservation", before);
        Assert.DoesNotContain("futureDecision", await owner.GetStringAsync("/api/steam/wishlist"));
        (await owner.DeleteAsync($"/api/steam/wishlist/analysis-jobs/{id}")).EnsureSuccessStatusCode();
        (await owner.PutAsJsonAsync("/api/steam/wishlist/620/decision",
            new { action = "wait", country = "ES", alternative = "unknown" })).EnsureSuccessStatusCode();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            Assert.Contains("futureObservation", (await db.SteamWishlistAnalysisJobs.SingleAsync(x => x.Id == id)).ItemsJson);
            Assert.Contains("futureDecision", (await db.SteamWishlistItems.SingleAsync(x => x.SteamAppId == 620)).DecisionJson);
        }
        await using var second = factory.WithWebHostBuilder(builder => builder.UseSetting("Sources:Directory", loaded.Path));
        using var reader = second.CreateClient();
        reader.DefaultRequestHeaders.Authorization = owner.DefaultRequestHeaders.Authorization;
        var after = await reader.GetStringAsync($"/api/steam/wishlist/analysis-jobs/{id}");
        Assert.Contains("old-source", after);
        Assert.DoesNotContain("futureObservation", after);
    }

    private sealed class Modules : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("gdb-modules-").FullName;
        public WishlistSourceRegistry Registry() => new(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Sources:Directory"] = Path, ["Sources:TimeoutMilliseconds"] = "40" }).Build(),
            NullLogger<WishlistSourceRegistry>.Instance);
        public void Example()
        {
            var folder = Copy("example", typeof(OtherLibrariesSource).Assembly.Location);
            File.WriteAllText(System.IO.Path.Combine(folder, "games.json"), """[{"appId":620,"name":"Game 620","store":"Library","size":"12 GB","url":"https://example.test/game"}]""");
        }
        public void Test(string folder, string id, string mode)
        {
            var target = Copy(folder, typeof(TestSource).Assembly.Location);
            File.WriteAllText(System.IO.Path.Combine(target, "settings.json"), JsonSerializer.Serialize(new { id, mode }));
        }
        private string Copy(string name, string assembly)
        {
            var folder = Directory.CreateDirectory(System.IO.Path.Combine(Path, name)).FullName;
            var file = System.IO.Path.GetFileName(assembly);
            File.Copy(assembly, System.IO.Path.Combine(folder, file));
            File.WriteAllText(System.IO.Path.Combine(folder, "module.json"), JsonSerializer.Serialize(new { assembly = file }));
            return folder;
        }
        public void Dispose()
        {
            try { Directory.Delete(Path, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class Store : ISteamStoreService
    {
        public Task<SteamStoreAppData?> GetAppDetailsForCountryAsync(int appId, string country, CancellationToken cancellationToken = default) =>
            Task.FromResult<SteamStoreAppData?>(new() { Name = "Game 620", Type = "game", IsFree = true, ReleaseDate = new() { ComingSoon = true } });
        public Task<SteamAppDetailsDto?> GetOrCacheAppDetailsAsync(int appId) => throw new NotSupportedException();
        public Task<SteamAppDetailsDto?> GetAppDetailsAsync(int appId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SteamReviewSummaryDto?> GetReviewSummaryAsync(int appId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<List<SteamStoreSearchItemDto>> SearchStoreAsync(string query) => throw new NotSupportedException();
        public Task<string?> GetCommunityIconUrlAsync(int appId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> GetLibraryCoverUrlAsync(int appId) => throw new NotSupportedException();
        public Task<string?> GetAssetUrlsAsync(int appId) => throw new NotSupportedException();
        public Task<SteamAssetUrlsDto?> GetAssetUrlsAsync(int appId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
