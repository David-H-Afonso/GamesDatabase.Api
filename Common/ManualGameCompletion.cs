using GamesDatabase.Api.Domain.Entities;

namespace GamesDatabase.Api.Common;

public static class ManualGameCompletion
{
    public const string None = "none";
    public const string Completed = "completed";
    public const string Full = "full";

    public static bool IsValid(string? level) => level is None or Completed or Full;

    public static string Level(bool marked, string? level, int? steamAppId) => !marked ? None : level ?? (steamAppId.HasValue ? Completed : Full);

    public static void Apply(Game game, string? level, bool? legacyFlag)
    {
        if (!string.IsNullOrEmpty(level))
        {
            if (!IsValid(level)) return;
            game.IsManuallyCompleted = level != None;
            game.ManualCompletion = level == None ? null : level;
        }
        else if (legacyFlag.HasValue)
        {
            game.IsManuallyCompleted = legacyFlag.Value;
            if (!legacyFlag.Value) game.ManualCompletion = null;
        }
    }
}
