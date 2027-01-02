using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class CompanionDisabledTests : IClassFixture<GamesDatabaseApiFactory>
{
    private const string Root = "/api/integrations/companion/v1/";
    private readonly GamesDatabaseApiFactory _factory;
    public CompanionDisabledTests(GamesDatabaseApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Default_configuration_blocks_every_route_before_authentication_and_issuance()
    {
        var webToken = await _factory.CreateWebTokenAsync("HouseholdUserA");
        Assert.Null(_factory.Services.GetRequiredService<IConfiguration>()["Companion:Enabled"]);
        const string access = "gda_abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ";
        const string code = "gdc2_fixture_disabled";
        var id = Guid.NewGuid();
        await using (var seed = _factory.Services.CreateAsyncScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<GamesDbContext>();
            var user = await seedDb.Users.SingleAsync(x => x.Username == "HouseholdUserA");
            seedDb.CompanionGrants.Add(new CompanionGrant { Id = id, UserId = user.Id, DeviceName = "disabled fixture",
                Scopes = "sessions.write", RedirectUri = "http://127.0.0.1:49152/oauth/callback",
                CodeChallenge = new string('a', 43), CodeHash = HouseholdIntegrationService.HashToken(code),
                CodeExpiresAt = DateTime.UtcNow.AddMinutes(5), CreatedAt = DateTime.UtcNow,
                AccessTokenHash = HouseholdIntegrationService.HashToken(access),
                AccessExpiresAt = DateTime.UtcNow.AddMinutes(15), LastUsedAt = DateTime.UtcNow });
            await seedDb.SaveChangesAsync();
        }
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", webToken);
        using var approval = await client.PostAsJsonAsync(Root + "authorize", new CompanionAuthorizeRequest
        {
            ClientId = "gdb-companion", RedirectUri = "http://127.0.0.1:49152/oauth/callback",
            State = "fixture", CodeChallenge = new string('a', 43), CodeChallengeMethod = "S256",
            Scope = "sessions.write", DeviceName = "fixture", Approved = true
        });
        Assert.Equal(HttpStatusCode.NotFound, approval.StatusCode);
        Assert.Equal("no-store", approval.Headers.CacheControl!.ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Root + "devices")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(Root + $"devices/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Root + "me")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(Root + "sessions/batch", new { sessions = Array.Empty<object>() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(Root + "me")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(Root + "token", new CompanionTokenRequest
        {
            GrantType = "authorization_code", ClientId = "gdb-companion", RedirectUri = "http://127.0.0.1:49152/oauth/callback",
            Code = code, CodeVerifier = new string('x', 43)
        })).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Root + "me")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(Root + "me")).StatusCode);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var grant = await db.CompanionGrants.SingleAsync();
        Assert.Equal(id, grant.Id);
        Assert.Null(grant.CodeConsumedAt);
        Assert.Null(grant.RevokedAt);
    }
}
