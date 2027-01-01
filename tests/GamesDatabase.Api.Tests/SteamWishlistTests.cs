using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Contracts.Steam;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class SteamWishlistTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    [Fact]
    public async Task Browser_can_pair_before_any_job_and_remain_connected_when_idle()
    {
        await LinkUsersAsync();
        using var owner = await ClientAsync();
        using var browser = factory.CreateClient();
        const string endpoint = "/api/steam/wishlist/browser";
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsync($"{endpoint}/claim", null)).StatusCode);
        var paired = await owner.PostAsync($"{endpoint}/pair", null);
        paired.EnsureSuccessStatusCode();
        var code = await paired.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        browser.DefaultRequestHeaders.Add("X-DealForge-Token", code!["token"]);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsync($"{endpoint}/claim", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsync($"{endpoint}/claim", null)).StatusCode);
    }

    [Fact]
    public async Task Browser_lookup_and_pair_exchange_are_owner_market_and_scope_bound()
    {
        await LinkUsersAsync();
        await using var app = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Wishlist:ArchivedCatalog:Enabled", "false"));
        using var owner = await ClientAsync(app);
        using var other = await ClientAsync(app, "HouseholdUserB");
        using var browser = app.CreateClient();
        const string endpoint = "/api/steam/wishlist/browser";
        const string verifier = "0123456789-ABCDEFGHIJKLMNOPQRSTUVWXYZ_abcdef";
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var request = new SteamWishlistBrowserLookupRequest(620, "Portal 2", "es");
        var now = DateTime.UtcNow;
        var previous = new SteamWishlistBrowserObservation
        {
            Status = "ok",
            FinalMinor = 299,
            Currency = "EUR",
            CheckedAt = now.AddMinutes(-20),
            SourceUrl = "https://www.allkeyshop.com/blog/buy-portal-2/"
        };
        var saved = new SteamWishlistBrowserObservation
        {
            Status = "unknown",
            Reason = "noExactMatch",
            CheckedAt = now.AddMinutes(-10),
            Previous = previous
        };
        var jobId = Guid.NewGuid();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var ownerId = await db.Users.Where(user => user.Username == "HouseholdUserA").Select(user => user.Id).SingleAsync();
            db.SteamWishlistAnalysisJobs.Add(new SteamWishlistAnalysisJob
            {
                Id = jobId,
                UserId = ownerId,
                ActiveUserId = ownerId,
                ClientRequestId = Guid.NewGuid(),
                RequestHash = new string('A', 64),
                Country = "ES",
                State = "waitingBrowser",
                CreatedAt = now.AddMinutes(-30),
                UpdatedAt = now,
                ItemsJson = System.Text.Json.JsonSerializer.Serialize(new[]
                {
                    new SteamWishlistAnalysisItemDto
                    {
                        AppId = 620, Name = "Portal 2", Status = "ok", Sources = new()
                        {
                            ["akp"] = saved,
                            ["archivedcatalog"] = new()
                            {
                                Status = "ok", SourceUrl = "https://example.com/portal-2/",
                                Variant = "without", CheckedAt = now
                            }
                        }
                    }
                })
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await owner.PostAsJsonAsync($"{endpoint}/lookup", request)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsJsonAsync($"{endpoint}/pair/start", new { challenge })).StatusCode);
        var started = await owner.PostAsJsonAsync($"{endpoint}/pair/start", new { challenge });
        started.EnsureSuccessStatusCode();
        var code = (await started.Content.ReadFromJsonAsync<Dictionary<string, string>>())!["code"];
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsJsonAsync($"{endpoint}/pair/exchange",
            new { code, verifier = new string('a', 43) })).StatusCode);
        var exchanges = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            other.PostAsJsonAsync($"{endpoint}/pair/exchange", new { code, verifier })));
        Assert.Single(exchanges, result => result.StatusCode == HttpStatusCode.Unauthorized);
        var exchanged = Assert.Single(exchanges, result => result.StatusCode == HttpStatusCode.OK);
        browser.DefaultRequestHeaders.Add("X-DealForge-Token",
            (await exchanged.Content.ReadFromJsonAsync<Dictionary<string, string>>())!["token"]);

        async Task<Dictionary<string, SteamWishlistBrowserObservation>> Lookup(SteamWishlistBrowserLookupRequest body)
        {
            var response = await browser.PostAsJsonAsync($"{endpoint}/lookup", body);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<SteamWishlistBrowserLookupResult>())!.Sources;
        }

        var result = Assert.Single(await Lookup(request));
        Assert.Equal("akp", result.Key);
        Assert.Equal("unknown", result.Value.Status);
        Assert.Equal(299, result.Value.Previous!.FinalMinor);
        Assert.Empty(await Lookup(request with { Country = "GB" }));
        Assert.Empty(await Lookup(request with { AppId = 400 }));
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync($"{endpoint}/lookup", request with { Country = "USA" })).StatusCode);

        browser.DefaultRequestHeaders.Remove("X-DealForge-Token");
        var ownPair = await other.PostAsync($"{endpoint}/pair", null);
        browser.DefaultRequestHeaders.Add("X-DealForge-Token",
            (await ownPair.Content.ReadFromJsonAsync<Dictionary<string, string>>())!["token"]);
        Assert.Empty(await Lookup(request));
        browser.DefaultRequestHeaders.Remove("X-DealForge-Token");
        var jobPair = await owner.PostAsync($"/api/steam/wishlist/analysis-jobs/{jobId}/browser/pair", null);
        jobPair.EnsureSuccessStatusCode();
        browser.DefaultRequestHeaders.Add("X-DealForge-Token",
            (await jobPair.Content.ReadFromJsonAsync<Dictionary<string, string>>())!["token"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsJsonAsync($"{endpoint}/lookup", request)).StatusCode);
    }

    [Fact]
    public async Task Browser_lookup_can_use_the_local_catalog_with_a_conservative_title()
    {
        await LinkUsersAsync();
        using var catalog = new ArchivedCatalogCatalogFixture();
        catalog.Publish(("Portal 2 – v1.0", "portal-2", "No"), ("Example 2", "example-2", "Sí"));
        var store = new FakeStore();
        await using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ArchivedCatalogWishlistCatalog>();
            services.AddSingleton(catalog.Catalog);
            services.RemoveAll<ISteamStoreService>();
            services.AddSingleton<ISteamStoreService>(store);
        }));
        using var owner = await ClientAsync(app);
        using var browser = app.CreateClient();
        const string endpoint = "/api/steam/wishlist/browser";
        var paired = await owner.PostAsync($"{endpoint}/pair", null);
        browser.DefaultRequestHeaders.Add("X-DealForge-Token",
            (await paired.Content.ReadFromJsonAsync<Dictionary<string, string>>())!["token"]);

        async Task<Dictionary<string, SteamWishlistBrowserObservation>> Lookup(int appId, string name)
        {
            var response = await browser.PostAsJsonAsync($"{endpoint}/lookup", new { appId, name, country = "ES" });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<SteamWishlistBrowserLookupResult>())!.Sources;
        }

        var result = Assert.Single(await Lookup(620, "Portal 2"));
        Assert.Equal("archivedcatalog", result.Key);
        Assert.Equal("archivedcatalogDaily", result.Value.CatalogSource);
        Assert.Equal("https://archived-source.invalid/portal-2/", result.Value.SourceUrl);
        Assert.Empty(await Lookup(123456, "Example II"));
        Assert.Equal(0, store.RequestCount);
    }

    [Fact]
    public async Task Manual_source_review_is_owner_scoped_and_can_be_cleared()
    {
        await LinkUsersAsync();
        using var owner = await ClientAsync();
        using var other = await ClientAsync("HouseholdUserB");
        const string endpoint = "/api/steam/wishlist";
        (await owner.PostAsJsonAsync($"{endpoint}/import", new SteamWishlistImportRequest
        {
            Source = "steam-browser",
            Items = [new() { AppId = 620, Name = "Portal 2" }]
        })).EnsureSuccessStatusCode();
        const string review = $"{endpoint}/620/source-override";
        var found = new SteamWishlistSourceOverride("ES", "archivedcatalog", "found", "https://archived-source.invalid/portal-2/");
        Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsJsonAsync(review, found)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync(review, found with { SourceUrl = "https://untrusted.example/test/" })).StatusCode);
        (await owner.PutAsJsonAsync(review, found)).EnsureSuccessStatusCode();
        var rows = await owner.GetFromJsonAsync<List<SteamWishlistAnalysisItemDto>>($"{endpoint}/observations?country=ES");
        var source = Assert.Single(rows!).Sources!["archivedcatalog"];
        Assert.Equal("manualFound", source.Reason);
        Assert.Equal("manual", source.CorrectionSource);
        (await owner.PutAsJsonAsync(review, found with { Decision = "auto", SourceUrl = null })).EnsureSuccessStatusCode();
        Assert.Empty((await owner.GetFromJsonAsync<List<SteamWishlistAnalysisItemDto>>($"{endpoint}/observations?country=ES"))!);
    }

    [Fact]
    public async Task Local_export_restores_market_observations_without_replaying_or_replacing_newer_prices()
    {
        await LinkUsersAsync();
        using var owner = await ClientAsync();
        using var other = await ClientAsync("HouseholdUserB");
        var date = DateTime.UtcNow.AddDays(-1);
        SteamWishlistImportRequest Backup(long amount, DateTime checkedAt) => new()
        {
            Source = "steam-browser",
            AnalysisCountry = "ES",
            Items = [new()
            {
                AppId = 620, Name = "Portal 2", IsDlc = false,
                Steam = new() { AppId = 620, Country = "ES", Status = "ok", Currency = "EUR",
                    FinalMinor = amount, CheckedAt = checkedAt, DiscountPercent = 90 },
                Akp = new() { Status = "ok", Currency = "EUR", FinalMinor = 199, CheckedAt = checkedAt,
                    SourceUrl = "https://www.allkeyshop.com/blog/buy-portal-2-cd-key-compare-prices/" },
                ArchivedCatalog = new() { Status = "ok", Variant = "standard", CheckedAt = checkedAt,
                    SourceUrl = "https://untrusted.example/portal-2/" }
            }]
        };
        const string endpoint = "/api/steam/wishlist";
        (await owner.PostAsJsonAsync($"{endpoint}/import", Backup(99, date))).EnsureSuccessStatusCode();
        (await owner.PostAsJsonAsync($"{endpoint}/import", Backup(999, date.AddHours(-1)))).EnsureSuccessStatusCode();
        (await owner.PostAsJsonAsync($"{endpoint}/import", Backup(99, date))).EnsureSuccessStatusCode();
        var price = Assert.Single((await owner.GetFromJsonAsync<List<SteamWishlistPriceDto>>($"{endpoint}/prices?country=ES"))!);
        Assert.Equal(99, price.FinalMinor);
        Assert.Equal(date, price.CheckedAt);
        Assert.Empty((await other.GetFromJsonAsync<List<SteamWishlistPriceDto>>($"{endpoint}/prices?country=ES"))!);
        Assert.Empty((await owner.GetFromJsonAsync<List<SteamWishlistPriceDto>>($"{endpoint}/prices?country=US"))!);
        var item = Assert.Single((await owner.GetFromJsonAsync<List<SteamWishlistAnalysisItemDto>>($"{endpoint}/observations?country=ES"))!);
        Assert.Equal(199, item.Sources!["akp"].FinalMinor);
        Assert.False(item.Sources.ContainsKey("archivedcatalog"));
    }

    [Fact]
    public async Task Single_game_analysis_freezes_only_the_selected_wishlist_entry()
    {
        await LinkUsersAsync();
        using var owner = await ClientAsync();
        (await owner.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Source = "steam-browser",
            Items = [new() { AppId = 620, Name = "Portal 2" }, new() { AppId = 400, Name = "Portal", Position = 1 }]
        })).EnsureSuccessStatusCode();
        var started = await owner.PostAsJsonAsync("/api/steam/wishlist/analysis-jobs", new SteamWishlistAnalysisStartRequest
        {
            ClientRequestId = Guid.NewGuid(),
            AppId = 400,
            BrowserSources = true
        });
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var job = (await started.Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>())!;
        Assert.Equal(1, job.Total);
        Assert.Equal(400, Assert.Single(job.Items).AppId);
        Assert.Equal(HttpStatusCode.OK, (await owner.DeleteAsync($"/api/steam/wishlist/analysis-jobs/{job.Id}")).StatusCode);
        var missing = await owner.PostAsJsonAsync("/api/steam/wishlist/analysis-jobs", new SteamWishlistAnalysisStartRequest
        {
            ClientRequestId = Guid.NewGuid(),
            AppId = 730
        });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    [Fact]
    public async Task Steam_reader_import_reconciles_only_a_verified_complete_snapshot()
    {
        await LinkUsersAsync();
        var reader = new FakeWishlistReader(
            new SteamWishlistReadResult
            {
                Status = "partial",
                PagesRead = 1,
                Items = [new() { AppId = 620, Name = "Portal 2", Position = 0 }]
            },
            new SteamWishlistReadResult { Status = "complete", Complete = true, PagesRead = 2 });
        await using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISteamApiService>();
            services.AddSingleton<ISteamApiService>(new FakeLibrary());
            services.RemoveAll<ISteamWishlistReader>();
            services.AddSingleton<ISteamWishlistReader>(reader);
        }));
        using var client = await ClientAsync(app);
        await client.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Complete = true,
            Source = "steam-browser",
            Items = [new() { AppId = 400, Name = "Portal", Position = 0 }]
        });

        var partial = await client.PostAsync("/api/steam/wishlist/import-from-steam", content: null);
        Assert.Equal(HttpStatusCode.OK, partial.StatusCode);
        var partialResult = (await partial.Content.ReadFromJsonAsync<SteamWishlistImportResult>())!;
        Assert.False(partialResult.Complete);
        Assert.Equal("partial", partialResult.ReadStatus);
        Assert.Equal(0, partialResult.Removed);
        Assert.Equal(2, (await client.GetFromJsonAsync<List<SteamWishlistItemDto>>("/api/steam/wishlist"))!.Count);

        var complete = await client.PostAsync("/api/steam/wishlist/import-from-steam", content: null);
        var completeResult = (await complete.Content.ReadFromJsonAsync<SteamWishlistImportResult>())!;
        Assert.True(completeResult.Complete);
        Assert.Equal("complete", completeResult.ReadStatus);
        Assert.Equal(2, completeResult.PagesRead);
        Assert.Equal(2, completeResult.Removed);
        Assert.Empty((await client.GetFromJsonAsync<List<SteamWishlistItemDto>>("/api/steam/wishlist"))!);
    }

    [Fact]
    public async Task Games_already_in_the_Steam_library_are_marked_owned_even_when_Steam_keeps_them_wished()
    {
        await LinkUsersAsync();
        var reader = new FakeWishlistReader(new SteamWishlistReadResult
        {
            Status = "complete",
            Complete = true,
            PagesRead = 1,
            Items = [new() { AppId = 620, Name = "Portal 2", Position = 0, HeaderImageUrl = "https://example.test/620.jpg" }, new() { AppId = 400, Name = "", Position = 1 }, new() { AppId = 730, Name = "", Position = 2 }]
        })
        { Headers = new() { [400] = "" } };
        await using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISteamWishlistReader>();
            services.AddSingleton<ISteamWishlistReader>(reader);
            services.RemoveAll<ISteamApiService>();
            services.AddSingleton<ISteamApiService>(new FakeLibrary(620));
        }));
        using var client = await ClientAsync(app);
        const string endpoint = "/api/steam/wishlist";
        (await client.PostAsJsonAsync($"{endpoint}/import", new SteamWishlistImportRequest
        {
            Source = "steam-browser",
            Items = [new() { AppId = 400, Name = "Portal", Position = 0 }]
        })).EnsureSuccessStatusCode();

        var imported = (await (await client.PostAsync($"{endpoint}/import-from-steam", null)).Content.ReadFromJsonAsync<SteamWishlistImportResult>())!;
        Assert.Equal(1, imported.Owned);
        var items = (await client.GetFromJsonAsync<List<SteamWishlistItemDto>>(endpoint))!.ToDictionary(item => item.AppId);
        Assert.NotNull(items[620].OwnedAt);
        Assert.Equal("https://example.test/620.jpg", items[620].HeaderImageUrl);
        // Without a name from Steam the saved one stays, and a new game is still listed.
        Assert.Equal("Portal", items[400].Name);
        Assert.Equal("App 730", items[730].Name);
        Assert.Null(items[400].OwnedAt);

        // Marked by hand: another read of the same list does not bring it back.
        (await client.PutAsJsonAsync($"{endpoint}/400/owned", new { owned = true })).EnsureSuccessStatusCode();
        var again = (await (await client.PostAsync($"{endpoint}/import-from-steam", null)).Content.ReadFromJsonAsync<SteamWishlistImportResult>())!;
        Assert.Equal(0, again.Owned);
        items = (await client.GetFromJsonAsync<List<SteamWishlistItemDto>>(endpoint))!.ToDictionary(item => item.AppId);
        Assert.NotNull(items[400].OwnedAt);

        var started = await client.PostAsJsonAsync($"{endpoint}/analysis-jobs", new SteamWishlistAnalysisStartRequest { ClientRequestId = Guid.NewGuid() });
        var job = (await started.Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>())!;
        Assert.Equal(730, Assert.Single(job.Items).AppId);
        await client.DeleteAsync($"{endpoint}/analysis-jobs/{job.Id}");

        (await client.PutAsJsonAsync($"{endpoint}/400/owned", new { owned = false })).EnsureSuccessStatusCode();
        Assert.Null((await client.GetFromJsonAsync<List<SteamWishlistItemDto>>(endpoint))!.Single(item => item.AppId == 400).OwnedAt);

        // A game that Steam says has no art is not asked for again; one without an answer is.
        (await client.PostAsync($"{endpoint}/artwork", null)).EnsureSuccessStatusCode();
        Assert.Equal("", (await client.GetFromJsonAsync<List<SteamWishlistItemDto>>(endpoint))!.Single(item => item.AppId == 400).HeaderImageUrl);
        Assert.Null((await client.GetFromJsonAsync<List<SteamWishlistItemDto>>(endpoint))!.Single(item => item.AppId == 730).HeaderImageUrl);
        Assert.Equal(1, reader.HeaderRequests);
        using var other = await ClientAsync(app, "HouseholdUserB");
        Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsJsonAsync($"{endpoint}/400/owned", new { owned = true })).StatusCode);
    }

    [Fact]
    public async Task Chosen_recommendation_is_saved_with_its_prices_validated_and_cleared()
    {
        await LinkUsersAsync();
        using var client = await ClientAsync();
        using var other = await ClientAsync("HouseholdUserB");
        const string endpoint = "/api/steam/wishlist";
        (await client.PostAsJsonAsync($"{endpoint}/import", new SteamWishlistImportRequest
        {
            Source = "steam-browser",
            Items = [new() { AppId = 620, Name = "Portal 2" }]
        })).EnsureSuccessStatusCode();
        var decision = new { action = "superDeal", country = "ES", steamMinor = 199, keyMinor = 350, currency = "EUR", archive = "available" };
        (await client.PutAsJsonAsync($"{endpoint}/620/decision", decision)).EnsureSuccessStatusCode();
        var saved = Assert.Single((await client.GetFromJsonAsync<List<SteamWishlistItemDto>>(endpoint))!).Decision!;
        Assert.Equal(("superDeal", "ES", 199, 350, "available"), (saved.Action, saved.Country, saved.SteamMinor, saved.KeyMinor, saved.Archive));
        Assert.True(saved.DecidedAt > DateTime.UtcNow.AddMinutes(-5));

        foreach (var invalid in new object[] {
            new { action = "somethingElse", country = "ES" }, new { action = "wait", country = "es" },
            new { action = "wait", country = "ES", steamMinor = -1 }, new { action = "wait", country = "ES", archive = "maybe" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"{endpoint}/620/decision", invalid)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsJsonAsync($"{endpoint}/620/decision", decision)).StatusCode);

        (await client.PutAsJsonAsync($"{endpoint}/620/decision", new { action = (string?)null })).EnsureSuccessStatusCode();
        Assert.Null(Assert.Single((await client.GetFromJsonAsync<List<SteamWishlistItemDto>>(endpoint))!).Decision);
    }

    [Fact]
    public async Task Complete_import_is_idempotent_and_reconciles_only_after_complete_read()
    {
        await LinkUsersAsync();
        using var client = await ClientAsync();
        var first = await client.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Complete = true,
            Source = "steam-browser",
            Items = [new() { AppId = 620, Name = "Portal 2", Position = 0 }, new() { AppId = 400, Name = "Portal", Position = 1 }]
        });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstResult = (await first.Content.ReadFromJsonAsync<SteamWishlistImportResult>())!;
        Assert.Equal(2, firstResult.Added);
        Assert.Equal(0, firstResult.Removed);

        var repeated = await client.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Complete = true,
            Source = "steam-browser",
            Items = [new() { AppId = 620, Name = "Portal 2", Position = 0 }, new() { AppId = 400, Name = "Portal", Position = 1 }]
        });
        var repeatResult = (await repeated.Content.ReadFromJsonAsync<SteamWishlistImportResult>())!;
        Assert.Equal(0, repeatResult.Added);
        Assert.Equal(0, repeatResult.Removed);

        var partial = await client.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Complete = false,
            Source = "steam-extension",
            Items = [new() { AppId = 620, Name = "Portal 2", Position = 0 }]
        });
        Assert.Equal(0, (await partial.Content.ReadFromJsonAsync<SteamWishlistImportResult>())!.Removed);
        Assert.Equal(2, (await client.GetFromJsonAsync<List<SteamWishlistItemDto>>("/api/steam/wishlist"))!.Count);

        var completed = await client.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Complete = true,
            Source = "steam-extension",
            Items = [new() { AppId = 620, Name = "Portal 2", Position = 0 }]
        });
        Assert.Equal(1, (await completed.Content.ReadFromJsonAsync<SteamWishlistImportResult>())!.Removed);
        var active = await client.GetFromJsonAsync<List<SteamWishlistItemDto>>("/api/steam/wishlist");
        Assert.Equal(620, Assert.Single(active!).AppId);
    }

    [Fact]
    public async Task Wishlist_is_owner_scoped_and_requires_authentication()
    {
        await LinkUsersAsync();
        using var owner = await ClientAsync();
        using var other = await ClientAsync("HouseholdUserB");
        var import = await owner.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Complete = true,
            Source = "steam-browser",
            Items = [new() { AppId = 620, Name = "Portal 2" }]
        });
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        Assert.Empty((await other.GetFromJsonAsync<List<SteamWishlistItemDto>>("/api/steam/wishlist"))!);
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/steam/wishlist")).StatusCode);
    }

    [Fact]
    public async Task Invalid_or_unlinked_import_is_rejected_without_changing_saved_items()
    {
        await LinkUsersAsync();
        using var client = await ClientAsync();
        var bad = await client.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Complete = true,
            Source = "steam-browser",
            Items = [new() { AppId = 620, Name = "Portal 2" }, new() { AppId = 620, Name = "Duplicate" }]
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var user = await db.Users.SingleAsync(value => value.Username == "HouseholdUserA");
        user.SteamId = null;
        await db.SaveChangesAsync();
        var unlinked = await client.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Complete = true,
            Source = "steam-browser",
            Items = []
        });
        Assert.Equal(HttpStatusCode.Conflict, unlinked.StatusCode);
        Assert.Contains("steamNotLinked", await unlinked.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Price_endpoints_validate_market_and_only_return_the_current_users_snapshots()
    {
        await LinkUsersAsync();
        using var owner = await ClientAsync();
        using var other = await ClientAsync("HouseholdUserB");

        var invalidMarket = await owner.GetAsync("/api/steam/wishlist/prices?country=USA");
        Assert.Equal(HttpStatusCode.BadRequest, invalidMarket.StatusCode);

        var ownerPrices = await owner.GetFromJsonAsync<List<SteamWishlistPriceDto>>("/api/steam/wishlist/prices?country=ES");
        var otherPrices = await other.GetFromJsonAsync<List<SteamWishlistPriceDto>>("/api/steam/wishlist/prices?country=ES");
        Assert.Empty(ownerPrices!);
        Assert.Empty(otherPrices!);
    }

    [Fact]
    public async Task Analysis_job_freezes_wishlist_persists_results_and_enforces_user_ownership()
    {
        await LinkUsersAsync();
        var fakeStore = new FakeStore();
        await using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISteamStoreService>();
            services.AddSingleton<ISteamStoreService>(fakeStore);
        }));
        using var owner = await ClientAsync(app);
        using var other = await ClientAsync(app, "HouseholdUserB");
        var imported = await owner.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Complete = true,
            Source = "steam-browser",
            Items = [new() { AppId = 620, Name = "Portal 2", Position = 0 }, new() { AppId = 400, Name = "Portal", Position = 1 }]
        });
        Assert.Equal(HttpStatusCode.OK, imported.StatusCode);

        var started = await owner.PostAsJsonAsync("/api/steam/wishlist/analysis-jobs", new SteamWishlistAnalysisStartRequest
        {
            ClientRequestId = Guid.NewGuid(),
            Country = "ES"
        });
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var job = (await started.Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>())!;
        Assert.Equal(2, job.Total);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/steam/wishlist/analysis-jobs/{job.Id}")).StatusCode);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var jobs = scope.ServiceProvider.GetRequiredService<ISteamWishlistAnalysisJobService>();
            Assert.True(await jobs.ProcessNextAsync("wishlist-test-worker"));
        }

        var completed = await owner.GetFromJsonAsync<SteamWishlistAnalysisJobDto>($"/api/steam/wishlist/analysis-jobs/{job.Id}");
        Assert.Equal("queued", completed!.State); // One frozen AppID is checkpointed per worker pass.
        Assert.Equal(1, completed.Processed);
        Assert.Equal(1, fakeStore.RequestCount);

        await Task.Delay(TimeSpan.FromSeconds(1.1));
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var jobs = scope.ServiceProvider.GetRequiredService<ISteamWishlistAnalysisJobService>();
            Assert.True(await jobs.ProcessNextAsync("wishlist-test-worker"));
        }
        completed = await owner.GetFromJsonAsync<SteamWishlistAnalysisJobDto>($"/api/steam/wishlist/analysis-jobs/{job.Id}");
        Assert.Equal("completed", completed!.State);
        Assert.Equal(2, completed.Processed);
        Assert.Equal(2, completed.Succeeded);
        var prices = await owner.GetFromJsonAsync<List<SteamWishlistPriceDto>>("/api/steam/wishlist/prices?country=ES");
        Assert.Equal(2, prices!.Count);
        Assert.All(prices, price => Assert.Equal(499, price.FinalMinor));

        // A later check that finds no price keeps the last one, dated and apart from the current one.
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var read = await db.SteamWishlistPriceSnapshots.SingleAsync(snapshot => snapshot.SteamAppId == prices[0].AppId);
            db.SteamWishlistPriceSnapshots.Add(new() { UserId = read.UserId, SteamAppId = read.SteamAppId, Country = "ES", Status = "unknown", CheckedAt = read.CheckedAt.AddDays(1) });
            await db.SaveChangesAsync();
        }
        var later = (await owner.GetFromJsonAsync<List<SteamWishlistPriceDto>>("/api/steam/wishlist/prices?country=ES"))!;
        Assert.Equal(("unknown", null, 499, "EUR", prices[0].CheckedAt), (later[0].Status, later[0].FinalMinor, later[0].LastKnownMinor, later[0].LastKnownCurrency, later[0].LastKnownAt));
        Assert.Null(later[1].LastKnownMinor);
    }

    [Fact]
    public async Task Analysis_job_cancellation_is_durable_and_marks_unprocessed_items_cancelled()
    {
        await LinkUsersAsync();
        using var client = await ClientAsync();
        await client.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Complete = true,
            Source = "steam-browser",
            Items = [new() { AppId = 620, Name = "Portal 2", Position = 0 }]
        });
        var started = await client.PostAsJsonAsync("/api/steam/wishlist/analysis-jobs", new SteamWishlistAnalysisStartRequest
        {
            ClientRequestId = Guid.NewGuid(),
            Country = "ES"
        });
        var job = (await started.Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>())!;
        var cancelled = await client.DeleteFromJsonAsync<SteamWishlistAnalysisJobDto>($"/api/steam/wishlist/analysis-jobs/{job.Id}");
        Assert.Equal("cancelled", cancelled!.State);
        Assert.All(cancelled.Items, item => Assert.Equal("cancelled", item.Status));
        Assert.Equal(0, cancelled.Processed);
    }

    [Fact]
    public async Task Ending_an_analysis_that_only_waits_for_the_browser_keeps_it_as_finished_and_allows_the_next_one()
    {
        await LinkUsersAsync();
        await using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISteamStoreService>();
            services.AddSingleton<ISteamStoreService>(new FakeStore());
        }));
        using var owner = await ClientAsync(app);
        (await owner.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Source = "steam-browser",
            Items = [new() { AppId = 620, Name = "Portal 2" }]
        })).EnsureSuccessStatusCode();
        Task<HttpResponseMessage> Start() => owner.PostAsJsonAsync("/api/steam/wishlist/analysis-jobs",
            new SteamWishlistAnalysisStartRequest { ClientRequestId = Guid.NewGuid(), BrowserSources = true });
        var job = (await (await Start()).Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>())!;
        await using (var scope = app.Services.CreateAsyncScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<ISteamWishlistAnalysisJobService>().ProcessNextAsync("steam-worker"));

        var ended = (await owner.DeleteFromJsonAsync<SteamWishlistAnalysisJobDto>($"/api/steam/wishlist/analysis-jobs/{job.Id}"))!;

        Assert.Equal(("completedPartial", 1, 1), (ended.State, ended.Processed, ended.Succeeded));
        Assert.All(ended.Items.Single().Sources!.Values, source => Assert.Equal("cancelled", source.Status));
        Assert.Equal(HttpStatusCode.Accepted, (await Start()).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Key_prices_are_read_in_one_batch_before_steam_and_a_failure_keeps_the_job_and_the_last_price(bool fails)
    {
        await LinkUsersAsync();
        var down = false;
        var site = new GgDealsKeyPricesTests.Site(_ => down
            ? new(HttpStatusCode.ServiceUnavailable)
            : GgDealsKeyPricesTests.Json("""{"data":{"620":{"url":"https://gg.deals/game/a/","prices":{"currentKeyshops":"8.06","currency":"EUR"}}}}"""));
        using var files = new ArchivedCatalogCatalogFixture();
        await using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISteamStoreService>();
            services.AddSingleton<ISteamStoreService>(new FakeStore());
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(files.Clock);
            services.RemoveAll<GgDealsKeyPrices>();
            services.AddSingleton(GgDealsKeyPricesTests.Reader(site, NullLogger<GgDealsKeyPrices>.Instance));
        }));
        using var owner = await ClientAsync(app);
        const string endpoint = "/api/steam/wishlist/analysis-jobs";
        (await owner.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Source = "steam-browser",
            Items = [new() { AppId = 620, Name = "Game 620" }, new() { AppId = 730, Name = "Game 730" }]
        })).EnsureSuccessStatusCode();

        async Task<SteamWishlistAnalysisJobDto> Run()
        {
            var started = await owner.PostAsJsonAsync(endpoint, new SteamWishlistAnalysisStartRequest { ClientRequestId = Guid.NewGuid() });
            started.EnsureSuccessStatusCode();
            var id = (await started.Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>())!.Id;
            for (var operation = 0; operation < 3; operation++)
            {
                await using var scope = app.Services.CreateAsyncScope();
                Assert.True(await scope.ServiceProvider.GetRequiredService<ISteamWishlistAnalysisJobService>().ProcessNextAsync("steam-worker"));
                files.Clock.Now = files.Clock.Now.AddSeconds(2);
            }
            return (await owner.GetFromJsonAsync<SteamWishlistAnalysisJobDto>($"{endpoint}/{id}"))!;
        }

        var job = await Run();
        Assert.Single(site.Requests);
        Assert.Equal("completed", job.State);
        Assert.Equal(806, job.Items.Single(item => item.AppId == 620).KeyPrices!.KeyshopMinor);
        Assert.Null(job.Items.Single(item => item.AppId == 730).KeyPrices!.KeyshopMinor);
        if (!fails) return;

        down = true;
        files.Clock.Now = files.Clock.Now.AddDays(2);
        job = await Run();
        Assert.Equal(2, site.Requests.Count);
        Assert.Equal("completed", job.State);
        Assert.All(job.Items, item => Assert.Null(item.KeyPrices));
        var saved = (await owner.GetFromJsonAsync<List<SteamWishlistAnalysisItemDto>>("/api/steam/wishlist/observations?country=ES"))!;
        Assert.Equal(806, saved.Single(item => item.AppId == 620).KeyPrices!.KeyshopMinor);
    }

    [Fact]
    public async Task Batch_and_single_refresh_use_daily_archivedcatalog_and_lease_only_unresolved_games()
    {
        await LinkUsersAsync();
        using var files = new ArchivedCatalogCatalogFixture();
        files.Publish(("Game 620 – v2.1 + 4 DLCs", "game-620", "Sí"), ("Game 730", "game-730", "No"),
            ("Game 440: Another Chapter", "game-440-another-chapter", "No"));
        await using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISteamStoreService>();
            services.AddSingleton<ISteamStoreService>(new FakeStore(400));
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(files.Clock);
            services.RemoveAll<ArchivedCatalogWishlistCatalog>();
            services.AddSingleton(files.Catalog);
        }));
        using var owner = await ClientAsync(app);
        const string endpoint = "/api/steam/wishlist/analysis-jobs";
        (await owner.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Source = "steam-browser",
            Items = [new() { AppId = 620, Name = "Game 620" }, new() { AppId = 730, Name = "Game 730" },
                new() { AppId = 400, Name = "Game 400" }, new() { AppId = 410, Name = "Game 410" },
                new() { AppId = 440, Name = "Game 440" }]
        })).EnsureSuccessStatusCode();
        var started = await owner.PostAsJsonAsync(endpoint, new SteamWishlistAnalysisStartRequest
        {
            ClientRequestId = Guid.NewGuid(),
            BrowserSources = true
        });
        started.EnsureSuccessStatusCode();
        var job = (await started.Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>())!;
        await using var scope = app.Services.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetRequiredService<SteamWishlistAnalysisJobService>();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var userId = await db.Users.Where(user => user.Username == "HouseholdUserA").Select(user => user.Id).SingleAsync();
        Assert.Null(await jobs.ClaimBrowserAsync(userId, job.Id, default, "archivedcatalog"));
        // Use a fresh scope per worker pass, as the real worker does.
        for (var operation = 0; operation < 5; operation++)
        {
            await using var workerScope = app.Services.CreateAsyncScope();
            Assert.True(await workerScope.ServiceProvider.GetRequiredService<ISteamWishlistAnalysisJobService>().ProcessNextAsync("steam-worker"));
            files.Clock.Now = files.Clock.Now.AddSeconds(2);
        }

        var results = (await owner.GetFromJsonAsync<SteamWishlistAnalysisJobDto>($"{endpoint}/{job.Id}"))!.Items.ToDictionary(item => item.AppId);
        Assert.Equal("with", results[620].Sources!["archivedcatalog"].Variant);
        Assert.Equal("archivedcatalogDaily", results[730].Sources!["archivedcatalog"].CatalogSource);
        Assert.Equal("dlc", results[400].Sources!["archivedcatalog"].Reason);
        Assert.Equal("catalogNoCandidate", results[410].Sources!["archivedcatalog"].CatalogCoverage);
        Assert.Equal("noExactMatch", results[410].Sources!["archivedcatalog"].Reason);
        Assert.Equal(("unknown", "catalogNeedsReview", null),
            (results[440].Sources!["archivedcatalog"].Status, results[440].Sources!["archivedcatalog"].CatalogCoverage, results[440].Sources!["archivedcatalog"].Reason));
        await using (var browserScope = app.Services.CreateAsyncScope())
        {
            var browserJobs = browserScope.ServiceProvider.GetRequiredService<SteamWishlistAnalysisJobService>();
            Assert.Null(await browserJobs.ClaimBrowserAsync(userId, job.Id, default, "archivedcatalog"));
        }
        (await owner.DeleteAsync($"{endpoint}/{job.Id}")).EnsureSuccessStatusCode();

        // Asking for one game is the way to check a archive published after the daily catalog.
        var recheck = await owner.PostAsJsonAsync(endpoint, new SteamWishlistAnalysisStartRequest
        {
            ClientRequestId = Guid.NewGuid(),
            AppId = 410,
            BrowserSources = true
        });
        var recheckJob = (await recheck.Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>())!;
        await using (var recheckScope = app.Services.CreateAsyncScope())
        {
            var recheckJobs = recheckScope.ServiceProvider.GetRequiredService<SteamWishlistAnalysisJobService>();
            Assert.True(await recheckJobs.ProcessNextAsync("steam-worker"));
            files.Clock.Now = files.Clock.Now.AddSeconds(2);
            Assert.Equal(410, (await recheckJobs.ClaimBrowserAsync(userId, recheckJob.Id, default, "archivedcatalog"))?.AppId);
        }
        (await owner.DeleteAsync($"{endpoint}/{recheckJob.Id}")).EnsureSuccessStatusCode();

        var refresh = await owner.PostAsJsonAsync(endpoint, new SteamWishlistAnalysisStartRequest
        {
            ClientRequestId = Guid.NewGuid(),
            AppId = 620,
            BrowserSources = true
        });
        refresh.EnsureSuccessStatusCode();
        var refreshJob = (await refresh.Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>())!;
        Assert.Equal("archivedcatalogDaily", Assert.Single(refreshJob.Items).Sources!["archivedcatalog"].Previous?.CatalogSource);
        await using var singleScope = app.Services.CreateAsyncScope();
        var singleJobs = singleScope.ServiceProvider.GetRequiredService<SteamWishlistAnalysisJobService>();
        Assert.Null(await singleJobs.ClaimBrowserAsync(userId, refreshJob.Id, default, "archivedcatalog"));
        Assert.True(await singleJobs.ProcessNextAsync("steam-worker"));
        var refreshed = (await owner.GetFromJsonAsync<SteamWishlistAnalysisJobDto>($"{endpoint}/{refreshJob.Id}"))!;
        Assert.Equal("archivedcatalogDaily", Assert.Single(refreshed.Items).Sources!["archivedcatalog"].CatalogSource);
        Assert.Null(await singleJobs.ClaimBrowserAsync(userId, refreshJob.Id, default, "archivedcatalog"));
    }

    [Fact]
    public async Task One_refusal_retries_the_game_and_only_three_in_a_row_skip_the_rest()
    {
        await LinkUsersAsync();
        var clock = new BrowserTestClock();
        await using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISteamStoreService>();
            services.AddSingleton<ISteamStoreService>(new FakeStore());
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        }));
        using var owner = await ClientAsync(app);
        const string endpoint = "/api/steam/wishlist/analysis-jobs";
        (await owner.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Source = "steam-browser",
            Items = Enumerable.Range(1, 5).Select(id => new SteamWishlistImportItem { AppId = id, Name = $"Game {id}", Position = id }).ToList()
        })).EnsureSuccessStatusCode();
        var started = await owner.PostAsJsonAsync(endpoint, new SteamWishlistAnalysisStartRequest { ClientRequestId = Guid.NewGuid(), BrowserSources = true });
        var job = (await started.Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>())!;
        await using var scope = app.Services.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetRequiredService<SteamWishlistAnalysisJobService>();
        var userId = await scope.ServiceProvider.GetRequiredService<GamesDbContext>().Users
            .Where(user => user.Username == "HouseholdUserA").Select(user => user.Id).SingleAsync();
        async Task<int> Answer(string status, string? reason)
        {
            clock.Now = clock.Now.AddSeconds(15);
            var task = (await jobs.ClaimBrowserAsync(userId, job.Id, default, "akp"))!;
            Assert.True(await jobs.ReportBrowserAsync(userId, job.Id, new(task.Lease, new() { Status = status, Reason = reason }), default));
            return task.AppId;
        }
        async Task<string[]> States() => (await owner.GetFromJsonAsync<SteamWishlistAnalysisJobDto>($"{endpoint}/{job.Id}"))!
            .Items.Select(item => item.Sources!["akp"].Status).ToArray();

        clock.Now = clock.Now.AddSeconds(15);
        var first = (await jobs.ClaimBrowserAsync(userId, job.Id, default, "akp"))!;
        Assert.Equal(new[] { "Game 2", "Game 3", "Game 4", "Game 5" }, first.Upcoming);
        clock.Now = clock.Now.AddMinutes(3);

        Assert.Equal(1, await Answer("blocked", "blocked"));
        Assert.All(await States(), status => Assert.Equal("pending", status));
        Assert.Equal(1, await Answer("unknown", "noExactMatch"));
        Assert.Equal(2, await Answer("unavailable", "unreachable"));
        Assert.Equal(2, await Answer("unavailable", "unreachable"));
        Assert.Equal(new[] { "unknown", "unavailable", "pending", "pending", "pending" }, await States());
        Assert.Equal(3, await Answer("blocked", "blocked"));
        Assert.Equal(new[] { "unknown", "unavailable", "skipped", "skipped", "skipped" }, await States());
    }

    [Fact]
    public async Task Browser_job_resumes_expired_leases_and_persists_skips_and_validated_results()
    {
        await LinkUsersAsync();
        var clock = new BrowserTestClock();
        await using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISteamStoreService>();
            services.AddSingleton<ISteamStoreService>(new FakeStore());
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        }));
        using var owner = await ClientAsync(app);
        using var other = await ClientAsync(app, "HouseholdUserB");
        using var worker = app.CreateClient();
        (await owner.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Source = "steam-browser",
            Items = [new() { AppId = 620, Name = "Portal 2" }]
        })).EnsureSuccessStatusCode();
        var started = await owner.PostAsJsonAsync("/api/steam/wishlist/analysis-jobs", new SteamWishlistAnalysisStartRequest
        {
            ClientRequestId = Guid.NewGuid(),
            BrowserSources = true
        });
        var job = (await started.Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>())!;
        var path = $"/api/steam/wishlist/analysis-jobs/{job.Id}/browser";
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"{path}/pair", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await worker.PostAsync($"{path}/claim", null)).StatusCode);
        var pair = await owner.PostAsync($"{path}/pair", null);
        var credential = await pair.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        worker.DefaultRequestHeaders.Add("X-DealForge-Token", credential!["token"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await worker.PostAsync(path.Replace(job.Id.ToString(), Guid.NewGuid().ToString()) + "/claim", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await worker.PostAsync($"{path}/claim", null)).StatusCode);

        await using (var scope = app.Services.CreateAsyncScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<ISteamWishlistAnalysisJobService>().ProcessNextAsync("steam-worker"));
        Assert.Equal("waitingBrowser", (await owner.GetFromJsonAsync<SteamWishlistAnalysisJobDto>($"/api/steam/wishlist/analysis-jobs/{job.Id}"))!.State);

        async Task<SteamWishlistBrowserTask> Claim() => (await (await worker.PostAsync($"{path}/claim", null))
            .Content.ReadFromJsonAsync<SteamWishlistBrowserTask>())!;
        Task<HttpResponseMessage> Report(Guid lease, SteamWishlistBrowserObservation result) =>
            worker.PostAsJsonAsync($"{path}/report", new SteamWishlistBrowserReport(lease, result));

        var abandoned = await Claim();
        Assert.Equal(HttpStatusCode.NoContent, (await worker.PostAsync($"{path}/claim", null)).StatusCode);
        clock.Now = clock.Now.AddMinutes(3);
        var probe = await Claim();
        Assert.True(probe.Probe);
        Assert.NotEqual(abandoned.Lease, probe.Lease);
        Assert.Equal(HttpStatusCode.Conflict, (await Report(abandoned.Lease, new() { Status = "ok" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Report(probe.Lease, new() { Status = "ok" })).StatusCode);
        var archivedcatalog = await Claim();
        Assert.Equal("archivedcatalog", archivedcatalog.Provider);
        Assert.Equal(HttpStatusCode.NoContent, (await Report(archivedcatalog.Lease, new() { Status = "blocked", Reason = "blocked" })).StatusCode);
        var offer = await Claim();
        Assert.False(offer.Probe);
        Assert.Equal(HttpStatusCode.Conflict, (await Report(offer.Lease, new()
        {
            Status = "ok",
            SourceUrl = "https://example.com/product",
            FinalMinor = 299,
            Currency = "EUR"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Report(offer.Lease, new()
        {
            Status = "ok",
            SourceUrl = "https://www.allkeyshop.com/blog/buy-portal-2/",
            FinalMinor = 299,
            Currency = "EUR"
        })).StatusCode);
        var finished = await owner.GetFromJsonAsync<SteamWishlistAnalysisJobDto>($"/api/steam/wishlist/analysis-jobs/{job.Id}");
        Assert.Equal("completedPartial", finished!.State);
        var sources = Assert.Single(finished.Items).Sources!;
        Assert.Equal(299, sources["akp"].FinalMinor);
        Assert.Equal("skipped", sources["archivedcatalog"].Status);
        Assert.Equal("blocked", sources["archivedcatalog"].Reason);
        Assert.Equal(HttpStatusCode.Gone, (await worker.PostAsync($"{path}/claim", null)).StatusCode);
        var next = await owner.PostAsJsonAsync("/api/steam/wishlist/analysis-jobs", new SteamWishlistAnalysisStartRequest
        {
            ClientRequestId = Guid.NewGuid(),
            BrowserSources = true
        });
        var nextJob = await next.Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>();
        var akp = Assert.Single(nextJob!.Items).Sources!["akp"];
        Assert.Equal("pending", akp.Status);
        Assert.Equal(299, akp.Previous!.FinalMinor);
    }

    [Fact]
    public async Task Selected_batch_runs_both_browser_providers_while_steam_has_work_remaining()
    {
        await LinkUsersAsync();
        await using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISteamStoreService>();
            services.AddSingleton<ISteamStoreService>(new FakeStore());
        }));
        using var owner = await ClientAsync(app);
        using var browser = app.CreateClient();
        (await owner.PostAsJsonAsync("/api/steam/wishlist/import", new SteamWishlistImportRequest
        {
            Source = "steam-browser",
            Items = [
                new() { AppId = 620, Name = "Portal 2", Position = 1 },
                new() { AppId = 440, Name = "Team Fortress 2", Position = 2 },
                new() { AppId = 400, Name = "Portal", Position = 3 }
            ]
        })).EnsureSuccessStatusCode();
        var started = await owner.PostAsJsonAsync("/api/steam/wishlist/analysis-jobs", new SteamWishlistAnalysisStartRequest
        {
            ClientRequestId = Guid.NewGuid(),
            BrowserSources = true,
            AppIds = [440, 620, 440]
        });
        started.EnsureSuccessStatusCode();
        var job = (await started.Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>())!;
        Assert.Equal(new[] { 620, 440 }, job.Items.Select(item => item.AppId));

        var path = $"/api/steam/wishlist/analysis-jobs/{job.Id}/browser";
        var pair = await owner.PostAsync($"{path}/pair", null);
        var credential = await pair.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        browser.DefaultRequestHeaders.Add("X-DealForge-Token", credential!["token"]);
        var claims = await Task.WhenAll(browser.PostAsync($"{path}/claim?provider=akp", null),
            browser.PostAsync($"{path}/claim?provider=archivedcatalog", null));
        var keyTask = (await claims[0].Content.ReadFromJsonAsync<SteamWishlistBrowserTask>())!;
        var listingTask = (await claims[1].Content.ReadFromJsonAsync<SteamWishlistBrowserTask>())!;
        Assert.False(keyTask.Probe);
        Assert.Equal(620, keyTask.AppId);
        Assert.Equal(620, listingTask.AppId);
        Assert.Equal(0, (await owner.GetFromJsonAsync<SteamWishlistAnalysisJobDto>($"/api/steam/wishlist/analysis-jobs/{job.Id}"))!.Processed);
        await using (var scope = app.Services.CreateAsyncScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<ISteamWishlistAnalysisJobService>().ProcessNextAsync("steam-worker"));
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsync($"{path}/claim?provider=akp", null)).StatusCode);

        var reports = await Task.WhenAll(
            browser.PostAsJsonAsync($"{path}/report", new SteamWishlistBrowserReport(keyTask.Lease, new()
            {
                Status = "ok",
                SourceUrl = "https://www.allkeyshop.com/blog/buy-portal-2/",
                FinalMinor = 299,
                Currency = "EUR"
            })),
            browser.PostAsJsonAsync($"{path}/report", new SteamWishlistBrowserReport(listingTask.Lease, new()
            {
                Status = "ok",
                SourceUrl = "https://archived-source.invalid/portal-2/",
                Variant = "standard"
            })));
        Assert.All(reports, report => Assert.Equal(HttpStatusCode.NoContent, report.StatusCode));
        var updated = (await owner.GetFromJsonAsync<SteamWishlistAnalysisJobDto>($"/api/steam/wishlist/analysis-jobs/{job.Id}"))!;
        Assert.Equal(1, updated.Processed);
        Assert.Equal("standard", updated.Items[0].Sources!["archivedcatalog"].Variant);
        Assert.Equal(299, updated.Items[0].Sources!["akp"].FinalMinor);
        (await owner.DeleteAsync($"/api/steam/wishlist/analysis-jobs/{job.Id}")).EnsureSuccessStatusCode();
        var refresh = await owner.PostAsJsonAsync("/api/steam/wishlist/analysis-jobs", new SteamWishlistAnalysisStartRequest
        {
            ClientRequestId = Guid.NewGuid(),
            BrowserSources = true,
            AppId = 620
        });
        refresh.EnsureSuccessStatusCode();
        var refreshed = (await refresh.Content.ReadFromJsonAsync<SteamWishlistAnalysisJobDto>())!;
        var newPath = $"/api/steam/wishlist/analysis-jobs/{refreshed.Id}/browser";
        var newPair = await owner.PostAsync($"{newPath}/pair", null);
        var newCredential = await newPair.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        browser.DefaultRequestHeaders.Remove("X-DealForge-Token");
        browser.DefaultRequestHeaders.Add("X-DealForge-Token", newCredential!["token"]);
        var newClaim = await browser.PostAsync($"{newPath}/claim?provider=archivedcatalog", null);
        Assert.Equal("https://archived-source.invalid/portal-2/",
            (await newClaim.Content.ReadFromJsonAsync<SteamWishlistBrowserTask>())!.PreviousUrl);
    }

    private sealed class BrowserTestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private async Task LinkUsersAsync()
    {
        await factory.EnsureSeededAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        db.SteamWishlistAnalysisJobs.RemoveRange(await db.SteamWishlistAnalysisJobs.ToListAsync());
        db.SteamWishlistPriceSnapshots.RemoveRange(await db.SteamWishlistPriceSnapshots.ToListAsync());
        foreach (var user in await db.Users.Where(user => user.Username == "HouseholdUserA" || user.Username == "HouseholdUserB").ToListAsync())
            user.SteamId = user.Username == "HouseholdUserA" ? "76561198000000001" : "76561198000000002";
        db.SteamWishlistItems.RemoveRange(await db.SteamWishlistItems.ToListAsync());
        var gate = await db.SteamWishlistAnalysisGates.SingleAsync(value => value.Id == 1);
        gate.NextAllowedAt = DateTime.UnixEpoch;
        await db.SaveChangesAsync();
    }

    private async Task<HttpClient> ClientAsync(string username = "HouseholdUserA") => await ClientAsync(factory, username);

    private async Task<HttpClient> ClientAsync(WebApplicationFactory<Program> app, string username = "HouseholdUserA")
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync(username));
        return client;
    }

    private sealed class FakeStore(int? dlcAppId = null) : ISteamStoreService
    {
        public int RequestCount { get; private set; }
        public Task<SteamStoreAppData?> GetAppDetailsForCountryAsync(int appId, string country, CancellationToken cancellationToken = default)
        {
            RequestCount++;
            return Task.FromResult<SteamStoreAppData?>(new()
            {
                Name = $"Game {appId}",
                Type = dlcAppId.HasValue ? (appId == dlcAppId ? "dlc" : "game") : null,
                ReleaseDate = new SteamStoreReleaseDate { ComingSoon = false },
                PriceOverview = new SteamStorePriceOverview
                {
                    Currency = "EUR",
                    Final = 499,
                    Initial = 999,
                    DiscountPercent = 50
                }
            });
        }
        public Task<SteamAppDetailsDto?> GetOrCacheAppDetailsAsync(int appId) => throw new NotSupportedException();
        public Task<SteamAppDetailsDto?> GetAppDetailsAsync(int appId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SteamReviewSummaryDto?> GetReviewSummaryAsync(int appId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<List<SteamStoreSearchItemDto>> SearchStoreAsync(string query) => throw new NotSupportedException();
        public Task<string?> GetCommunityIconUrlAsync(int appId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SteamAssetUrlsDto?> GetAssetUrlsAsync(int appId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> GetLibraryCoverUrlAsync(int appId) => throw new NotSupportedException();
    }

    private sealed class FakeLibrary(params int[] owned) : ISteamApiService
    {
        public Task<HashSet<int>?> GetOwnedAppIdsAsync(string steamId, CancellationToken cancellationToken = default) => Task.FromResult<HashSet<int>?>([.. owned]);
        public Task<List<SteamOwnedGameDto>> GetOwnedGamesAsync(string steamId) => throw new NotSupportedException();
        public Task<SteamPlayerAchievementsResult> GetPlayerAchievementsAsync(string steamId, int appId) => throw new NotSupportedException();
        public Task<SteamGameSchemaDto?> GetGameSchemaAsync(int appId) => throw new NotSupportedException();
        public Task<SteamAchievementSnapshot> GetAchievementSnapshotAsync(string steamId, int appId) => throw new NotSupportedException();
        public Task<SteamPlayerSummaryDto?> GetPlayerSummaryAsync(string steamId) => throw new NotSupportedException();
    }

    private sealed class FakeWishlistReader(params SteamWishlistReadResult[] results) : ISteamWishlistReader
    {
        public Dictionary<int, string> Headers { get; init; } = [];
        public int HeaderRequests { get; private set; }

        public Task<Dictionary<int, (string? Name, string Header)>> ReadStoreItemsAsync(IReadOnlyCollection<int> appIds, CancellationToken cancellationToken = default)
        {
            HeaderRequests++;
            return Task.FromResult(Headers.Where(header => appIds.Contains(header.Key)).ToDictionary(header => header.Key, header => ((string?)null, header.Value)));
        }

        private int index;

        public Task<SteamWishlistReadResult> ReadAsync(string steamId, CancellationToken cancellationToken = default)
        {
            Assert.Equal("76561198000000001", steamId);
            return Task.FromResult(results[Math.Min(index++, results.Length - 1)]);
        }
    }
}
