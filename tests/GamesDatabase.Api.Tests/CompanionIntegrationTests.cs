using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GamesDatabase.Api.Authentication;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Xunit;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Tests.Fixtures;
using Microsoft.AspNetCore.TestHost;

namespace GamesDatabase.Api.Tests;

public sealed class CompanionEnabledFactory : GamesDatabaseApiFactory
{
    public MetadataSteamFixture Steam { get; } = new();
    private sealed class Sources : IPublicGameMetadataProvider
    {
        public Task<List<GameMetadataIdentityDto>> SearchSteamAsync(string name, CancellationToken token) =>
            Task.FromResult(new List<GameMetadataIdentityDto> { new() { Source = "steam", Name = name, SteamAppId = 570, Url = "https://store.steampowered.com/app/570/" } });
        public Task<PublicGameMetadata?> SteamAsync(int id, bool artwork, CancellationToken token, bool includeArtworkAlternatives = false) =>
            Task.FromResult<PublicGameMetadata?>(new() { Identity = new() { Source = "steam", Name = "Autofill Steam fixture", SteamAppId = id, Url = $"https://store.steampowered.com/app/{id}/" }, Fields = new() { ["developer"] = "Fixture studio" } });
        public Task<List<PublicGameMetadata>> WikidataAsync(string name, int? id, CancellationToken token, string? selectedId = null, bool forceRefresh = false) =>
            Task.FromResult(new List<PublicGameMetadata>());
    }
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Companion:Enabled"] = "true" }));
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ISteamApiService>(Steam);
            services.AddSingleton<ISteamStoreService>(Steam);
            services.AddSingleton<IPublicGameMetadataProvider>(new Sources());
        });
    }
}

