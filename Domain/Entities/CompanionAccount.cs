namespace GamesDatabase.Api.Domain.Entities;

/// <summary>Names the games of an account, so that a PC never mixes the game ids of two accounts.</summary>
public sealed class CompanionAccount
{
    public int UserId { get; set; }
    public User User { get; set; } = null!;
    public Guid CatalogId { get; set; }
}
