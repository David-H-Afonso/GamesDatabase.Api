using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;

namespace GamesDatabase.Api.Application.Interfaces;

public interface IAuthService
{
    /// <summary>Signs in with a username or an email.</summary>
    Task<LoginResponse?> AuthenticateAsync(string usernameOrEmail, string? password, string? device = null);

    /// <summary>
    /// Issues an access token. With a session identifier the token stops working as
    /// soon as that session is closed.
    /// </summary>
    string GenerateToken(User user, string? sessionId = null);

    /// <summary>Opens a new session and returns its access and refresh tokens.</summary>
    Task<(string AccessToken, string RefreshToken)> StartSessionAsync(User user, string? device = null);

    Task<bool> IsSessionActiveAsync(int userId, string sessionId);
    Task<List<UserSessionDto>> GetSessionsAsync(int userId, string? currentSessionId);

    /// <summary>Closes one session of this user. Returns false when it does not exist.</summary>
    Task<bool> RevokeSessionAsync(int userId, string sessionId);

    /// <summary>Closes every session of this user except the one given, if any.</summary>
    Task RevokeOtherSessionsAsync(int userId, string? keepSessionId);

    /// <summary>
    /// Validates a refresh token, rotates it (revokes old + issues new), and
    /// returns a fresh access token + the new refresh token. Returns null if
    /// the token is invalid, expired, or already revoked.
    /// </summary>
    Task<(string AccessToken, string RefreshToken)?> RefreshAccessTokenAsync(string refreshToken, string? device = null);

    /// <summary>Revokes a refresh token so it can no longer be used.</summary>
    Task RevokeRefreshTokenAsync(string refreshToken);

    string HashPassword(string password);
    bool VerifyPassword(string password, string passwordHash);
}
