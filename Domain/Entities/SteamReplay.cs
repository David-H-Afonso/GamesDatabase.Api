namespace GamesDatabase.Api.Domain.Entities;

/// <summary>One year of Steam Replay, kept here because Steam stops giving it when the user stops sharing it.</summary>
public sealed class SteamReplay
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public int Year { get; set; }
    public string DataJson { get; set; } = "{}";
    public DateTime FetchedAt { get; set; }
    public User User { get; set; } = null!;
}
