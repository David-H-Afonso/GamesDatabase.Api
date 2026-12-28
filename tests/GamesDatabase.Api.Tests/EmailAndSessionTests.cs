using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class EmailAndSessionTests
{
    private static async Task<User> AddUser(GamesDatabaseApiFactory factory, string name, string? email = null, UserRole role = UserRole.Standard)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var user = new User { Username = name, Email = email, Role = role, PasswordHash = scope.ServiceProvider.GetRequiredService<IAuthService>().HashPassword("1") };
        db.Users.Add(user); await db.SaveChangesAsync(); return user;
    }

    private static Task<HttpResponseMessage> TryLogin(HttpClient client, string identifier, string password = "1") =>
        client.PostAsJsonAsync("/api/users/login", new { username = identifier, password });

    private static async Task<(HttpClient Client, LoginResponse Login)> Login(GamesDatabaseApiFactory factory, string identifier)
    {
        var client = factory.CreateClient();
        var response = await TryLogin(client, identifier); response.EnsureSuccessStatusCode();
        var login = (await response.Content.ReadFromJsonAsync<LoginResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        return (client, login);
    }

    [Fact]
    public async Task Username_and_email_open_the_same_account_and_a_wrong_password_never_does()
    {
        using var factory = new GamesDatabaseApiFactory(); using var anonymous = factory.CreateClient();
        var user = await AddUser(factory, "Mail-fixture", "mail@fixture.test");
        foreach (var identifier in new[] { "mail-FIXTURE", "mail@fixture.test", "  MAIL@Fixture.test " })
            Assert.Equal(user.Id, (await Login(factory, identifier)).Login.UserId);
        Assert.Equal(HttpStatusCode.Unauthorized, (await TryLogin(anonymous, "mail@fixture.test", "2")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await TryLogin(anonymous, "nobody@fixture.test")).StatusCode);
    }

    [Fact]
    public async Task Profile_photo_is_a_real_image_and_belongs_to_the_owner_or_an_admin()
    {
        using var factory = new GamesDatabaseApiFactory(); using var _ = factory.CreateClient();
        var owner = await AddUser(factory, "Photo-fixture"); await AddUser(factory, "Stranger-fixture"); await AddUser(factory, "Boss-fixture", role: UserRole.Admin);
        var (client, _) = await Login(factory, "Photo-fixture"); var (stranger, _) = await Login(factory, "Stranger-fixture"); var (admin, _) = await Login(factory, "Boss-fixture");
        async Task<HttpStatusCode> Set(HttpClient by, string? avatarUrl) => (await by.PutAsJsonAsync($"/api/users/{owner.Id}", new { avatarUrl })).StatusCode;
        async Task<string?> Read() => (await client.GetFromJsonAsync<UserDto>($"/api/users/{owner.Id}"))!.AvatarUrl;
        string Photo(string type, params byte[] file) => $"data:image/{type};base64,{Convert.ToBase64String(file)}";
        var jpeg = Photo("jpeg", 0xFF, 0xD8, 0xFF, 0xE0);

        foreach (var invalid in new[] { "https://fixture.test/a.jpg", Photo("svg+xml", 0x3C), Photo("png", 0xFF, 0xD8, 0xFF), "data:image/jpeg;base64,no", Photo("jpeg", [0xFF, 0xD8, 0xFF, .. new byte[UserAvatar.MaxLength]]) })
            Assert.Equal(HttpStatusCode.BadRequest, await Set(client, invalid));
        Assert.Equal(HttpStatusCode.NoContent, await Set(client, jpeg));
        Assert.Equal(HttpStatusCode.Forbidden, await Set(stranger, ""));
        Assert.Equal(HttpStatusCode.NoContent, await Set(client, null));
        Assert.Equal(jpeg, await Read());
        Assert.Equal(jpeg, (await Login(factory, "Photo-fixture")).Login.AvatarUrl);
        Assert.Equal(HttpStatusCode.NoContent, await Set(admin, ""));
        Assert.Null(await Read());
        // A name is never left blank, and stray spaces do not make another account.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/users/{owner.Id}", new { username = "  " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/users/{owner.Id}", new { username = " stranger-FIXTURE " })).StatusCode);
    }

    [Fact]
    public async Task Email_is_optional_unique_and_can_never_collide_with_another_username()
    {
        using var factory = new GamesDatabaseApiFactory(); using var _ = factory.CreateClient();
        var owner = await AddUser(factory, "Owner-fixture"); await AddUser(factory, "taken@fixture.test"); await AddUser(factory, "Other-fixture", "other@fixture.test");
        var (client, _) = await Login(factory, "Owner-fixture");
        async Task<HttpStatusCode> Set(string? email) => (await client.PutAsJsonAsync($"/api/users/{owner.Id}", new { email })).StatusCode;

        foreach (var invalid in new[] { "taken@fixture.test", "OTHER@fixture.test", "not-an-email", "a b@fixture.test" })
            Assert.Equal(HttpStatusCode.BadRequest, await Set(invalid));
        Assert.Equal(HttpStatusCode.NoContent, await Set("Owner@Fixture.test"));
        Assert.Equal(HttpStatusCode.NoContent, await Set(null));
        Assert.Equal("owner@fixture.test", (await client.GetFromJsonAsync<UserDto>($"/api/users/{owner.Id}"))!.Email);
        Assert.Equal(HttpStatusCode.NoContent, await Set(""));
        Assert.Null((await client.GetFromJsonAsync<UserDto>($"/api/users/{owner.Id}"))!.Email);
    }

    [Fact]
    public async Task Closing_a_session_stops_its_access_token_at_once_and_leaves_the_rest_open()
    {
        using var factory = new GamesDatabaseApiFactory(); using var anonymous = factory.CreateClient();
        await AddUser(factory, "Session-fixture"); await AddUser(factory, "Stranger-fixture");
        var (phone, phoneLogin) = await Login(factory, "Session-fixture"); var (laptop, _) = await Login(factory, "Session-fixture");
        var (stranger, _) = await Login(factory, "Stranger-fixture");
        var sessions = (await laptop.GetFromJsonAsync<List<UserSessionDto>>("/api/users/me/sessions"))!;
        Assert.Equal(2, sessions.Count); var other = Assert.Single(sessions, item => !item.IsCurrent);
        Assert.InRange((other.ExpiresAt - DateTime.UtcNow).TotalDays, 364, 366);

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"/api/users/me/sessions/{other.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await laptop.DeleteAsync($"/api/users/me/sessions/{other.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetAsync("/api/users/me/sessions")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/users/refresh", new { refreshToken = phoneLogin.RefreshToken })).StatusCode);
        Assert.Single((await laptop.GetFromJsonAsync<List<UserSessionDto>>("/api/users/me/sessions"))!);
    }

    [Fact]
    public async Task Renewing_keeps_the_same_session_and_signing_out_closes_it()
    {
        using var factory = new GamesDatabaseApiFactory(); using var _ = factory.CreateClient();
        await AddUser(factory, "Renewal-fixture"); var (client, login) = await Login(factory, "Renewal-fixture");
        var before = Assert.Single((await client.GetFromJsonAsync<List<UserSessionDto>>("/api/users/me/sessions"))!);
        var renewed = (await (await client.PostAsJsonAsync("/api/users/refresh", new { refreshToken = login.RefreshToken })).Content.ReadFromJsonAsync<RefreshTokenResponse>())!;
        var after = Assert.Single((await client.GetFromJsonAsync<List<UserSessionDto>>("/api/users/me/sessions"))!);
        Assert.Equal((before.Id, before.StartedAt, true), (after.Id, after.StartedAt, after.IsCurrent));
        (await client.PostAsJsonAsync("/api/users/logout", new { refreshToken = renewed.RefreshToken })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/users/me/sessions")).StatusCode);
    }

    [Fact]
    public async Task A_password_change_keeps_only_the_session_that_made_it()
    {
        using var factory = new GamesDatabaseApiFactory(); using var _ = factory.CreateClient();
        var user = await AddUser(factory, "Password-fixture"); await AddUser(factory, "Admin-fixture", role: UserRole.Admin);
        var (old, _) = await Login(factory, "Password-fixture"); var (current, _) = await Login(factory, "Password-fixture"); var (admin, _) = await Login(factory, "Admin-fixture");
        (await current.PostAsJsonAsync($"/api/users/{user.Id}/password", new { newPassword = "1" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await old.GetAsync("/api/users/me/sessions")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await current.GetAsync("/api/users/me/sessions")).StatusCode);
        (await admin.PostAsJsonAsync($"/api/users/{user.Id}/password", new { newPassword = "1" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await current.GetAsync("/api/users/me/sessions")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/users/me/sessions")).StatusCode);
    }

    [Fact]
    public async Task Migration_turns_every_existing_sign_in_into_its_own_session()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        await using var db = new GamesDbContext(new DbContextOptionsBuilder<GamesDbContext>().UseSqlite(connection).Options);
        await DatabaseInitialization.InitializeAsync(db); var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261227004039_AddSteamReplays");
        await using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO user (username, role, use_score_colors, score_provider, show_price_comparison_icon, created_at, updated_at) VALUES ('Existing-fixture', 0, 0, 'Metacritic', 0, '2026-01-01 00:00:00', '2026-01-01 00:00:00');
            INSERT INTO refresh_token (user_id, token, expires_at, created_at, revoked) SELECT id, 'first', '2099-01-01 00:00:00', '2026-02-03 00:00:00', 0 FROM user;
            INSERT INTO refresh_token (user_id, token, expires_at, created_at, revoked) SELECT id, 'second', '2099-01-01 00:00:00', '2026-02-04 00:00:00', 0 FROM user;
            """;
        await insert.ExecuteNonQueryAsync();
        await migrator.MigrateAsync();
        var tokens = await db.RefreshTokens.OrderBy(item => item.Token).ToListAsync();
        Assert.Equal(["first", "second"], tokens.Select(item => item.Token));
        Assert.Equal(2, tokens.Select(item => item.SessionId).Distinct().Count());
        Assert.All(tokens, item => { Assert.Equal(32, item.SessionId.Length); Assert.Equal(item.CreatedAt, item.SessionStartedAt); });
    }
}
