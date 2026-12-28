using GamesDatabase.Api.Application.Interfaces;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Infrastructure.Persistence;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using BCrypt.Net;

namespace GamesDatabase.Api.Application.Services;

public class AuthService : IAuthService
{
    private readonly GamesDbContext _context;
    private readonly JwtSettings _jwtSettings;

    public AuthService(GamesDbContext context, IOptions<JwtSettings> jwtSettings)
    {
        _context = context;
        _jwtSettings = jwtSettings.Value;
    }

    // ── Login ─────────────────────────────────────────────────────────────────

    public async Task<LoginResponse?> AuthenticateAsync(string usernameOrEmail, string? password, string? device = null)
    {
        var identifier = usernameOrEmail.Trim().ToLower();
        // Usernames win; the account rules keep an email from matching somebody else's username.
        var user = await _context.Users.FirstOrDefaultAsync(u => u.Username.ToLower() == identifier)
            ?? await _context.Users.FirstOrDefaultAsync(u => u.Email == identifier);

        if (user == null)
            return null;

        // Allow login without password for users with null PasswordHash (like default Admin)
        if (user.PasswordHash != null)
        {
            if (string.IsNullOrEmpty(password) || !VerifyPassword(password, user.PasswordHash))
                return null;
        }

        var (accessToken, refreshToken) = await StartSessionAsync(user, device);

        return new LoginResponse
        {
            UserId = user.Id,
            Username = user.Username,
            Role = user.Role.ToString(),
            Token = accessToken,
            RefreshToken = refreshToken,
            PreferredLanguage = user.PreferredLanguage,
            AvatarUrl = user.AvatarUrl,
            SteamId = user.SteamId,
            SteamNickname = user.SteamNickname,
            SteamAvatarUrl = user.SteamAvatarUrl
        };
    }

    // ── Access-token generation ────────────────────────────────────────────────

