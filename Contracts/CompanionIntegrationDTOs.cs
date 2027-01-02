using System.ComponentModel.DataAnnotations;

namespace GamesDatabase.Api.Contracts;

public sealed class CompanionAuthorizeRequest
{
    [Required, MaxLength(100)] public string ClientId { get; set; } = "";
    [Required, MaxLength(128)] public string RedirectUri { get; set; } = "";
    [Required, MaxLength(512)] public string State { get; set; } = "";
    [Required, MaxLength(43)] public string CodeChallenge { get; set; } = "";
    [Required, MaxLength(10)] public string CodeChallengeMethod { get; set; } = "";
    [Required, MaxLength(128)] public string Scope { get; set; } = "";
    [Required, MaxLength(100)] public string DeviceName { get; set; } = "";
    public bool Approved { get; set; }
}

public sealed class CompanionTokenRequest
{
    [Required, MaxLength(32)] public string GrantType { get; set; } = "";
    [Required, MaxLength(100)] public string ClientId { get; set; } = "";
    [MaxLength(128)] public string? RedirectUri { get; set; }
    [MaxLength(128)] public string? Code { get; set; }
    [MaxLength(128)] public string? CodeVerifier { get; set; }
    public Guid? DeviceId { get; set; }
    [MaxLength(128)] public string? RefreshToken { get; set; }
}

public sealed record CompanionCatalogDto(Guid CatalogId, IReadOnlyList<CompanionCatalogGameDto> Games);
public sealed record CompanionCatalogGameDto(int Id, string Name, string? Platform, int? SteamAppId);

public sealed record CompanionDeviceDto(Guid Id, string DeviceName, string Scope, DateTime CreatedAt,
    DateTime? LastUsedAt, DateTime? ExpiresAt, DateTime? RevokedAt);
