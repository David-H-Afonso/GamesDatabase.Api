using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace GamesDatabase.Api.Tests;

/// <summary>Owned HTTP review/apply and SQLite, with deterministic public-provider evidence.</summary>
public sealed class MetadataEditionIntegrationTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private const string Ocarina = "The Legend of Zelda: Ocarina of Time";
    private sealed class Facts : IPublicGameMetadataProvider
    {
        public List<PublicGameMetadata> Items { get; set; } = [];
        public bool Failed { get; set; }
        public PublicGameMetadata? Steam { get; set; }
        public List<GameMetadataIdentityDto> Store { get; set; } = [];
        public string? Searched { get; private set; }
        public Task<List<GameMetadataIdentityDto>> SearchSteamAsync(string name, CancellationToken token) { Searched = name; return Task.FromResult(Store.ToList()); }
        public Task<PublicGameMetadata?> SteamAsync(int id, bool images, CancellationToken token, bool includeArtworkAlternatives = false) => Task.FromResult(Steam);
        public Task<List<PublicGameMetadata>> WikidataAsync(string name, int? appId, CancellationToken token, string? selectedId = null, bool forceRefresh = false) => Failed
            ? throw new MetadataSourceUnavailableException("Wikidata", 90)
            : Task.FromResult(Items.Where(item => selectedId is null || item.Identity.WikidataId == selectedId).ToList());
    }
    private sealed class Supplemental(PublicGameMetadata value) : IGameDurationProvider
    {
        public int Reads { get; private set; }
        public Task<GameDurationLookup> LookupAsync(string name, string? selectedSlug, CancellationToken token, bool forceRefresh = false)
        {
            Reads++; return Task.FromResult(new GameDurationLookup { Metadata = value, Matches = [value.Identity], IdentityConfirmed = true });
        }
    }
    /// <summary>A catalog with several games of the same title: nothing is confirmed until one page is opened.</summary>
    private sealed class SameTitleCatalog(params PublicGameMetadata[] pages) : IGameDurationProvider
    {
        public Task<GameDurationLookup> LookupAsync(string name, string? selectedSlug, CancellationToken token, bool forceRefresh = false)
        {
            var page = pages.SingleOrDefault(item => item.Identity.DekuDealsSlug == selectedSlug);
            return Task.FromResult(new GameDurationLookup { Metadata = page, IdentityConfirmed = page is not null, Matches = pages.Select(item => new GameMetadataIdentityDto { Source = "dekudeals", Name = item.Identity.Name, DekuDealsSlug = item.Identity.DekuDealsSlug, Url = item.Identity.Url }).ToList() });
        }
    }
    private sealed class Artwork(bool available = true) : IGameArtworkProvider
    {
        public int Reads { get; private set; }
        public GameMetadataIdentityDto? Edition { get; private set; }
        public int? SelectedSteamGridDbId { get; private set; }
        public string? SelectedProvider { get; private set; }
        public List<string> Fields { get; private set; } = [];
        public Task<GameArtworkLookup> LookupAsync(IReadOnlyList<PublicGameMetadata> evidence, IReadOnlyCollection<string> fields, CancellationToken token, bool forceRefresh = false, int? selectedLaunchBoxId = null, int? selectedSteamGridDbId = null, string? selectedProvider = null, bool includeArtworkOptions = false, IReadOnlySet<string>? selectedProviders = null, bool includeWordmarks = false)
        {
            Reads++; Edition = evidence[0].Identity; SelectedSteamGridDbId = selectedSteamGridDbId; SelectedProvider = selectedProvider; Fields = fields.ToList();
            var source = new PublicGameMetadata
            {
                Identity = selectedProvider == "steamgriddb"
                    ? new() { Source = "steamgriddb", Name = Edition.Name, SteamGridDbId = selectedSteamGridDbId ?? 456, Url = $"https://www.steamgriddb.com/game/{selectedSteamGridDbId ?? 456}", ReleaseYear = Edition.ReleaseYear, Platforms = Edition.Platforms }
                    : selectedProvider == "official"
                        ? new() { Source = "dekudeals", Name = Edition.Name, DekuDealsSlug = "verified-edition", Url = "https://www.dekudeals.com/items/verified-edition", ReleaseYear = Edition.ReleaseYear, Platforms = Edition.Platforms }
                        : new() { Source = "launchbox", Name = Edition.Name, LaunchBoxId = 10, Url = "https://gamesdb.launchbox-app.com/games/details/10-verified-edition", ReleaseYear = Edition.ReleaseYear, Platforms = Edition.Platforms }
            };
            var index = 1;
            foreach (var role in fields)
            {
                var image = selectedProvider == "steamgriddb"
                    ? $"https://cdn2.steamgriddb.com/{role switch { "logo" => "icon", "hero" => "hero", _ => "grid" }}/{index:0000000000000000}.png"
                    : $"https://images.launchbox-app.com/{index:00000000}-1111-4111-8111-111111111111.png";
                source.Fields[role] = image;
                if (includeArtworkOptions && selectedProvider == "steamgriddb")
                {
                    var option = new GameArtworkAsset
                    {
                        AssetId = (9000 + index).ToString(),
                        Value = image,
                        Source = "steamgriddb",
                        Url = source.Identity.Url,
                        SteamGridDbId = source.Identity.SteamGridDbId
                    };
                    source.ArtworkOptions[role] = [option];
                }
                index++;
            }
            // An artwork provider cannot smuggle catalog/critic mutations into its
            // successful response, even when those fields are otherwise allowed.
            source.Fields["developer"] = "Do not save artwork-provider catalog data";
            return Task.FromResult(new GameArtworkLookup
            {
                Sources = available ? [source] : [],
                ArtworkOptions = available ? source.ArtworkOptions.ToDictionary(pair => pair.Key, pair => pair.Value) : []
            });
        }
    }
    private static PublicGameMetadata Wiki(string name, string id, int year, params string[] platforms) => new()
    {
        Identity = new() { Source = "wikidata", Name = name, WikidataId = id, Url = "https://www.wikidata.org/wiki/" + id, ReleaseYear = year, Platforms = platforms.ToList() },
        Fields = new() { ["name"] = name, ["released"] = $"{year}-11-05", ["developer"] = "Verified studio " + year }
    };
    private static PublicGameMetadata Deku(string name, int year, params string[] platforms) => new()
    {
        Identity = new() { Source = "dekudeals", Name = name, DekuDealsSlug = "verified-edition", Url = "https://www.dekudeals.com/items/verified-edition", ReleaseYear = year, Platforms = platforms.ToList() },
        Fields = new() { ["released"] = $"{year}-11-05", ["critic"] = 95, ["story"] = 20, ["completion"] = 28 },
        SourceHours = new() { ["story"] = 20, ["completion"] = 28 },
        CriticProvider = "Metacritic",
        CriticUrl = "https://www.metacritic.com/game/verified-edition/",
        CriticScope = "listed-platform"
    };
    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host(Facts facts, IGameDurationProvider deku, Artwork artwork) => factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
    {
        services.RemoveAll<IPublicGameMetadataProvider>(); services.AddSingleton<IPublicGameMetadataProvider>(facts);
        services.RemoveAll<IGameDurationProvider>(); services.AddSingleton(deku);
        services.RemoveAll<IGameArtworkProvider>(); services.AddSingleton<IGameArtworkProvider>(artwork);
    }));
    private static async Task<(int Id, HttpClient Client)> Seed(IServiceProvider services, HttpClient client, string name, string? released = null, string? platform = null, bool filled = false, int? steamAppId = null, string? logo = null)
    {
        await using var scope = services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var user = new User { Username = "EditionFixture-" + Guid.NewGuid().ToString("N") }; db.Users.Add(user); await db.SaveChangesAsync();
        var status = new GameStatus { UserId = user.Id, Name = "Fixture backlog" }; db.GameStatuses.Add(status);
        var hardware = platform is null ? null : new GamePlatform { UserId = user.Id, Name = platform }; if (hardware is not null) db.GamePlatforms.Add(hardware); await db.SaveChangesAsync();
        var game = new Game { Name = name, Released = released, SteamAppId = steamAppId, Logo = logo, PlatformId = hardware?.Id, UserId = user.Id, StatusId = status.Id, Comment = "Keep this personal note", Grade = 87, Favorite = true, ManualPlaytimeMinutes = 125, Story = filled ? 20 : null, Completion = filled ? 28 : null, Critic = filled ? 77 : null, CriticProvider = filled ? "OpenCritic" : null };
        db.Games.Add(game); await db.SaveChangesAsync();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scope.ServiceProvider.GetRequiredService<IAuthService>().GenerateToken(user));
        return (game.Id, client);
    }
    private static async Task<GameMetadataPreviewDto> Preview((int Id, HttpClient Client) owner, GameMetadataLookupRequest? request = null)
    {
        using var response = await owner.Client.PostAsJsonAsync($"/api/games/{owner.Id}/metadata/preview", request ?? new() { ReviewVersion = 2, Overwrite = true, BestMatch = true }); response.EnsureSuccessStatusCode(); return (await response.Content.ReadFromJsonAsync<GameMetadataPreviewDto>())!;
    }

    [Fact]
    public async Task Identically_named_1998_and_2026_games_require_a_choice_even_in_background_best_match()
    {
        var facts = new Facts { Items = [Wiki(Ocarina, "Q213911", 1998, "Nintendo 64"), Wiki(Ocarina, "Q140140365", 2026, "Switch 2")] }; var deku = new Supplemental(Deku(Ocarina, 2026, "Switch 2")); var images = new Artwork();
        using var host = Host(facts, deku, images); var owner = await Seed(host.Services, host.CreateClient(), Ocarina);
        var preview = await Preview(owner);
        Assert.Empty(preview.Fields); Assert.Null(preview.Token); Assert.Contains("chooseIdentity", preview.Notices); Assert.Equal(0, images.Reads);
        Assert.Contains(preview.Matches, identity => identity.WikidataId == "Q213911" && identity.ReleaseYear == 1998 && identity.Platforms.Contains("Nintendo 64"));
        Assert.Contains(preview.Matches, identity => identity.WikidataId == "Q140140365" && identity.ReleaseYear == 2026);
    }

    [Fact]
    public async Task A_reviewed_2026_identity_uses_2026_facts_and_three_images_and_apply_preserves_all_personal_state()
    {
        var facts = new Facts { Items = [Wiki(Ocarina, "Q213911", 1998, "Nintendo 64"), Wiki(Ocarina, "Q140140365", 2026, "Switch 2")] }; var deku = new Supplemental(Deku(Ocarina, 2026, "Switch 2")); var images = new Artwork();
        using var host = Host(facts, deku, images); var owner = await Seed(host.Services, host.CreateClient(), Ocarina, "1998-11-21");
        var preview = await Preview(owner, new() { ReviewVersion = 2, Overwrite = true, WikidataId = "Q140140365" });
        Assert.DoesNotContain("editionMismatch", preview.Notices); Assert.Equal(2026, images.Edition!.ReleaseYear); Assert.Equal(3, preview.Fields.Count(field => field.Field is "logo" or "hero" or "cover"));
        Assert.Equal("Verified studio 2026", preview.Fields.Single(field => field.Field == "developer").Value.GetString()); Assert.DoesNotContain(preview.Fields, field => field.Value.ToString().Contains("1998", StringComparison.Ordinal));
        using var saved = await owner.Client.PostAsJsonAsync($"/api/games/{owner.Id}/metadata/apply", new GameMetadataApplyRequest { Token = preview.Token!, Fields = ["released", "developer", "critic", "logo", "hero", "cover"] }); saved.EnsureSuccessStatusCode();
        var receipt = (await saved.Content.ReadFromJsonAsync<GameMetadataApplyDto>())!; Assert.Equal("2026-11-05", receipt.Game.Released); Assert.Equal(95, receipt.Game.Critic); Assert.Equal("Metacritic", receipt.Game.CriticProvider);
        Assert.Equal("Keep this personal note", receipt.Game.Comment); Assert.Equal(87, receipt.Game.Grade); Assert.True(receipt.Game.Favorite); Assert.Equal(125, receipt.Game.ManualPlaytimeMinutes); Assert.Null(receipt.Game.SteamAppId); Assert.Null(receipt.Game.Story);
    }

    [Fact]
    public async Task Metadata_preview_forwards_the_chosen_SteamGridDB_identity_and_rejects_competing_artwork_ids()
    {
        const string name = "Verified fixture title"; var facts = new Facts { Items = [Wiki(name, "Q12345", 2026, "PC")] };
        var artwork = new Artwork(); using var host = Host(facts, new Supplemental(Deku(name, 2026, "PC")), artwork);
        var owner = await Seed(host.Services, host.CreateClient(), name);

        await Preview(owner, new() { ReviewVersion = 2, WikidataId = "Q12345", SteamGridDbId = 456 });

        Assert.Equal(456, artwork.SelectedSteamGridDbId);
        using var rejected = await owner.Client.PostAsJsonAsync($"/api/games/{owner.Id}/metadata/preview", new GameMetadataLookupRequest { ReviewVersion = 2, LaunchBoxId = 10, SteamGridDbId = 456 });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Fact]
    public async Task Explicit_Steam_artwork_uses_only_Steam_images_and_never_queries_the_artwork_catalog()
    {
        const int appId = 100;
        const string existingLogo = "https://cdn2.steamgriddb.com/icon/aaaaaaaaaaaaaaaa.png";
        const string steamLogo = "https://shared.akamai.steamstatic.com/community_assets/images/apps/100/0123456789abcdef0123456789abcdef.jpg";
        const string steamHero = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/library_hero_2x.jpg?t=12345";
        const string steamCover = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/library_600x900_2x.jpg?t=12345";
        var steam = new PublicGameMetadata
        {
            Identity = new() { Source = "steam", SteamAppId = appId, Name = "Verified fixture title", Url = $"https://store.steampowered.com/app/{appId}/" },
            Fields = new() { ["logo"] = steamLogo, ["hero"] = steamHero, ["cover"] = steamCover },
            ArtworkOptions = new()
            {
                ["logo"] =
                [
                    new() { AssetId = "steam-logo-community", Value = steamLogo, Source = "steam", Url = $"https://store.steampowered.com/app/{appId}/" },
                    new() { AssetId = "steam-logo-store-page", Value = "https://shared.akamai.steamstatic.com/community_assets/images/apps/100/fedcba9876543210fedcba9876543210.jpg", Source = "steam", Url = $"https://store.steampowered.com/app/{appId}/" }
                ],
                ["hero"] =
                [
                    new() { AssetId = "steam-hero-store", Value = steamHero, Source = "steam", Url = $"https://store.steampowered.com/app/{appId}/" },
                    new() { AssetId = "steam-hero-panorama", Value = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/library_hero_2x_alt.jpg?t=12345", Source = "steam", Url = $"https://store.steampowered.com/app/{appId}/" }
                ]
            }
        };
        var facts = new Facts { Steam = steam };
        var artwork = new Artwork();
        using var host = Host(facts, new Supplemental(Deku(steam.Identity.Name, 2026, "PC")), artwork);
        var owner = await Seed(host.Services, host.CreateClient(), steam.Identity.Name, steamAppId: appId, logo: existingLogo);

        var preview = await Preview(owner, new() { ReviewVersion = 2, Overwrite = true, IncludeCritic = false, IncludeDurations = false, ArtworkProvider = "steam" });

        Assert.Equal(0, artwork.Reads);
        Assert.Equal(steamLogo, Assert.Single(preview.Fields, field => field.Field == "logo").Value.GetString());
        Assert.Equal(steamHero, Assert.Single(preview.Fields, field => field.Field == "hero").Value.GetString());
        Assert.Equal(steamCover, Assert.Single(preview.Fields, field => field.Field == "cover").Value.GetString());
        Assert.All(preview.Fields.Where(field => field.Field is "logo" or "hero" or "cover"), field => Assert.Equal("steam", field.Source));
        Assert.Equal(2, preview.ArtworkOptions["hero"].Count);
        Assert.All(preview.ArtworkOptions["hero"], option => Assert.Equal("hero", option.Role));
        Assert.Contains(preview.ArtworkOptions["logo"], option => option.Value == steamLogo && option.SelectionToken is not null);
    }

    [Fact]
    public async Task Steam_artwork_role_scope_keeps_other_roles_out_of_the_review()
    {
        const int appId = 100;
        var steam = new PublicGameMetadata
        {
            Identity = new() { Source = "steam", SteamAppId = appId, Name = "Verified fixture title", Url = $"https://store.steampowered.com/app/{appId}/" },
            Fields = new()
            {
                ["logo"] = "https://shared.akamai.steamstatic.com/community_assets/images/apps/100/0123456789abcdef0123456789abcdef.jpg",
                ["hero"] = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/library_hero_2x.jpg?t=12345",
                ["cover"] = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/library_600x900_2x.jpg?t=12345"
            }
        };
        var facts = new Facts { Steam = steam };
        using var host = Host(facts, new Supplemental(Deku(steam.Identity.Name, 2026, "PC")), new Artwork());
        var owner = await Seed(host.Services, host.CreateClient(), steam.Identity.Name, steamAppId: appId, logo: "https://cdn2.steamgriddb.com/icon/aaaaaaaaaaaaaaaa.png");

        var preview = await Preview(owner, new()
        {
            ReviewVersion = 2,
            Overwrite = true,
            IncludeCritic = false,
            IncludeDurations = false,
            ArtworkProvider = "steam",
            ArtworkRoles = ["hero"]
        });

        Assert.Contains(preview.Fields, field => field.Field == "hero");
        Assert.DoesNotContain(preview.Fields, field => field.Field is "logo" or "cover");
        Assert.Empty(preview.ArtworkOptions);
    }

    [Fact]
    public async Task SteamGridDB_images_are_only_saved_after_a_reviewed_role_choice()
    {
        const string name = "Verified fixture title";
        var facts = new Facts { Items = [Wiki(name, "Q12345", 2026, "PC")] };
        var artwork = new Artwork();
        using var host = Host(facts, new Supplemental(Deku(name, 2026, "PC")), artwork);
        var owner = await Seed(host.Services, host.CreateClient(), name, steamAppId: 100);
        var preview = await Preview(owner, new()
        {
            ReviewVersion = 2,
            Overwrite = true,
            IncludeCritic = false,
            IncludeDurations = false,
            ArtworkProvider = "steamgriddb",
            SteamGridDbId = 456,
            ArtworkRoles = ["logo"]
        });
        var option = Assert.Single(preview.ArtworkOptions["logo"]);
        Assert.Equal("logo", option.Role);
        Assert.Equal(456, option.SteamGridDbId);
        Assert.Equal("https://cdn2.steamgriddb.com/icon/0000000000000001.png", option.Value);

        using var missingChoice = await owner.Client.PostAsJsonAsync($"/api/games/{owner.Id}/metadata/apply",
            new GameMetadataApplyRequest { Token = preview.Token!, Fields = ["logo"] });
        Assert.Equal(HttpStatusCode.Conflict, missingChoice.StatusCode);

        using var saved = await owner.Client.PostAsJsonAsync($"/api/games/{owner.Id}/metadata/apply",
            new GameMetadataApplyRequest { Token = preview.Token!, Fields = ["logo"], ArtworkChoices = new() { ["logo"] = option.AssetId } });
        saved.EnsureSuccessStatusCode();
        var receipt = (await saved.Content.ReadFromJsonAsync<GameMetadataApplyDto>())!;
        Assert.Equal(option.Value, receipt.Game.Logo);
        Assert.Null(receipt.Game.Hero);
        Assert.Null(receipt.Game.Cover);
    }

    [Fact]
    public async Task SteamGridDB_dismissals_are_account_scoped_idempotent_and_undoable_without_saving_images()
    {
        const string name = "Verified fixture title";
        var facts = new Facts { Items = [Wiki(name, "Q12345", 2026, "PC")] };
        using var host = Host(facts, new Supplemental(Deku(name, 2026, "PC")), new Artwork());
        var owner = await Seed(host.Services, host.CreateClient(), name, steamAppId: 100);
        var request = new GameMetadataLookupRequest
        {
            ReviewVersion = 2,
            Overwrite = true,
            IncludeCritic = false,
            IncludeDurations = false,
            ArtworkProvider = "steamgriddb",
            SteamGridDbId = 456,
            ArtworkRoles = ["hero"]
        };
        var preview = await Preview(owner, request);
        var option = Assert.Single(preview.ArtworkOptions["hero"]);
        var preferencePath = $"/api/games/{owner.Id}/metadata/artwork-preferences";

        async Task<HttpResponseMessage> SetPreference(bool dismissed) =>
            await owner.Client.PutAsJsonAsync(preferencePath, new MetadataArtworkPreferenceRequest { Token = option.SelectionToken!, Dismissed = dismissed });

        using (var dismissed = await SetPreference(true)) dismissed.EnsureSuccessStatusCode();
        using (var dismissedAgain = await SetPreference(true)) dismissedAgain.EnsureSuccessStatusCode();
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            Assert.Single(await db.SteamGridDbArtworkDismissals.ToListAsync());
            Assert.Null((await db.Games.SingleAsync(game => game.Id == owner.Id)).Hero);
        }

        var filtered = await Preview(owner, request);
        Assert.DoesNotContain("hero", filtered.ArtworkOptions.Keys);
        using (var undone = await SetPreference(false)) undone.EnsureSuccessStatusCode();
        using (var undoneAgain = await SetPreference(false)) undoneAgain.EnsureSuccessStatusCode();
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            Assert.Empty(await db.SteamGridDbArtworkDismissals.ToListAsync());
        }
        var restored = await Preview(owner, request);
        Assert.Contains("hero", restored.ArtworkOptions.Keys);
    }

    [Fact]
    public async Task Collection_editor_saves_only_a_server_signed_artwork_candidate_for_the_current_game_and_role()
    {
        const string name = "Verified fixture title";
        var facts = new Facts { Items = [Wiki(name, "Q12345", 2026, "PC")] };
        using var host = Host(facts, new Supplemental(Deku(name, 2026, "PC")), new Artwork());
        var owner = await Seed(host.Services, host.CreateClient(), name, steamAppId: 100);
        var preview = await Preview(owner, new()
        {
            ReviewVersion = 2,
            Overwrite = true,
            IncludeCritic = false,
            IncludeDurations = false,
            ArtworkProvider = "steamgriddb",
            SteamGridDbId = 456,
            ArtworkRoles = ["cover"]
        });
        var option = Assert.Single(preview.ArtworkOptions["cover"]);
        var update = new
        {
            cover = option.Value,
            artworkChoiceTokens = new { cover = option.SelectionToken }
        };
        using (var mismatched = await owner.Client.PutAsJsonAsync($"/api/games/{owner.Id}", new
        {
            cover = "https://cdn2.steamgriddb.com/grid/bbbbbbbbbbbbbbbb.png",
            artworkChoiceTokens = new { cover = option.SelectionToken }
        }))
            Assert.Equal(HttpStatusCode.Conflict, mismatched.StatusCode);

        using var saved = await owner.Client.PutAsJsonAsync($"/api/games/{owner.Id}", update);
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        Assert.Equal(option.Value, (await db.Games.SingleAsync(game => game.Id == owner.Id)).Cover);
    }

    [Fact]
    public async Task Steam_artwork_is_rejected_without_a_linked_or_explicit_App_ID()
    {
        var facts = new Facts { Items = [Wiki("Unlinked fixture title", "Q12345", 2026, "PC")] };
        var artwork = new Artwork();
        using var host = Host(facts, new Supplemental(Deku("Unlinked fixture title", 2026, "PC")), artwork);
        var owner = await Seed(host.Services, host.CreateClient(), "Unlinked fixture title");

        using var response = await owner.Client.PostAsJsonAsync($"/api/games/{owner.Id}/metadata/preview", new GameMetadataLookupRequest { ReviewVersion = 2, ArtworkProvider = "steam" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, artwork.Reads);
    }

    [Fact]
    public async Task Multiple_artwork_sources_can_be_reviewed_and_applied_by_their_own_candidate_ID()
    {
        const int appId = 668580;
        const string name = "Atomic Heart";
        const string steamHero = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/668580/library_hero.jpg";
        var steam = new PublicGameMetadata
        {
            Identity = new() { Source = "steam", SteamAppId = appId, Name = name, Url = $"https://store.steampowered.com/app/{appId}/" },
            Fields = new() { ["hero"] = steamHero }
        };
        var facts = new Facts { Steam = steam };
        using var host = Host(facts, new Supplemental(Deku(name, 2026, "PC")), new Artwork());
        var owner = await Seed(host.Services, host.CreateClient(), name, steamAppId: appId);
        var restricted = await Preview(owner, new() { ReviewVersion = 2, Overwrite = true, ArtworkProvider = "all", ArtworkProviders = ["launchbox"], ArtworkRoles = ["hero"], IncludeCritic = false, IncludeDurations = false });
        Assert.Equal("launchbox", Assert.Single(restricted.ArtworkOptions["hero"]).Source);
        var review = await Preview(owner, new() { ReviewVersion = 2, Overwrite = true, ArtworkProvider = "all", ArtworkRoles = ["hero"], IncludeCritic = false, IncludeDurations = false });

        var choices = review.ArtworkOptions["hero"];
        Assert.Contains(choices, option => option.Source == "steam" && option.Value == steamHero);
        var launchBox = Assert.Single(choices, option => option.Source == "launchbox");
        using var saved = await owner.Client.PostAsJsonAsync($"/api/games/{owner.Id}/metadata/apply",
            new GameMetadataApplyRequest { Token = review.Token!, Fields = ["hero"], ArtworkChoices = new() { ["hero"] = launchBox.AssetId } });
        saved.EnsureSuccessStatusCode();
        Assert.Equal(launchBox.Value, (await saved.Content.ReadFromJsonAsync<GameMetadataApplyDto>())!.Game.Hero);
    }

    [Fact]
    public async Task SteamGridDB_choice_is_forwarded_and_cannot_be_replaced_by_Steam_or_another_catalog()
    {
        const string name = "Verified fixture title";
        var facts = new Facts { Items = [Wiki(name, "Q12345", 2026, "PC")] };
        var artwork = new Artwork();
        using var host = Host(facts, new Supplemental(Deku(name, 2026, "PC")), artwork);
        var owner = await Seed(host.Services, host.CreateClient(), name, steamAppId: 100);

        var preview = await Preview(owner, new() { ReviewVersion = 2, Overwrite = true, IncludeCritic = false, IncludeDurations = false, ArtworkProvider = "steamgriddb", SteamGridDbId = 456 });

        Assert.Equal("steamgriddb", artwork.SelectedProvider);
        Assert.Equal(456, artwork.SelectedSteamGridDbId);
        Assert.All(preview.Fields.Where(field => field.Field is "logo" or "hero" or "cover"), field => Assert.Equal("steamgriddb", field.Source));
    }

    [Fact]
    public async Task Official_catalog_choice_does_not_leak_linked_Steam_artwork()
    {
        const int appId = 100;
        const string name = "Verified fixture title";
        var facts = new Facts
        {
            Steam = new()
            {
                Identity = new() { Source = "steam", SteamAppId = appId, Name = name, Url = $"https://store.steampowered.com/app/{appId}/" },
                Fields = new()
                {
                    ["logo"] = "https://shared.akamai.steamstatic.com/community_assets/images/apps/100/0123456789abcdef0123456789abcdef.jpg",
                    ["hero"] = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/library_hero_2x.jpg?t=12345",
                    ["cover"] = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/library_600x900_2x.jpg?t=12345"
                }
            }
        };
        var artwork = new Artwork();
        using var host = Host(facts, new Supplemental(Deku(name, 2026, "PC")), artwork);
        var owner = await Seed(host.Services, host.CreateClient(), name, steamAppId: appId);

        var preview = await Preview(owner, new() { ReviewVersion = 2, Overwrite = true, IncludeCritic = false, IncludeDurations = false, ArtworkProvider = "official" });

        Assert.Equal("official", artwork.SelectedProvider);
        Assert.Equal(3, preview.Fields.Count(field => field.Field is "logo" or "hero" or "cover"));
        Assert.All(preview.Fields.Where(field => field.Field is "logo" or "hero" or "cover"), field => Assert.Equal("dekudeals", field.Source));
    }

    [Fact]
    public async Task A_linked_Steam_game_still_checks_SteamGridDB_for_a_high_resolution_logo()
    {
        const int appId = 100; const string name = "Verified fixture title";
        var steam = new PublicGameMetadata
        {
            Identity = new() { Source = "steam", Name = name, SteamAppId = appId, ReleaseYear = 2026, Platforms = ["PC"], Url = $"https://store.steampowered.com/app/{appId}/" },
            Fields = new()
            {
                ["name"] = name,
                ["developer"] = "Verified studio",
                ["released"] = "2026-11-05",
                ["logo"] = "https://shared.akamai.steamstatic.com/community_assets/images/apps/100/0123456789abcdef0123456789abcdef.jpg",
                ["hero"] = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/library_hero_2x.jpg",
                ["cover"] = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/library_600x900_2x.jpg"
            }
        };
        var facts = new Facts { Steam = steam }; var images = new Artwork(); var deku = new Supplemental(Deku(name, 2026, "PC"));
        using var host = Host(facts, deku, images); var owner = await Seed(host.Services, host.CreateClient(), name, steamAppId: appId);

        await Preview(owner, new() { ReviewVersion = 2, IncludeCritic = false, IncludeDurations = false });

        Assert.Equal(new[] { "cover", "logo" }, images.Fields.Order(StringComparer.Ordinal));
        Assert.Null(images.SelectedSteamGridDbId);
        Assert.DoesNotContain("hero", images.Fields);
    }

    [Fact]
    public async Task A_known_1998_N64_edition_never_borrows_2026_Deku_critic_or_hours()
    {
        var facts = new Facts { Items = [Wiki(Ocarina, "Q213911", 1998, "Nintendo 64"), Wiki(Ocarina, "Q140140365", 2026, "Switch 2")] }; var deku = new Supplemental(Deku(Ocarina, 2026, "Switch 2")); var images = new Artwork();
        using var host = Host(facts, deku, images); var owner = await Seed(host.Services, host.CreateClient(), Ocarina, "1998-11-21", "N64");
        var preview = await Preview(owner);
        Assert.Contains("editionMismatch", preview.Notices); Assert.DoesNotContain(preview.Fields, field => field.Source == "dekudeals" || field.Field is "critic" or "story" or "completion"); Assert.Equal(1998, images.Edition!.ReleaseYear); Assert.Equal(new[] { "N64" }, images.Edition.Platforms);
    }

    [Theory]
    [InlineData("Tomodachi Life: Living the Dream", "Nintendo Switch")]
    [InlineData("Marvel’s Wolverine", "PlayStation 5")]
    [InlineData("Grand Theft Auto VI", "PlayStation 5")]
    public async Task Missing_date_and_artwork_still_query_Deku_when_critic_and_hours_are_already_filled(string name, string platform)
    {
        var wiki = Wiki(name, "Q12345", 2026, platform); wiki.Fields.Remove("released");
        var facts = new Facts { Items = [wiki] }; var deku = new Supplemental(Deku(name, 2026, platform)); var images = new Artwork();
        using var host = Host(facts, deku, images); var owner = await Seed(host.Services, host.CreateClient(), name, platform: platform, filled: true);
        var preview = await Preview(owner, new() { ReviewVersion = 2, IncludeCritic = false, IncludeDurations = false });
        Assert.Equal(1, deku.Reads); Assert.Equal("dekudeals", preview.Fields.Single(field => field.Field == "released").Source); Assert.Equal(3, preview.Fields.Count(field => field.Field is "logo" or "hero" or "cover"));
        Assert.DoesNotContain(preview.Fields, field => field.Field is "critic" or "story" or "completion"); Assert.DoesNotContain(preview.Fields, field => field.Field == "developer" && field.Value.GetString()!.Contains("artwork-provider", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Owned_PS5_platform_narrows_multiplatform_artwork_without_changing_the_account_catalog()
    {
        const string name = "Grand Theft Auto VI"; var facts = new Facts { Items = [Wiki(name, "Q23648408", 2026, "PlayStation 5", "Xbox Series X|S")] }; var deku = new Supplemental(Deku(name, 2026, "PlayStation 5", "Xbox Series X|S")); var images = new Artwork();
        using var host = Host(facts, deku, images); var owner = await Seed(host.Services, host.CreateClient(), name, platform: "PS5");
        await Preview(owner); Assert.Equal(new[] { "PS5" }, images.Edition!.Platforms);
    }

    [Fact]
    public async Task A_provider_502_is_visible_with_its_retry_window_even_when_other_sources_succeed()
    {
        const string name = "Verified fixture title"; var facts = new Facts { Failed = true }; var deku = new Supplemental(Deku(name, 2026, "PS5")); var images = new Artwork(false);
        using var host = Host(facts, deku, images); var owner = await Seed(host.Services, host.CreateClient(), name, platform: "PS5");
        var preview = await Preview(owner, new() { ReviewVersion = 2, IncludeArtwork = false });
        Assert.Contains("wikidataUnavailable", preview.Notices); Assert.DoesNotContain("noChanges", preview.Notices); Assert.Equal(90, preview.RetryAfterSeconds); Assert.Contains(preview.Fields, field => field.Field == "critic" && field.Value.GetInt32() == 95);
    }

    private static GameMetadataLookupRequest Unified(Action<GameMetadataLookupRequest>? change = null)
    {
        var request = new GameMetadataLookupRequest { ReviewVersion = 2, Overwrite = true, Unified = true, ArtworkProvider = "all" };
        change?.Invoke(request); return request;
    }
    private static PublicGameMetadata SteamGame(string name, int appId, int year) => new()
    {
        Identity = new() { Source = "steam", SteamAppId = appId, Name = name, ReleaseYear = year, Platforms = ["PC"], Url = $"https://store.steampowered.com/app/{appId}/" },
        Fields = new() { ["name"] = name, ["released"] = $"{year}-11-05", ["developer"] = "Store studio", ["hero"] = $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/library_hero.jpg" }
    };

    [Theory]
    [InlineData("Epic Games")]
    [InlineData("Emulator")]
    [InlineData(null)]
    public async Task A_unified_review_finds_Steam_for_an_unlinked_game_and_shows_its_images_first(string? platform)
    {
        var steam = SteamGame("Amber Trail", 100, 2025); var facts = new Facts { Steam = steam, Store = [steam.Identity] };
        using var host = Host(facts, new Supplemental(Deku("Amber Trail", 2025, "PC", "Switch")), new Artwork());
        var owner = await Seed(host.Services, host.CreateClient(), "Amber Trail", platform: platform);
        var preview = await Preview(owner, Unified());
        Assert.Equal("Store studio", preview.Fields.Single(field => field.Field == "developer").Value.GetString());
        Assert.Equal(20, preview.Fields.Single(field => field.Field == "story").Value.GetInt32());
        Assert.Equal("steam", preview.ArtworkOptions["hero"][0].Source); Assert.Contains(preview.ArtworkOptions["hero"], option => option.Source != "steam");
        var game = Assert.Single(preview.Candidates); Assert.True(game.Selected); Assert.Contains(game.Sources, source => source.DekuDealsSlug == "verified-edition");
        Assert.DoesNotContain("editionMismatch", preview.Notices);
    }

    [Theory]
    [InlineData("capsule_616x353.jpg", "store,panorama")]
    [InlineData("hash/header_alt_assets_4_2x.jpg", "panorama,store")]
    public async Task A_unified_review_recommends_its_first_image_and_leaves_event_posters_and_community_icons_for_the_end(string storeFile, string order)
    {
        const string root = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/", icon = "https://shared.akamai.steamstatic.com/community_assets/images/apps/100/0123456789abcdef0123456789abcdef.jpg";
        var steam = SteamGame("Amber Trail", 100, 2025); steam.Fields["logo"] = icon; steam.Fields["hero"] = root + storeFile;
        GameArtworkAsset Hero(string kind, string file) => new() { AssetId = "steam-hero-" + kind, Value = root + file, Source = "steam", Url = steam.Identity.Url };
        steam.ArtworkOptions["hero"] = [Hero("store", storeFile), Hero("panorama", "library_hero_2x.jpg")];
        using var host = Host(new Facts { Steam = steam, Store = [steam.Identity] }, new Supplemental(Deku("Amber Trail", 2025, "PC")), new Artwork());
        var owner = await Seed(host.Services, host.CreateClient(), "Amber Trail", platform: "Steam", steamAppId: 100, logo: "https://cdn2.steamgriddb.com/icon/aaaaaaaaaaaaaaaa.png");
        var preview = await Preview(owner, Unified());
        foreach (var role in new[] { "logo", "hero" })
        {
            var field = preview.Fields.Single(item => item.Field == role); var first = preview.ArtworkOptions[role][0];
            Assert.Equal(first.Value, field.Value.GetString()); Assert.Equal(first.Source, field.Source); Assert.Equal(first.Url, field.Url);
        }
        Assert.Equal(icon, preview.ArtworkOptions["logo"][^1].Value); Assert.NotEqual("steam", preview.ArtworkOptions["logo"][0].Source);
        var kinds = preview.ArtworkOptions["hero"].Where(option => option.Source == "steam").Select(option => option.AssetId["steam-hero-".Length..]);
        Assert.Equal(order, string.Join(',', kinds));
        if (order.StartsWith("store", StringComparison.Ordinal)) Assert.Equal("steam", preview.ArtworkOptions["hero"][1].Source);
        else Assert.Contains("_alt_assets", preview.ArtworkOptions["hero"][^1].Value);
    }

    [Fact]
    public async Task A_console_copy_never_takes_the_PC_store_identity()
    {
        var steam = SteamGame("Amber Trail", 100, 2025); var wiki = Wiki("Amber Trail", "Q100", 2025, "Nintendo Switch"); wiki.Identity.SteamAppId = 100;
        using var host = Host(new Facts { Steam = steam, Store = [steam.Identity], Items = [wiki] }, new Supplemental(Deku("Amber Trail", 2025, "Switch")), new Artwork());
        var owner = await Seed(host.Services, host.CreateClient(), "Amber Trail", platform: "Nintendo Switch");
        var preview = await Preview(owner, Unified());
        Assert.Equal("Verified studio 2025", preview.Fields.Single(field => field.Field == "developer").Value.GetString());
        Assert.DoesNotContain(preview.Fields, field => field.Source == "steam");
    }

    [Fact]
    public async Task Another_search_title_never_renames_the_game_by_itself_and_invalid_searches_are_rejected()
    {
        var steam = SteamGame("Amber Trail", 100, 2025); var facts = new Facts { Steam = steam, Store = [steam.Identity] };
        using var host = Host(facts, new Supplemental(Deku("Amber Trail", 2025, "PC")), new Artwork());
        var owner = await Seed(host.Services, host.CreateClient(), "Amber Trail Remake");
        Assert.DoesNotContain((await Preview(owner, Unified())).Fields, field => field.Source == "steam"); Assert.Equal("Amber Trail Remake", facts.Searched);
        var preview = await Preview(owner, Unified(request => request.SearchName = " Amber Trail "));
        Assert.Equal("Amber Trail", facts.Searched);
        Assert.Equal("Amber Trail Remake", preview.Fields.Single(field => field.Field == "name").Current.GetString());
        foreach (var invalid in new[] { Unified(request => request.SearchName = " "), Unified(request => request.SearchName = new string('a', 251)), Unified(request => { request.ReviewVersion = 1; request.ArtworkProvider = null; }) })
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.Client.PostAsJsonAsync($"/api/games/{owner.Id}/metadata/preview", invalid)).StatusCode);
    }

    [Fact]
    public async Task The_App_ID_published_by_Wikidata_links_a_game_whose_store_title_differs()
    {
        var steam = SteamGame("S.T.A.L.K.E.R. 2: Heart of Fixture", 100, 2024); var wiki = Wiki("Stalker 2", "Q100", 2024, "PC"); wiki.Identity.SteamAppId = 100;
        using var host = Host(new Facts { Steam = steam, Items = [wiki] }, new Supplemental(Deku("S.T.A.L.K.E.R. 2: Heart of Fixture", 2024, "PC")), new Artwork());
        var owner = await Seed(host.Services, host.CreateClient(), "STALKER 2");
        var preview = await Preview(owner, Unified());
        Assert.Equal("steam", preview.Fields.Single(field => field.Field == "developer").Source); Assert.Contains(preview.Fields, field => field.Field == "story");
        Assert.DoesNotContain("editionMismatch", preview.Notices); Assert.True(Assert.Single(preview.Candidates).Selected);
    }

    [Fact]
    public async Task Only_a_confirmed_catalog_page_settles_a_year_mismatch()
    {
        var facts = new Facts { Steam = SteamGame("Amber Trail", 100, 2022) };
        using var host = Host(facts, new Supplemental(Deku("Amber Trail", 2018, "PlayStation 4")), new Artwork());
        var owner = await Seed(host.Services, host.CreateClient(), "Amber Trail", steamAppId: 100);
        var doubtful = await Preview(owner, Unified()); Assert.Contains("editionMismatch", doubtful.Notices); Assert.DoesNotContain(doubtful.Fields, field => field.Field == "story");
        Assert.Contains("editionMismatch", (await Preview(owner, Unified(request => request.DekuDealsSlug = "verified-edition"))).Notices);
        var chosen = await Preview(owner, Unified(request => { request.DekuDealsSlug = "verified-edition"; request.ConfirmDekuDeals = true; }));
        Assert.DoesNotContain("editionMismatch", chosen.Notices); Assert.Contains(chosen.Fields, field => field.Field == "story");
        Assert.Equal("2022-11-05", chosen.Fields.Single(field => field.Field == "released").Value.GetString());
    }

    [Theory]
    [InlineData(new[] { 100 }, "Someone else", new int[0], "Store studio", 11)]
    [InlineData(new int[0], "Store Studio", new[] { 200 }, "Other studio", 11)]
    [InlineData(new int[0], "Store studio", new int[0], "Store studio", null)]
    [InlineData(new[] { 300 }, "Store studio", new[] { 200 }, "Other studio", null)]
    public async Task Two_catalog_games_with_the_same_title_are_settled_only_by_published_Steam_evidence(int[] firstApps, string firstDeveloper, int[] secondApps, string secondDeveloper, int? story)
    {
        PublicGameMetadata Page(string slug, int hours, int[] apps, string developer)
        {
            var page = Deku("Amber Trail", 2018, "PC", "Switch");
            page.Identity.DekuDealsSlug = slug; page.Identity.Url = "https://www.dekudeals.com/items/" + slug;
            page.Fields["story"] = hours; page.SourceHours["story"] = hours; page.SteamAppIds = apps.ToList(); page.ListedDeveloper = developer;
            return page;
        }
        var catalog = new SameTitleCatalog(Page("amber-trail", 11, firstApps, firstDeveloper), Page("amber-trail-k3x9", 2, secondApps, secondDeveloper));
        using var host = Host(new Facts { Steam = SteamGame("Amber Trail", 100, 2011) }, catalog, new Artwork());
        var owner = await Seed(host.Services, host.CreateClient(), "Amber Trail", steamAppId: 100);
        var preview = await Preview(owner, Unified());
        Assert.Equal(story, preview.Fields.SingleOrDefault(field => field.Field == "story")?.Value.GetInt32());
        Assert.Equal(story is null, preview.Notices.Contains("chooseDurationIdentity")); Assert.DoesNotContain("editionMismatch", preview.Notices);
    }

    private sealed class SlowSteam(PublicGameMetadata steam) : IPublicGameMetadataProvider
    {
        public TaskCompletionSource CatalogAsked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<List<GameMetadataIdentityDto>> SearchSteamAsync(string name, CancellationToken token) => Task.FromResult(new List<GameMetadataIdentityDto> { steam.Identity });
        public async Task<PublicGameMetadata?> SteamAsync(int id, bool images, CancellationToken token, bool includeArtworkAlternatives = false) { await CatalogAsked.Task.WaitAsync(TimeSpan.FromSeconds(5), token); return steam; }
        public Task<List<PublicGameMetadata>> WikidataAsync(string name, int? appId, CancellationToken token, string? selectedId = null, bool forceRefresh = false) => Task.FromResult(new List<PublicGameMetadata>());
    }
    private sealed class AskedCatalog(SlowSteam steam, PublicGameMetadata value) : IGameDurationProvider
    {
        public int Reads { get; private set; }
        public Task<GameDurationLookup> LookupAsync(string name, string? selectedSlug, CancellationToken token, bool forceRefresh = false) { Reads++; steam.CatalogAsked.TrySetResult(); return Task.FromResult(new GameDurationLookup { Metadata = value, Matches = [value.Identity], IdentityConfirmed = true }); }
    }

    [Fact]
    public async Task The_catalog_is_asked_while_Steam_is_still_answering_and_only_once()
    {
        var steam = new SlowSteam(SteamGame("Amber Trail", 100, 2025)); var catalog = new AskedCatalog(steam, Deku("Amber Trail", 2025, "PC"));
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPublicGameMetadataProvider>(); services.AddSingleton<IPublicGameMetadataProvider>(steam);
            services.RemoveAll<IGameDurationProvider>(); services.AddSingleton<IGameDurationProvider>(catalog);
            services.RemoveAll<IGameArtworkProvider>(); services.AddSingleton<IGameArtworkProvider>(new Artwork());
        }));
        var preview = await Preview(await Seed(host.Services, host.CreateClient(), "Amber Trail"), Unified());
        Assert.Equal("Store studio", preview.Fields.Single(field => field.Field == "developer").Value.GetString());
        Assert.Contains(preview.Fields, field => field.Field == "story"); Assert.Equal(1, catalog.Reads);
    }
}