public sealed class CompanionIntegrationTests : IDisposable
{
    private const string Redirect = "http://127.0.0.1:49152/oauth/callback";
    private const string Verifier = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~";
    private const string Root = "/api/integrations/companion/v1/";
    private static readonly string Challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));
    // One server per test: the limit of requests per minute is part of what runs here.
    private readonly CompanionEnabledFactory _factory = new();
    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Independent_devices_are_owned_and_revoked_individually()
    {
        using var a = await WebClient("HouseholdUserA");
        using var b = await WebClient("HouseholdUserB");
        var first = await Connect(a, "Fixture PC one");
        var second = await Connect(a, "Fixture PC two");
        Assert.NotEqual(first.Id, second.Id);
        Assert.NotEqual(first.Token, second.Token);
        Assert.Equal(HttpStatusCode.OK, await Me(first.Token));
        Assert.Equal(HttpStatusCode.OK, await Me(second.Token));
        var devices = await a.GetFromJsonAsync<List<CompanionDeviceDto>>(Root + "devices");
        Assert.Contains(devices!, x => x.Id == first.Id);
        Assert.Contains(devices!, x => x.Id == second.Id);
        var listed = Assert.Single(devices!, x => x.Id == first.Id);
        Assert.NotNull(listed.LastUsedAt);
        Assert.Equal(listed.LastUsedAt.Value.AddDays(365), listed.ExpiresAt);
        var otherDevices = await b.GetFromJsonAsync<List<CompanionDeviceDto>>(Root + "devices");
        Assert.DoesNotContain(otherDevices!, x => x.Id == first.Id || x.Id == second.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync(Root + $"devices/{first.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Me(first.Token));
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync(Root + $"devices/{first.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await Me(first.Token));
        Assert.Equal(HttpStatusCode.OK, await Me(second.Token));
        using var deviceClient = ClientWithToken(second.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await deviceClient.GetAsync(Root + "devices")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await deviceClient.GetAsync("/api/integrations/household/v1/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await deviceClient.GetAsync("/api/games")).StatusCode);
    }

    [Fact]
    public async Task Code_is_bound_to_redirect_and_verifier_and_consumed_once()
    {
        using var a = await WebClient("HouseholdUserA");
        var code = await Authorize(a, "Fixture code");
        using var client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await Exchange(client, code, "http://127.0.0.1:49153/oauth/callback", Verifier)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Exchange(client, code, Redirect, new string('x', 43))).StatusCode);
        var good = await Exchange(client, code, Redirect, Verifier);
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        Assert.Equal("no-store", good.Headers.CacheControl!.ToString());
        var issued = await good.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(900, issued.GetProperty("expiresIn").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await Exchange(client, code, Redirect, Verifier)).StatusCode);
    }

    [Fact]
    public async Task Expiration_is_enforced_by_authentication_and_expired_codes_cannot_be_exchanged()
    {
        using var a = await WebClient("HouseholdUserA");
        var device = await Connect(a, "Fixture expiry");
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            await db.CompanionGrants.Where(x => x.Id == device.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastUsedAt, DateTime.UtcNow.AddDays(-364)));
        }
        Assert.Equal(HttpStatusCode.OK, await Me(device.Token));
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            await db.CompanionGrants.Where(x => x.Id == device.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastUsedAt, DateTime.UtcNow.AddDays(-365)));
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await Me(device.Token));
        var absolute = await Connect(a, "Fixture absolute expiry");
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            await db.CompanionGrants.Where(x => x.Id == absolute.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.AccessExpiresAt, DateTime.UtcNow.AddSeconds(-1)));
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await Me(absolute.Token));
        var code = await Authorize(a, "Fixture expired code");
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            await db.CompanionGrants.Where(x => x.DeviceName == "Fixture expired code")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CodeExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        }
        using var client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await Exchange(client, code, Redirect, Verifier)).StatusCode);
    }

    [Fact]
    public async Task Simultaneous_redemption_issues_at_most_one_credential()
    {
        using var a = await WebClient("HouseholdUserA");
        var code = await Authorize(a, "Fixture concurrent");
        using var one = _factory.CreateClient();
        using var two = _factory.CreateClient();
        var replies = await Task.WhenAll(Exchange(one, code, Redirect, Verifier), Exchange(two, code, Redirect, Verifier));
        Assert.Single(replies, x => x.StatusCode == HttpStatusCode.OK);
        Assert.All(replies, x => Assert.Contains(x.StatusCode, new[] {
            HttpStatusCode.OK, HttpStatusCode.BadRequest, HttpStatusCode.ServiceUnavailable }));
    }

    [Fact]
    public async Task Device_disconnect_is_self_scoped_even_under_concurrent_requests()
    {
        using var a = await WebClient("HouseholdUserA");
        var first = await Connect(a, "Fixture self disconnect");
        var second = await Connect(a, "Fixture self remaining");
        using var one = ClientWithToken(first.Token);
        using var two = ClientWithToken(first.Token);
        var replies = await Task.WhenAll(one.DeleteAsync(Root + "me"), two.DeleteAsync(Root + "me"));
        Assert.Contains(replies, x => x.StatusCode == HttpStatusCode.NoContent);
        Assert.All(replies, x => Assert.Contains(x.StatusCode, new[] {
            HttpStatusCode.NoContent, HttpStatusCode.Unauthorized, HttpStatusCode.ServiceUnavailable }));
        Assert.Equal(HttpStatusCode.Unauthorized, await Me(first.Token));
        Assert.Equal(HttpStatusCode.OK, await Me(second.Token));
        using var secondClient = ClientWithToken(second.Token);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await secondClient.DeleteAsync(Root + $"devices/{first.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Me(second.Token));
    }

    [Fact]
    public async Task Renewal_replaces_both_tokens_and_keeps_the_device()
    {
        using var web = await WebClient("HouseholdUserA");
        var device = await Connect(web, "Fixture renewal");
        var renewed = await Renewed(device.Id, device.Refresh);
        Assert.Equal(device.Id, renewed.Id);
        Assert.Equal(device.Catalog, renewed.Catalog);
        Assert.NotEqual(device.Refresh, renewed.Refresh);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var grant = await scope.ServiceProvider.GetRequiredService<GamesDbContext>().CompanionGrants
                .SingleAsync(x => x.Id == device.Id);
            Assert.Equal(32, grant.RenewalKey.Length);
            Assert.Equal("gdr_" + WebEncoders.Base64UrlEncode(
                HMACSHA256.HashData(grant.RenewalKey, Encoding.UTF8.GetBytes(device.Refresh))), renewed.Refresh);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await Me(device.Token));
        Assert.Equal(HttpStatusCode.OK, await Me(renewed.Token));
    }

    [Fact]
    public async Task A_lost_answer_can_be_asked_for_again_but_an_older_token_ends_the_permission()
    {
        using var web = await WebClient("HouseholdUserA");
        var device = await Connect(web, "Fixture lost answer");
        var first = await Renewed(device.Id, device.Refresh);
        var received = await Renewed(device.Id, device.Refresh);
        Assert.Equal(first.Refresh, received.Refresh);
        var next = await Renewed(device.Id, received.Refresh);
        Assert.Equal(HttpStatusCode.OK, await Me(next.Token));
        Assert.Equal("invalid_grant", await RenewalError(device.Id, device.Refresh));
        Assert.Equal(HttpStatusCode.Unauthorized, await Me(next.Token));
        Assert.Equal("invalid_grant", await RenewalError(device.Id, next.Refresh));
    }

    [Fact]
    public async Task Simultaneous_renewals_leave_the_device_connected()
    {
        using var web = await WebClient("HouseholdUserA");
        var device = await Connect(web, "Fixture simultaneous");
        var replies = await Task.WhenAll(Renew(device.Id, device.Refresh), Renew(device.Id, device.Refresh));
        var first = await Read(replies[0]);
        var second = await Read(replies[1]);
        Assert.Equal(first.Refresh, second.Refresh);
        var current = first;
        for (var i = 0; i < 3; i++) current = await Renewed(device.Id, current.Refresh);
        Assert.Equal(HttpStatusCode.OK, await Me(current.Token));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Retry_answers_both_allow_further_renewals(bool concurrent, bool useSecond)
    {
        using var web = await WebClient("HouseholdUserA");
        var device = await Connect(web, "Fixture retry");
        HttpResponseMessage[] responses;
        if (concurrent)
            responses = await Task.WhenAll(Renew(device.Id, device.Refresh), Renew(device.Id, device.Refresh));
        else
            responses = [await Renew(device.Id, device.Refresh), await Renew(device.Id, device.Refresh)];
        var first = await Read(responses[0]);
        var second = await Read(responses[1]);
        Assert.Equal(first.Refresh, second.Refresh);
        var current = useSecond ? second : first;
        for (var i = 0; i < 3; i++) current = await Renewed(device.Id, current.Refresh);
        Assert.Equal(HttpStatusCode.OK, await Me(current.Token));
    }

    [Fact]
    public async Task Delayed_previous_token_is_accepted_until_grace_expires()
    {
        using var web = await WebClient("HouseholdUserA");
        var device = await Connect(web, "Fixture delayed");
        var renewed = await Renewed(device.Id, device.Refresh);
        Assert.Equal(HttpStatusCode.OK, await Me(renewed.Token));
        DateTime deadline;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var grant = await scope.ServiceProvider.GetRequiredService<GamesDbContext>().CompanionGrants
                .SingleAsync(x => x.Id == device.Id);
            deadline = grant.PreviousRefreshExpiresAt!.Value;
            Assert.InRange(deadline, DateTime.UtcNow.AddMinutes(1), DateTime.UtcNow.AddMinutes(2));
        }
        var retry = await Renewed(device.Id, device.Refresh);
        Assert.Equal(renewed.Refresh, retry.Refresh);
        Assert.Equal(HttpStatusCode.OK, await Me(retry.Token));
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var grant = await db.CompanionGrants.SingleAsync(x => x.Id == device.Id);
            Assert.Equal(deadline, grant.PreviousRefreshExpiresAt);
            grant.PreviousRefreshExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        Assert.Equal("invalid_grant", await RenewalError(device.Id, device.Refresh));
        Assert.Equal(HttpStatusCode.Unauthorized, await Me(retry.Token));
        Assert.Equal("invalid_grant", await RenewalError(device.Id, retry.Refresh));
    }

    [Fact]
    public async Task Invalid_access_tokens_are_limited_before_authentication_without_affecting_other_paths()
    {
        _ = _factory.CreateClient();
        for (var i = 0; i < 61; i++)
        {
            var token = "gda_" + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            var result = await SendFromAddress(Root + "me", token);
            Assert.Equal(i == 60 ? 429 : 401, result);
        }
        Assert.Equal(401, await SendFromAddress("/api/games", null));
    }

    [Fact]
    public async Task Companion_request_is_counted_once()
    {
        using var web = await WebClient("HouseholdUserA");
        var device = await Connect(web, "Fixture quota");
        for (var i = 0; i < 61; i++)
            Assert.Equal(i == 60 ? 429 : 200, await SendFromAddress(Root + "me", device.Token));
    }

    private async Task<int> SendFromAddress(string path, string? token)
    {
        var response = await _factory.Server.SendAsync(context =>
        {
            context.Request.Method = "GET";
            context.Request.Path = path;
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.42");
            if (token is not null) context.Request.Headers.Authorization = "Bearer " + token;
        });
        return response.Response.StatusCode;
    }

    [Fact]
    public async Task Renewal_lasts_a_year_from_the_last_use_and_ends_when_the_device_is_removed()
    {
        using var web = await WebClient("HouseholdUserA");
        var device = await Connect(web, "Fixture year");
        await LastUsed(device.Id, DateTime.UtcNow.AddDays(-364));
        var renewed = await Renewed(device.Id, device.Refresh);
        await LastUsed(device.Id, DateTime.UtcNow.AddDays(-365));
        Assert.Equal("invalid_grant", await RenewalError(device.Id, renewed.Refresh));
        var removed = await Connect(web, "Fixture removed");
        Assert.Equal(HttpStatusCode.NoContent, (await web.DeleteAsync(Root + $"devices/{removed.Id}")).StatusCode);
        Assert.Equal("invalid_grant", await RenewalError(removed.Id, removed.Refresh));
        // Wrong shapes and unknown devices learn nothing, and harm no one.
        var other = await Connect(web, "Fixture other");
        Assert.Equal("invalid_grant", await RenewalError(Guid.NewGuid(), other.Refresh));
        Assert.Equal("invalid_grant", await RenewalError(other.Id, "gdr_short"));
        Assert.Equal("invalid_grant", await RenewalError(other.Id, null));
        await Renewed(other.Id, other.Refresh);
    }

    [Fact]
    public async Task Catalog_has_only_the_games_of_its_account_and_needs_its_own_permission()
    {
        using var a = await WebClient("HouseholdUserA");
        using var b = await WebClient("HouseholdUserB");
        var first = await Connect(a, "Fixture catalog one", "catalog.match.read");
        var second = await Connect(a, "Fixture catalog two", "sessions.write catalog.match.read");
        var other = await Connect(b, "Fixture catalog other", "catalog.match.read");
        Assert.Equal(first.Catalog, second.Catalog);
        Assert.NotEqual(first.Catalog, other.Catalog);
        using var mine = ClientWithToken(first.Token);
        using var theirs = ClientWithToken(other.Token);
        var text = await mine.GetStringAsync(Root + "catalog");
        var catalog = JsonSerializer.Deserialize<CompanionCatalogDto>(text, JsonSerializerOptions.Web)!;
        Assert.Equal(first.Catalog, catalog.CatalogId);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var expected = await db.Games.Where(x => x.User.Username == "HouseholdUserA").OrderBy(x => x.Id).Select(x => x.Id).ToListAsync();
            Assert.NotEmpty(expected);
            Assert.Equal(expected, catalog.Games.Select(x => x.Id));
        }
        using var json = JsonDocument.Parse(text);
        Assert.All(json.RootElement.GetProperty("games").EnumerateArray().SelectMany(x => x.EnumerateObject()),
            x => Assert.Contains(x.Name, new[] { "id", "name", "platform", "steamAppId" }));
        var others = await theirs.GetFromJsonAsync<CompanionCatalogDto>(Root + "catalog");
        Assert.Empty(others!.Games.Select(x => x.Id).Intersect(catalog.Games.Select(x => x.Id)));
        using var writer = ClientWithToken((await Connect(a, "Fixture no catalog")).Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await writer.GetAsync(Root + "catalog")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await a.GetAsync(Root + "catalog")).StatusCode);
    }

    [Fact]
    public async Task Database_keeps_only_hashed_code_and_credential()
    {
        using var a = await WebClient("HouseholdUserA");
        var code = await Authorize(a, "Fixture hashed");
        using var anonymous = _factory.CreateClient();
        var response = await Exchange(anonymous, code, Redirect, Verifier);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = body.GetProperty("deviceId").GetGuid();
        var token = body.GetProperty("accessToken").GetString()!;
        var refresh = body.GetProperty("refreshToken").GetString()!;
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var stored = await db.CompanionGrants.SingleAsync(x => x.Id == id);
        Assert.NotEqual(code, stored.CodeHash);
        Assert.NotEqual(token, stored.AccessTokenHash);
        Assert.Equal(64, stored.CodeHash.Length);
        Assert.Equal(64, stored.AccessTokenHash!.Length);
        Assert.NotEqual(refresh, stored.RefreshTokenHash);
        Assert.Equal(64, stored.RefreshTokenHash!.Length);
    }

    [Fact]
    public async Task Approval_requires_web_identity_explicit_consent_and_known_scopes()
    {
        using var anonymous = _factory.CreateClient();
        var request = Request("Fixture denied");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(Root + "authorize", request)).StatusCode);
        using var a = await WebClient("HouseholdUserA");
        request.Approved = false;
        var denial = await a.PostAsJsonAsync(Root + "authorize", request);
        var denied = await denial.Content.ReadFromJsonAsync<JsonElement>();
        var query = QueryHelpers.ParseQuery(new Uri(denied.GetProperty("redirectUrl").GetString()!).Query);
        Assert.Equal("access_denied", query["error"]);
        Assert.False(query.ContainsKey("code"));
        request.Approved = true;
        request.Scope = "games.read";
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync(Root + "authorize", request)).StatusCode);
        request.Scope = "sessions.read catalog.match.read sessions.write";
        var approved = await a.PostAsJsonAsync(Root + "authorize", request);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
    }

    [Fact]
    public async Task Additive_migration_keeps_existing_household_data()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new GamesDbContext(new DbContextOptionsBuilder<GamesDbContext>().UseSqlite(connection).Options);
        await DatabaseInitialization.InitializeAsync(db);
        Assert.False(db.Database.HasPendingModelChanges());
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261228001816_AddUserAvatar");
        var user = new User { Username = "Migration fixture", Role = UserRole.Standard };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var id = Guid.NewGuid();
        db.HouseholdConnections.Add(new HouseholdConnection { Id = id, UserId = user.Id, ClientId = "household",
            AccountId = "fixture-account", GrantedScopes = "games.read", CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow, Status = HouseholdConnectionStatus.Active });
        await db.SaveChangesAsync();
        await migrator.MigrateAsync();
        db.ChangeTracker.Clear();
        Assert.Equal("games.read", (await db.HouseholdConnections.SingleAsync(x => x.Id == id)).GrantedScopes);
        Assert.Empty(await db.CompanionGrants.ToListAsync());
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        Assert.Equal("ok", await command.ExecuteScalarAsync());
        command.CommandText = "PRAGMA foreign_key_check";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.False(await reader.ReadAsync());
    }

    private async Task<HttpClient> WebClient(string user) => ClientWithToken(await _factory.CreateWebTokenAsync(user));
    private HttpClient ClientWithToken(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
    private async Task<HttpStatusCode> Me(string token)
    {
        using var client = ClientWithToken(token);
        return (await client.GetAsync(Root + "me")).StatusCode;
    }
    private sealed record Issued(Guid Id, string Token, string Refresh, Guid Catalog);

    private async Task<Issued> Connect(HttpClient client, string name, string scope = "sessions.write")
    {
        var code = await Authorize(client, name, scope);
        return await Read(await Exchange(client, code, Redirect, Verifier));
    }

    private static async Task<Issued> Read(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new(body.GetProperty("deviceId").GetGuid(), body.GetProperty("accessToken").GetString()!,
            body.GetProperty("refreshToken").GetString()!, body.GetProperty("catalogId").GetGuid());
    }

    private async Task<HttpResponseMessage> Renew(Guid device, string? refresh)
    {
        using var client = _factory.CreateClient();
        return await client.PostAsJsonAsync(Root + "token", new { grantType = "refresh_token", clientId = "gdb-companion", deviceId = device, refreshToken = refresh });
    }

    private async Task<Issued> Renewed(Guid device, string refresh) => await Read(await Renew(device, refresh));

    private async Task<string?> RenewalError(Guid device, string? refresh)
    {
        using var response = await Renew(device, refresh);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();
    }

    private async Task LastUsed(Guid device, DateTime time)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<GamesDbContext>().CompanionGrants.Where(x => x.Id == device)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastUsedAt, time));
    }

    private static CompanionAuthorizeRequest Request(string name, string scope = "sessions.write") => new()
    {
        ClientId = CompanionAuthorizationPolicy.ClientId, RedirectUri = Redirect, State = "fixture-state",
        CodeChallenge = Challenge, CodeChallengeMethod = "S256", Scope = scope,
        DeviceName = name, Approved = true
    };
    private static async Task<string> Authorize(HttpClient client, string name, string scope = "sessions.write")
    {
        var response = await client.PostAsJsonAsync(Root + "authorize", Request(name, scope));
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var query = QueryHelpers.ParseQuery(new Uri(body.GetProperty("redirectUrl").GetString()!).Query);
        Assert.Equal("fixture-state", query["state"]);
        return query["code"].ToString();
    }
    private static Task<HttpResponseMessage> Exchange(HttpClient client, string code, string redirect, string verifier) =>
        client.PostAsJsonAsync(Root + "token", new CompanionTokenRequest { GrantType = "authorization_code",
            ClientId = "gdb-companion", RedirectUri = redirect, Code = code, CodeVerifier = verifier });
}
