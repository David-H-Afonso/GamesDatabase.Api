using System.Security.Claims;
using System.Data;
using System.Text.Encodings.Web;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GamesDatabase.Api.Authentication;

public sealed class CompanionAccessTokenHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "Companion";
    public const string GrantClaim = "companion_grant";
    public const string ScopeClaim = "companion_scope";
    private readonly GamesDbContext _db;
    private readonly IConfiguration _configuration;

    public CompanionAccessTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder, GamesDbContext db, IConfiguration configuration) : base(options, logger, encoder)
    {
        _db = db;
        _configuration = configuration;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!CompanionFeature.IsEnabled(_configuration)) return AuthenticateResult.NoResult();
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();
        var token = header[7..].Trim();
        if (!token.StartsWith("gda_", StringComparison.Ordinal) || token.Length != 47)
            return AuthenticateResult.NoResult();
        var hash = HouseholdIntegrationService.HashToken(token);
        var now = DateTime.UtcNow;
        var live = _db.CompanionGrants.AsNoTracking().Where(x => x.AccessTokenHash == hash && x.RevokedAt == null
            && x.AccessExpiresAt > now && x.LastUsedAt > CompanionLifetime.UnusedSince(now));
        if (!await live.AnyAsync()) return AuthenticateResult.Fail("Invalid or expired Companion credential.");
        // Keep the conditional touch and principal read in the same SQLite transaction.
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var changed = await _db.CompanionGrants
            .Where(x => x.AccessTokenHash == hash && x.RevokedAt == null && x.AccessExpiresAt > now
                && x.LastUsedAt > CompanionLifetime.UnusedSince(now))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastUsedAt, now)
                .SetProperty(x => x.PreviousRefreshExpiresAt, x =>
                    x.PreviousRefreshTokenHash != null && x.PreviousRefreshExpiresAt == null
                        ? now.AddMinutes(CompanionLifetime.PreviousRefreshGraceMinutes) : x.PreviousRefreshExpiresAt));
        if (changed != 1) return AuthenticateResult.Fail("Invalid or expired Companion credential.");
        var grant = await _db.CompanionGrants.AsNoTracking().SingleOrDefaultAsync(
            x => x.AccessTokenHash == hash && x.RevokedAt == null && x.AccessExpiresAt > now);
        if (grant is null) return AuthenticateResult.Fail("Invalid or expired Companion credential.");
        await tx.CommitAsync();
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, grant.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new(GrantClaim, grant.Id.ToString())
        };
        claims.AddRange(grant.Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(x => new Claim(ScopeClaim, x)));
        return AuthenticateResult.Success(new AuthenticationTicket(
            new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName)), SchemeName));
    }
}
