using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using GamesDatabase.Api.Domain.Entities;

namespace GamesDatabase.Api.Contracts;

/// <summary>
/// Anonymous initial-setup state. `DefaultCredentialsAvailable` is true only
/// while the seeded default admin still has no password. The default username
/// is exposed only in that state and only because it is the well-known
/// bootstrap value, never a real, user-chosen account.
/// </summary>
public class SetupStatusDto
{
    public bool DefaultCredentialsAvailable { get; set; }
    public string? DefaultUsername { get; set; }
}

public class LoginRequest
{
    /// <summary>Username or email.</summary>
    [Required]
    public string Username { get; set; } = string.Empty;

    public string? Password { get; set; }
}

public class LoginResponse
{
    public int UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? PreferredLanguage { get; set; }
    public string? AvatarUrl { get; set; }
    public string? SteamId { get; set; }
    public string? SteamNickname { get; set; }
    public string? SteamAvatarUrl { get; set; }
}

public class RefreshTokenRequest
{
    [Required]
    public string RefreshToken { get; set; } = string.Empty;
}

public class RefreshTokenResponse
{
    public string Token { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
}

public class LogoutRequest
{
    [Required]
    public string RefreshToken { get; set; } = string.Empty;
}

public class UserSessionDto
{
    public string Id { get; set; } = string.Empty;
    public string? Device { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime LastUsedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool IsCurrent { get; set; }
}

public class CreateUserRequest
{
    [Required]
    [MaxLength(50)]
    public string Username { get; set; } = string.Empty;

    [MaxLength(254)]
    public string? Email { get; set; }

    public string? Password { get; set; }

    [Required]
    public string Role { get; set; } = "Standard";
    public bool TutorialEnabled { get; set; } = true;
    [RegularExpression("^(en|es)$", ErrorMessage = "invalidPreferredLanguage")]
    public string? PreferredLanguage { get; set; }
}

public class UpdateUserRequest
{
    [MaxLength(50)]
    public string? Username { get; set; }

    /// <summary>Omitted keeps the current email; an empty value removes it.</summary>
    [MaxLength(254)]
    public string? Email { get; set; }

    /// <summary>JPEG, PNG or WebP as a data URL. Omitted keeps the current photo; an empty value removes it.</summary>
    public string? AvatarUrl { get; set; }

    public string? Role { get; set; }

    public bool? UseScoreColors { get; set; }

    public string? ScoreProvider { get; set; }

    public bool? ShowPriceComparisonIcon { get; set; }
    public bool? TutorialEnabled { get; set; }
    [RegularExpression("^(en|es)$", ErrorMessage = "invalidPreferredLanguage")]
    public string? PreferredLanguage { get; set; }
}

public class ChangePasswordRequest
{
    [Required]
    public string? NewPassword { get; set; }
}

public class UserDto
{
    public int Id { get; set; }
    public string Username { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string Role { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
    public bool HasPassword { get; set; }
    public bool UseScoreColors { get; set; }
    public string ScoreProvider { get; set; } = "Metacritic";
    public bool ShowPriceComparisonIcon { get; set; }
    public bool TutorialEnabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? PreferredLanguage { get; set; }
    public string? AvatarUrl { get; set; }
    public string? SteamId { get; set; }
    public string? SteamNickname { get; set; }
    public string? SteamAvatarUrl { get; set; }
    public DateTime? SteamLinkedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
