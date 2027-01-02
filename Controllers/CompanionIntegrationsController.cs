using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Authentication;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using GamesDatabase.Api.Middleware;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace GamesDatabase.Api.Controllers;

[ApiController]
[Route("api/integrations/companion/v1")]
[EnableRateLimiting("companion")]
public sealed class CompanionIntegrationsController(GamesDbContext db, CompanionSessionService sessions, CompanionGameService games) : ControllerBase
{
    private const int AccessTokenMinutes = 15;
    private const string RefreshPrefix = "gdr_";

    [HttpPost("authorize")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    public async Task<IActionResult> AuthorizeDevice(CompanionAuthorizeRequest request)
    {
        NoStore();
        if (!TryUserId(out var userId)) return Unauthorized();
        if (!CompanionAuthorizationPolicy.IsValidRequest(request.ClientId, request.RedirectUri, request.State,
                request.CodeChallenge, request.CodeChallengeMethod, request.Scope)
            || string.IsNullOrWhiteSpace(request.DeviceName))
            return BadRequest(new { error = "invalid_request" });

        if (!request.Approved)
            return Ok(new { redirectUrl = QueryHelpers.AddQueryString(request.RedirectUri,
                new Dictionary<string, string?> { ["error"] = "access_denied", ["state"] = request.State }) });

        var now = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        // Expired or revoked entries do not consume the per-user allocation.
        var liveCount = await db.CompanionGrants.CountAsync(x => x.UserId == userId && x.RevokedAt == null
            && ((x.CodeConsumedAt == null && x.CodeExpiresAt > now)
                || (x.CodeConsumedAt != null && x.LastUsedAt > CompanionLifetime.UnusedSince(now))));
        if (liveCount >= 20) return Conflict(new { error = "device_limit" });
        var code = NewToken("gdc2_");
        db.CompanionGrants.Add(new CompanionGrant
        {
            Id = Guid.NewGuid(), UserId = userId, DeviceName = request.DeviceName.Trim(),
            Scopes = CompanionAuthorizationPolicy.NormalizeScopes(request.Scope)!,
            RedirectUri = request.RedirectUri, CodeChallenge = request.CodeChallenge,
            CodeHash = HouseholdIntegrationService.HashToken(code), CodeExpiresAt = now.AddMinutes(5), CreatedAt = now
        });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { redirectUrl = QueryHelpers.AddQueryString(request.RedirectUri,
            new Dictionary<string, string?> { ["code"] = code, ["state"] = request.State }) });
    }

    [HttpPost("token")]
    [AllowAnonymous]
    public async Task<IActionResult> Token(CompanionTokenRequest request)
    {
        NoStore();
        if (request.ClientId != CompanionAuthorizationPolicy.ClientId)
            return BadRequest(new { error = "invalid_client" });
        return request.GrantType switch
        {
            "authorization_code" => await ExchangeCode(request),
            "refresh_token" => await Renew(request),
            _ => BadRequest(new { error = "unsupported_grant_type" })
        };
    }

    private async Task<IActionResult> ExchangeCode(CompanionTokenRequest request)
    {
        if (string.IsNullOrEmpty(request.Code)) return InvalidGrant();
        var now = DateTime.UtcNow;
        var hash = HouseholdIntegrationService.HashToken(request.Code);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var grant = await db.CompanionGrants.SingleOrDefaultAsync(x => x.CodeHash == hash);
        if (grant is null || grant.RevokedAt is not null || grant.CodeConsumedAt is not null || grant.CodeExpiresAt <= now
            || !CompanionAuthorizationPolicy.IsValidExchange(grant.RedirectUri, request.RedirectUri, grant.CodeChallenge, request.CodeVerifier))
            return InvalidGrant();
        grant.CodeConsumedAt = now;
        grant.RenewalKey = RandomNumberGenerator.GetBytes(32);
        return await Issue(grant, now, tx, NewToken(RefreshPrefix));
    }

