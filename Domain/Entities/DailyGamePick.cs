namespace GamesDatabase.Api.Domain.Entities;

public sealed class DailyGamePick
{
    public int UserId { get; set; }
    public int DayNumber { get; set; }
    public string FilterKey { get; set; } = string.Empty;
    public string GameIdsJson { get; set; } = "[]";
}
