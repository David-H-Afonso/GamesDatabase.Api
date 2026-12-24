using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class HouseholdIntegrationTests : IClassFixture<GamesDatabaseApiFactory>
{
    private const string Verifier = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~";
    private readonly GamesDatabaseApiFactory _factory;

    public HouseholdIntegrationTests(GamesDatabaseApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Authorization_code_requires_pkce_s256()
    {
        var code = await AuthorizeAsync("HouseholdUserA", new[] { "profile.read" });

        var wrong = await ExchangeCodeAsync(code, new string('x', 43));
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);

        var valid = await ExchangeCodeAsync(code, Verifier);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
    }

    [Fact]
    public async Task Redirect_uri_matching_is_exact_and_never_redirects_to_unregistered_uri()
    {
        var client = CreateClient();
        var token = await _factory.CreateWebTokenAsync("HouseholdUserA");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.PostAsJsonAsync("/api/integrations/household/v1/authorize", BuildAuthorizeRequest(
            new[] { "profile.read" },
            GamesDatabaseApiFactory.RedirectUri + "/"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(body.RootElement.TryGetProperty("redirectUrl", out _));
    }

    [Fact]
    public async Task Denial_preserves_state_and_never_issues_a_code()
    {
        var client = CreateClient();
        var token = await _factory.CreateWebTokenAsync("HouseholdUserA");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.PostAsJsonAsync(
            "/api/integrations/household/v1/authorize",
            BuildAuthorizeRequest(new[] { "profile.read" }, GamesDatabaseApiFactory.RedirectUri, approved: false));
        response.EnsureSuccessStatusCode();

        var result = (await response.Content.ReadFromJsonAsync<HouseholdAuthorizeResponse>())!;
        var query = QueryHelpers.ParseQuery(new Uri(result.RedirectUrl).Query);
        Assert.Equal("access_denied", query["error"]);
        Assert.Equal("state-value", query["state"]);
        Assert.False(query.ContainsKey("code"));
    }

    [Fact]
    public async Task Authorization_code_is_single_use()
    {
        var code = await AuthorizeAsync("HouseholdUserA", new[] { "profile.read", "games.read" });
        Assert.Equal(HttpStatusCode.OK, (await ExchangeCodeAsync(code, Verifier)).StatusCode);

        var reused = await ExchangeCodeAsync(code, Verifier);
        Assert.Equal(HttpStatusCode.BadRequest, reused.StatusCode);
        var error = await reused.Content.ReadFromJsonAsync<OAuthErrorResponse>();
        Assert.Equal("invalid_grant", error!.Error);
    }

    [Fact]
    public async Task Refresh_rotates_and_reuse_revokes_only_that_family()
    {
        var pair = await AuthorizeAndExchangeAsync("HouseholdUserA", new[] { "profile.read", "games.read" });
        var rotatedResponse = await RefreshAsync(pair.RefreshToken);
        Assert.Equal(HttpStatusCode.OK, rotatedResponse.StatusCode);
        var rotated = (await rotatedResponse.Content.ReadFromJsonAsync<HouseholdTokenResponse>())!;
        Assert.NotEqual(pair.RefreshToken, rotated.RefreshToken);
        Assert.NotEqual(pair.AccessToken, rotated.AccessToken);

        var reuse = await RefreshAsync(pair.RefreshToken);
        Assert.Equal(HttpStatusCode.BadRequest, reuse.StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(rotated.RefreshToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetMeAsync(rotated.AccessToken)).StatusCode);
    }

    [Fact]
    public async Task Revoke_is_idempotent_and_revokes_the_identified_connection()
    {
        var pair = await AuthorizeAndExchangeAsync("HouseholdUserA", new[] { "profile.read" });
        var client = CreateClient();

        var first = await client.PostAsJsonAsync("/api/integrations/household/v1/revoke", new
        {
            token = pair.RefreshToken,
            tokenTypeHint = "refresh_token"
        });
        var second = await client.PostAsJsonAsync("/api/integrations/household/v1/revoke", new
        {
            token = pair.RefreshToken,
            tokenTypeHint = "refresh_token"
        });

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetMeAsync(pair.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(pair.RefreshToken)).StatusCode);
    }

    [Fact]
    public async Task Code_exchange_can_issue_a_persistent_grant_with_short_lived_access()
    {
        var code = await AuthorizeAsync("HouseholdUserA", new[] { "profile.read" });
        using var client = CreateClient();
        using var exchange = await client.PostAsJsonAsync("/api/integrations/household/v1/token", new HouseholdTokenRequest
        {
            GrantType = "authorization_code",
            ClientId = "household",
            Code = code,
            CodeVerifier = Verifier,
            RedirectUri = GamesDatabaseApiFactory.RedirectUri,
            PersistentRefreshGrant = true,
        });
        exchange.EnsureSuccessStatusCode();
        var pair = (await exchange.Content.ReadFromJsonAsync<HouseholdTokenResponse>())!;
        Assert.True(pair.PersistentRefreshGrant);
        Assert.Equal(900, pair.ExpiresIn);
        Assert.Equal(30 * 24 * 60 * 60, pair.RefreshExpiresIn);

        using var next = await RefreshAsync(pair.RefreshToken);
        next.EnsureSuccessStatusCode();
        var renewed = (await next.Content.ReadFromJsonAsync<HouseholdTokenResponse>())!;
        Assert.True(renewed.PersistentRefreshGrant);
        Assert.Equal(pair.RefreshToken, renewed.RefreshToken);
        Assert.NotEqual(pair.AccessToken, renewed.AccessToken);
    }

    [Fact]
    public async Task A_valid_refresh_grant_can_become_persistent_and_still_be_revoked()
    {
        var pair = await AuthorizeAndExchangeAsync("HouseholdUserA", new[] { "profile.read" });
        using var client = CreateClient();
        var promotionRequest = new HouseholdTokenRequest
        {
            GrantType = "refresh_token",
            ClientId = "household",
            RefreshToken = pair.RefreshToken,
            PersistentRefreshGrant = true,
        };
        using var promotion = await client.PostAsJsonAsync("/api/integrations/household/v1/token", promotionRequest);
        promotion.EnsureSuccessStatusCode();
        var repeated = await RefreshAsync(pair.RefreshToken);
        repeated.EnsureSuccessStatusCode();
        var durable = (await repeated.Content.ReadFromJsonAsync<HouseholdTokenResponse>())!;
        Assert.True(durable.PersistentRefreshGrant);
        Assert.Equal(pair.RefreshToken, durable.RefreshToken);
        Assert.NotEqual(pair.AccessToken, durable.AccessToken);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var active = await db.HouseholdRefreshTokens.SingleAsync(token => token.ConnectionId == durable.ConnectionId && token.RevokedAt == null);
            Assert.Equal(DateTime.MaxValue, active.ExpiresAt);
        }
        var revoked = await client.PostAsJsonAsync("/api/integrations/household/v1/revoke", new { token = durable.RefreshToken, tokenTypeHint = "refresh_token" });
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        using var rejected = await client.PostAsJsonAsync("/api/integrations/household/v1/token", promotionRequest);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Fact]
    public async Task Integration_access_is_limited_by_scope_and_endpoint_allowlist()
    {
        var readOnly = await AuthorizeAndExchangeAsync("HouseholdUserA", new[] { "games.read" });
        var client = CreateClient(readOnly.AccessToken);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/games/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync(
            $"/api/games/{_factory.UserAGameId}/status",
            new { statusId = _factory.UserAAlternateStatusId })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/games")).StatusCode);

        var writeOnly = await AuthorizeAndExchangeAsync("HouseholdUserA", new[] { "games.status.write" });
        var writeClient = CreateClient(writeOnly.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await writeClient.GetAsync("/api/games/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await writeClient.PatchAsJsonAsync(
            $"/api/games/{_factory.UserAGameId}/status",
            new { statusId = _factory.UserAAlternateStatusId })).StatusCode);
    }

    [Fact]
    public async Task Games_list_supports_filters_and_is_scoped_to_connection_user()
    {
        var pair = await AuthorizeAndExchangeAsync("HouseholdUserA", new[] { "games.read" });
        var client = CreateClient(pair.AccessToken);
        var ownGame = await client.GetFromJsonAsync<GameDto>($"/api/games/{_factory.UserAGameId}");

        var games = await client.GetFromJsonAsync<PagedResult<GameDto>>("/api/games?page=1&pageSize=1&search=Game");
        Assert.NotNull(games);
        Assert.Equal(1, games.TotalCount);
        Assert.Equal(1, games.Page);
        Assert.Equal(1, games.PageSize);
        Assert.Equal(_factory.UserAGameId, Assert.Single(games.Data).Id);

        var filtered = await client.GetFromJsonAsync<PagedResult<GameDto>>(
            $"/api/games?search=Game%20A&statusId={ownGame!.StatusId}");
        Assert.NotNull(filtered);
        Assert.Equal(_factory.UserAGameId, Assert.Single(filtered.Data).Id);
        Assert.DoesNotContain(filtered.Data, game => game.Id == _factory.UserBGameId);
    }

    [Fact]
    public async Task Game_detail_is_scoped_to_connection_user()
    {
        var pair = await AuthorizeAndExchangeAsync("HouseholdUserA", new[] { "games.read" });
        var client = CreateClient(pair.AccessToken);

        var ownResponse = await client.GetAsync($"/api/games/{_factory.UserAGameId}");
        Assert.Equal(HttpStatusCode.OK, ownResponse.StatusCode);
        var ownGame = await ownResponse.Content.ReadFromJsonAsync<GameDto>();
        Assert.Equal(_factory.UserAGameId, ownGame!.Id);

        var otherResponse = await client.GetAsync($"/api/games/{_factory.UserBGameId}");
        Assert.Equal(HttpStatusCode.NotFound, otherResponse.StatusCode);
    }

    [Fact]
    public async Task Active_statuses_are_scoped_to_connection_user()
    {
        var pair = await AuthorizeAndExchangeAsync("HouseholdUserA", new[] { "games.read" });
        var client = CreateClient(pair.AccessToken);

        var statuses = await client.GetFromJsonAsync<List<GameStatusDto>>("/api/GameStatus/active");
        Assert.NotNull(statuses);
        Assert.Equal(2, statuses.Count);
        Assert.Contains(statuses, status => status.Name == "Backlog A");
        Assert.Contains(statuses, status => status.Name == "Playing A");
        Assert.DoesNotContain(statuses, status => status.Name == "Backlog B");
    }

    [Fact]
    public async Task Source_read_endpoints_require_games_read_scope()
    {
        var pair = await AuthorizeAndExchangeAsync("HouseholdUserA", new[] { "games.status.write" });
        var client = CreateClient(pair.AccessToken);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/games")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/games/{_factory.UserAGameId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/GameStatus/active")).StatusCode);
    }

    [Fact]
    public async Task Connection_identity_prevents_user_a_from_accessing_user_b_data()
    {
        var pair = await AuthorizeAndExchangeAsync(
            "HouseholdUserA",
            new[] { "profile.read", "games.read", "games.status.write" });
        var client = CreateClient(pair.AccessToken);

        var summary = await client.GetFromJsonAsync<GameSummaryDto>("/api/games/summary");
        Assert.Equal(1, summary!.TotalGames);

        var otherUserPatch = await client.PatchAsJsonAsync(
            $"/api/games/{_factory.UserBGameId}/status",
            new { statusId = _factory.UserAAlternateStatusId });
        Assert.Equal(HttpStatusCode.NotFound, otherUserPatch.StatusCode);

        var me = await (await GetMeAsync(pair.AccessToken)).Content.ReadFromJsonAsync<HouseholdMeResponse>();
        Assert.Equal("HouseholdUserA", me!.Account.DisplayName);
        Assert.Equal(pair.ConnectionId, me.ConnectionId);
    }

    [Fact]
    public async Task Status_patch_commits_status_and_history_for_household_integration()
    {
        await ResetUserAGameStatusAsync();
        var pair = await AuthorizeAndExchangeAsync("HouseholdUserA", new[] { "games.status.write" });
        var response = await CreateClient(pair.AccessToken).PatchAsJsonAsync(
            $"/api/games/{_factory.UserAGameId}/status",
            new { statusId = _factory.UserAAlternateStatusId });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<GameDto>();
        Assert.Equal(_factory.UserAAlternateStatusId, result!.StatusId);

        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var game = await context.Games.AsNoTracking().SingleAsync(item => item.Id == _factory.UserAGameId);
        var history = await context.GameHistoryEntries.AsNoTracking()
            .SingleAsync(item => item.GameId == _factory.UserAGameId && item.Field == "Status");

        Assert.Equal(_factory.UserAAlternateStatusId, game.StatusId);
        Assert.Equal("Backlog A", history.OldValue);
        Assert.Equal("Playing A", history.NewValue);
        Assert.Equal("Updated", history.ActionType);
    }

    [Fact]
    public async Task Status_patch_rolls_back_when_history_insert_fails()
    {
        await ResetUserAGameStatusAsync();
        var pair = await AuthorizeAndExchangeAsync("HouseholdUserA", new[] { "games.status.write" });

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            await context.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER fail_status_history
                BEFORE INSERT ON game_history_entry
                WHEN NEW.field = 'Status'
                BEGIN
                    SELECT RAISE(FAIL, 'forced history failure');
                END;
                """);
        }

        try
        {
            var response = await CreateClient(pair.AccessToken).PatchAsJsonAsync(
                $"/api/games/{_factory.UserAGameId}/status",
                new { statusId = _factory.UserAAlternateStatusId });

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

            await using var scope = _factory.Services.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var game = await context.Games.AsNoTracking().SingleAsync(item => item.Id == _factory.UserAGameId);
            var historyExists = await context.GameHistoryEntries.AsNoTracking()
                .AnyAsync(item => item.GameId == _factory.UserAGameId && item.Field == "Status");

            Assert.Equal(_factory.UserAInitialStatusId, game.StatusId);
            Assert.False(historyExists);
        }
        finally
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            await context.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS fail_status_history");
        }
    }

    [Fact]
    public async Task Status_patch_rejects_invalid_status_without_mutation()
    {
        await ResetUserAGameStatusAsync();
        var pair = await AuthorizeAndExchangeAsync("HouseholdUserA", new[] { "games.status.write" });
        var response = await CreateClient(pair.AccessToken).PatchAsJsonAsync(
            $"/api/games/{_factory.UserAGameId}/status",
            new { statusId = int.MaxValue });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertUserAGameUnchangedAsync();
    }

    [Fact]
    public async Task Status_patch_requires_authentication()
    {
        await ResetUserAGameStatusAsync();
        var response = await CreateClient().PatchAsJsonAsync(
            $"/api/games/{_factory.UserAGameId}/status",
            new { statusId = _factory.UserAAlternateStatusId });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await AssertUserAGameUnchangedAsync();
    }

    private async Task<HouseholdTokenResponse> AuthorizeAndExchangeAsync(string username, string[] scopes)
    {
        var code = await AuthorizeAsync(username, scopes);
        var response = await ExchangeCodeAsync(code, Verifier);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<HouseholdTokenResponse>())!;
    }

    private async Task<string> AuthorizeAsync(string username, string[] scopes)
    {
        var client = CreateClient();
        var token = await _factory.CreateWebTokenAsync(username);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.PostAsJsonAsync(
            "/api/integrations/household/v1/authorize",
            BuildAuthorizeRequest(scopes, GamesDatabaseApiFactory.RedirectUri));
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<HouseholdAuthorizeResponse>())!;
        var query = QueryHelpers.ParseQuery(new Uri(result.RedirectUrl).Query);
        return query["code"].Single()!;
    }

    private static object BuildAuthorizeRequest(string[] scopes, string redirectUri, bool approved = true) => new
    {
        clientId = "household",
        redirectUri,
        state = "state-value",
        codeChallenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier))),
        codeChallengeMethod = "S256",
        scopes,
        approved
    };

    private async Task<HttpResponseMessage> ExchangeCodeAsync(string code, string verifier) =>
        await CreateClient().PostAsJsonAsync("/api/integrations/household/v1/token", new
        {
            grantType = "authorization_code",
            clientId = "household",
            redirectUri = GamesDatabaseApiFactory.RedirectUri,
            code,
            codeVerifier = verifier
        });

    private async Task<HttpResponseMessage> RefreshAsync(string refreshToken) =>
        await CreateClient().PostAsJsonAsync("/api/integrations/household/v1/token", new
        {
            grantType = "refresh_token",
            clientId = "household",
            refreshToken
        });

    private async Task<HttpResponseMessage> GetMeAsync(string accessToken) =>
        await CreateClient(accessToken).GetAsync("/api/integrations/household/v1/me");

    private async Task ResetUserAGameStatusAsync()
    {
        await _factory.EnsureSeededAsync();
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var game = await context.Games.SingleAsync(item => item.Id == _factory.UserAGameId);
        var history = await context.GameHistoryEntries
            .Where(item => item.GameId == _factory.UserAGameId)
            .ToListAsync();

        game.StatusId = _factory.UserAInitialStatusId;
        context.GameHistoryEntries.RemoveRange(history);
        await context.SaveChangesAsync();
    }

    private async Task AssertUserAGameUnchangedAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var game = await context.Games.AsNoTracking().SingleAsync(item => item.Id == _factory.UserAGameId);
        var historyExists = await context.GameHistoryEntries.AsNoTracking()
            .AnyAsync(item => item.GameId == _factory.UserAGameId && item.Field == "Status");

        Assert.Equal(_factory.UserAInitialStatusId, game.StatusId);
        Assert.False(historyExists);
    }

    private HttpClient CreateClient(string? bearer = null)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (bearer is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        return client;
    }
}