    public string GenerateToken(User user, string? sessionId = null)
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        var key = Encoding.UTF8.GetBytes(_jwtSettings.SecretKey);

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Username),
            new(ClaimTypes.Role, user.Role.ToString())
        };

        if (sessionId is not null) claims.Add(new Claim(SessionClaim, sessionId));

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddMinutes(_jwtSettings.ExpirationMinutes),
            Issuer = _jwtSettings.Issuer,
            Audience = _jwtSettings.Audience,
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(key),
                SecurityAlgorithms.HmacSha256Signature)
        };

        var token = tokenHandler.CreateToken(tokenDescriptor);
        return tokenHandler.WriteToken(token);
    }

    // ── Sessions ───────────────────────────────────────────────────────────────

    public const string SessionClaim = "session_id";

    public async Task<(string AccessToken, string RefreshToken)> StartSessionAsync(User user, string? device = null)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        var refreshToken = await StoreRefreshTokenAsync(user.Id, sessionId, DateTime.UtcNow, device);
        return (GenerateToken(user, sessionId), refreshToken);
    }

    public Task<bool> IsSessionActiveAsync(int userId, string sessionId)
    {
        var now = DateTime.UtcNow;
        return _context.RefreshTokens.AsNoTracking()
            .AnyAsync(rt => rt.SessionId == sessionId && rt.UserId == userId && !rt.Revoked && rt.ExpiresAt > now);
    }

    public Task<List<UserSessionDto>> GetSessionsAsync(int userId, string? currentSessionId)
    {
        var now = DateTime.UtcNow;
        return _context.RefreshTokens.AsNoTracking()
            .Where(rt => rt.UserId == userId && !rt.Revoked && rt.ExpiresAt > now)
            .OrderByDescending(rt => rt.CreatedAt)
            .Select(rt => new UserSessionDto
            {
                Id = rt.SessionId,
                Device = rt.Device,
                StartedAt = rt.SessionStartedAt,
                LastUsedAt = rt.CreatedAt,
                ExpiresAt = rt.ExpiresAt,
                IsCurrent = rt.SessionId == currentSessionId,
            })
            .ToListAsync();
    }

    public async Task<bool> RevokeSessionAsync(int userId, string sessionId)
    {
        var now = DateTime.UtcNow;
        return await _context.RefreshTokens
            .Where(rt => rt.UserId == userId && rt.SessionId == sessionId && !rt.Revoked)
            .ExecuteUpdateAsync(set => set.SetProperty(rt => rt.Revoked, true).SetProperty(rt => rt.RevokedAt, now)) > 0;
    }

    public async Task RevokeOtherSessionsAsync(int userId, string? keepSessionId)
    {
        var now = DateTime.UtcNow;
        await _context.RefreshTokens
            .Where(rt => rt.UserId == userId && !rt.Revoked && (keepSessionId == null || rt.SessionId != keepSessionId))
            .ExecuteUpdateAsync(set => set.SetProperty(rt => rt.Revoked, true).SetProperty(rt => rt.RevokedAt, now));
    }

    private async Task<string> StoreRefreshTokenAsync(int userId, string sessionId, DateTime startedAt, string? device)
    {
        // Lazily clean up expired tokens for this user (keep the table lean)
        var now = DateTime.UtcNow;
        var expired = await _context.RefreshTokens
            .Where(rt => rt.UserId == userId && (rt.Revoked || rt.ExpiresAt <= now))
            .ToListAsync();
        if (expired.Count > 0)
            _context.RefreshTokens.RemoveRange(expired);

        var rawToken = GenerateRawToken();
        _context.RefreshTokens.Add(new RefreshToken
        {
            UserId = userId,
            Token = rawToken,
            SessionId = sessionId,
            SessionStartedAt = startedAt,
            Device = device is { Length: > 300 } ? device[..300] : device,
            ExpiresAt = now.AddDays(_jwtSettings.RefreshTokenExpirationDays),
            CreatedAt = now,
            Revoked = false,
        });
        // Also persists a revocation staged by the caller, so rotation is all or nothing.
        await _context.SaveChangesAsync();

        return rawToken;
    }

    public async Task<(string AccessToken, string RefreshToken)?> RefreshAccessTokenAsync(string refreshToken, string? device = null)
    {
        try
        {
            var entity = await _context.RefreshTokens
                .Include(rt => rt.User)
                .FirstOrDefaultAsync(rt => rt.Token == refreshToken);

            if (entity == null || entity.Revoked || entity.ExpiresAt <= DateTime.UtcNow)
                return null;

            // Rotate: revoke old, issue new
            entity.Revoked = true;
            entity.RevokedAt = DateTime.UtcNow;

            var newAccessToken = GenerateToken(entity.User, entity.SessionId);
            var newRefreshToken = await StoreRefreshTokenAsync(entity.UserId, entity.SessionId, entity.SessionStartedAt, device ?? entity.Device);

            return (newAccessToken, newRefreshToken);
        }
        // Only a missing table means "no session". A busy database must surface as 503,
        // never as 401, which would sign the user out.
        catch (Microsoft.Data.Sqlite.SqliteException error) when (error.SqliteErrorCode == 1)
        {
            return null;
        }
    }

    public async Task RevokeRefreshTokenAsync(string refreshToken)
    {
        try
        {
            var entity = await _context.RefreshTokens
                .FirstOrDefaultAsync(rt => rt.Token == refreshToken && !rt.Revoked);

            if (entity == null)
                return;

            entity.Revoked = true;
            entity.RevokedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // Table may not exist yet — ignore silently
        }
    }

    // ── Password helpers ───────────────────────────────────────────────────────

    public string HashPassword(string password)
        => BCrypt.Net.BCrypt.HashPassword(password, workFactor: 12);

    public bool VerifyPassword(string password, string passwordHash)
        => BCrypt.Net.BCrypt.Verify(password, passwordHash);

    // ── Private helpers ────────────────────────────────────────────────────────

    private static string GenerateRawToken()
    {
        var bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLower();
    }
}