    private async Task<IActionResult> Renew(CompanionTokenRequest request)
    {
        if (request.DeviceId is not { } id || request.RefreshToken is not { Length: 47 } token || !token.StartsWith(RefreshPrefix, StringComparison.Ordinal))
            return InvalidGrant();
        var now = DateTime.UtcNow;
        var hash = HouseholdIntegrationService.HashToken(token);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var grant = await db.CompanionGrants.SingleOrDefaultAsync(x => x.Id == id);
        if (grant?.RefreshTokenHash is null || grant.RevokedAt is not null || grant.LastUsedAt <= CompanionLifetime.UnusedSince(now)) return InvalidGrant();
        if (hash == grant.RefreshTokenHash)
        {
            grant.PreviousRefreshTokenHash = hash;
            grant.PreviousRefreshExpiresAt = null;
        }
        else if (hash != grant.PreviousRefreshTokenHash || grant.PreviousRefreshExpiresAt <= now)
        {
            grant.RevokedAt = now;
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return InvalidGrant();
        }
        var refresh = RefreshPrefix + WebEncoders.Base64UrlEncode(
            HMACSHA256.HashData(grant.RenewalKey, Encoding.UTF8.GetBytes(token)));
        return await Issue(grant, now, tx, refresh);
    }

    private async Task<IActionResult> Issue(CompanionGrant grant, DateTime now, IDbContextTransaction tx, string refresh)
    {
        var access = NewToken("gda_");
        grant.AccessTokenHash = HouseholdIntegrationService.HashToken(access);
        grant.AccessExpiresAt = now.AddMinutes(AccessTokenMinutes);
        grant.RefreshTokenHash = HouseholdIntegrationService.HashToken(refresh);
        grant.LastUsedAt = now;
        var account = await db.CompanionAccounts.SingleOrDefaultAsync(x => x.UserId == grant.UserId);
        if (account is null) db.CompanionAccounts.Add(account = new() { UserId = grant.UserId, CatalogId = Guid.NewGuid() });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new { tokenType = "Bearer", accessToken = access, expiresIn = AccessTokenMinutes * 60, refreshToken = refresh,
            scope = grant.Scopes, deviceId = grant.Id, catalogId = account.CatalogId });
    }

    private BadRequestObjectResult InvalidGrant() => BadRequest(new { error = "invalid_grant" });

    [HttpGet("catalog")]
    [Authorize(AuthenticationSchemes = CompanionAccessTokenHandler.SchemeName)]
    public async Task<IActionResult> Catalog(CancellationToken token)
    {
        NoStore();
        if (!TryUserId(out var userId)) return Unauthorized();
        if (!User.HasClaim(CompanionAccessTokenHandler.ScopeClaim, CompanionAuthorizationPolicy.CatalogReadScope))
            return Forbid(CompanionAccessTokenHandler.SchemeName);
        var catalogId = await db.CompanionAccounts.AsNoTracking().Where(x => x.UserId == userId).Select(x => x.CatalogId).SingleAsync(token);
        var games = await db.Games.AsNoTracking().Where(x => x.UserId == userId).OrderBy(x => x.Id)
            .Select(x => new CompanionCatalogGameDto(x.Id, x.Name, x.Platform == null ? null : x.Platform.Name, x.SteamAppId)).ToListAsync(token);
        return Ok(new CompanionCatalogDto(catalogId, games));
    }

    [HttpGet("devices")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    public async Task<IActionResult> Devices()
    {
        NoStore();
        if (!TryUserId(out var userId)) return Unauthorized();
        var devices = await db.CompanionGrants.AsNoTracking().Where(x => x.UserId == userId && x.CodeConsumedAt != null)
            .OrderBy(x => x.CreatedAt)
            .Select(x => new { x.Id, x.DeviceName, x.Scopes, x.CreatedAt, x.LastUsedAt, x.RevokedAt })
            .ToListAsync();
        return Ok(devices.Select(x => new CompanionDeviceDto(x.Id, x.DeviceName, x.Scopes, x.CreatedAt,
            x.LastUsedAt, x.LastUsedAt?.AddDays(CompanionLifetime.InactivityDays), x.RevokedAt)));
    }

    [HttpDelete("devices/{id:guid}")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    public async Task<IActionResult> RevokeDevice(Guid id)
    {
        NoStore();
        if (!TryUserId(out var userId)) return Unauthorized();
        var now = DateTime.UtcNow;
        var updated = await db.CompanionGrants.Where(x => x.Id == id && x.UserId == userId && x.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevokedAt, now));
        return updated == 1 ? NoContent() : NotFound();
    }

    [HttpGet("me")]
    [Authorize(AuthenticationSchemes = CompanionAccessTokenHandler.SchemeName)]
    public IActionResult Me()
    {
        NoStore();
        return Ok(new { deviceId = User.FindFirstValue(CompanionAccessTokenHandler.GrantClaim),
            scope = string.Join(' ', User.FindAll(CompanionAccessTokenHandler.ScopeClaim).Select(x => x.Value)) });
    }

    [HttpPost("sessions/batch")]
    [Authorize(AuthenticationSchemes = CompanionAccessTokenHandler.SchemeName)]
    [RequestSizeLimit(CompanionSessionService.MaxRequestBytes)]
    [CompanionBatchSizeLimit]
    public async Task<IActionResult> SaveSessions([FromBody] JsonElement body, CancellationToken token)
    {
        NoStore();
        if (!TryUserId(out var userId) ||
            !Guid.TryParse(User.FindFirstValue(CompanionAccessTokenHandler.GrantClaim), out var grantId))
            return Unauthorized();
        if (!User.HasClaim(CompanionAccessTokenHandler.ScopeClaim, CompanionAuthorizationPolicy.SessionScope))
            return Forbid(CompanionAccessTokenHandler.SchemeName);
        var result = await sessions.SaveAsync(userId, grantId, body, token);
        return result.Status switch
        {
            CompanionBatchStatus.Success => Ok(result.Response),
            CompanionBatchStatus.Invalid => BadRequest(new { error = "invalid_batch" }),
            CompanionBatchStatus.CatalogChanged => Conflict(new { error = "catalog_changed" }),
            CompanionBatchStatus.UnknownGames => Conflict(new { error = "unknown_games", gameIds = result.GameIds }),
            CompanionBatchStatus.Conflict => Conflict(new { error = "session_conflict", sessionIds = result.SessionIds }),
            _ => Unauthorized()
        };
    }

    [HttpPost("games")]
    [Authorize(AuthenticationSchemes = CompanionAccessTokenHandler.SchemeName)]
    public async Task<IActionResult> CreateGame([FromBody] JsonElement body, CancellationToken token)
    {
        NoStore();
        if (!TryUserId(out var userId) ||
            !Guid.TryParse(User.FindFirstValue(CompanionAccessTokenHandler.GrantClaim), out var grantId))
            return Unauthorized();
        if (!User.HasClaim(CompanionAccessTokenHandler.ScopeClaim, CompanionAuthorizationPolicy.GamesCreateScope))
            return Forbid(CompanionAccessTokenHandler.SchemeName);
        var result = await games.CreateAsync(userId, grantId, body, token);
        return result.Status switch
        {
            CompanionGameStatus.Success => Ok(result.Response),
            CompanionGameStatus.Invalid => BadRequest(new { error = "invalid_game" }),
            CompanionGameStatus.CatalogChanged => Conflict(new { error = "catalog_changed" }),
            _ => Unauthorized()
        };
    }

    [HttpDelete("me")]
    [Authorize(AuthenticationSchemes = CompanionAccessTokenHandler.SchemeName)]
    public async Task<IActionResult> Disconnect()
    {
        NoStore();
        if (!TryUserId(out var userId) ||
            !Guid.TryParse(User.FindFirstValue(CompanionAccessTokenHandler.GrantClaim), out var grantId))
            return Unauthorized();
        var now = DateTime.UtcNow;
        var changed = await db.CompanionGrants
            .Where(x => x.Id == grantId && x.UserId == userId && x.RevokedAt == null
                && x.AccessExpiresAt > now && x.LastUsedAt > CompanionLifetime.UnusedSince(now))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevokedAt, now));
        return changed == 1 ? NoContent() : Unauthorized();
    }

    private bool TryUserId(out int userId) => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
    private void NoStore() { Response.Headers.CacheControl = "no-store"; Response.Headers.Pragma = "no-cache"; }
    private static string NewToken(string prefix) => prefix + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
}
