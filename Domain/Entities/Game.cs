using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace GamesDatabase.Api.Domain.Entities;

public class Game
{
    public int Id { get; set; }
    [JsonIgnore]
    public Guid? CreationRequestId { get; set; }
    [JsonIgnore]
    public string? CreationRequestHash { get; set; }
    public int StatusId { get; set; }
    public string Name { get; set; } = string.Empty;
    [MaxLength(150)]
    public string? Developer { get; set; }

    [Range(0, 100)]
    public int? Grade { get; set; }

    [Range(0, 100)]
    public int? Critic { get; set; }

    public string? CriticProvider { get; set; }

    [Range(0, 100)]
    public int? Story { get; set; }

    [Range(0, 100)]
    public int? Completion { get; set; }

    [Range(0, 100)]
    public decimal? Score { get; private set; }

    public int? PlatformId { get; set; }
    public string? Released { get; set; }
    public string? Started { get; set; }
    public string? Finished { get; set; }
    public string? Comment { get; set; }
    public int? PlayedStatusId { get; set; }

    // Image URLs: logo, horizontal hero/banner, and vertical cover art.
    public string? Logo { get; set; }
    public string? Hero { get; set; }
    public string? Cover { get; set; }

    // Price comparison fields
    public bool? IsCheaperByKey { get; set; }
    public string? KeyStoreUrl { get; set; }

    public bool Favorite { get; set; } = false;
    [JsonIgnore]
    public string? SampleBatchId { get; set; }
    public string? SampleArtworkKey { get; set; }

    // Steam integration
    public int? SteamAppId { get; set; }
    public int? SteamPlaytimeForever { get; set; }
    public int? SteamPlaytime2Weeks { get; set; }
    public DateTime? SteamLastSynced { get; set; }
    // Historical completion is deliberately independent of the current percentage.
    public bool SteamCompletionPreserved { get; set; }
    public string? SteamAchievementsSource { get; set; }
    public DateTime? SteamAchievementsSyncedAt { get; set; }
    public string? SteamAchievementsLastError { get; set; }
    public int? SteamAchievementSchemaVersion { get; set; }
    public long? SteamAchievementSchemaHash { get; set; }
    public string? SteamFinishedSource { get; set; }
    public string? SteamFinishedLastValue { get; set; }
    public DateTime? SteamFinishedSyncedAt { get; set; }
    public string? SteamFinishedRejectedValue { get; set; }
    public string? SteamStartedRejectedValue { get; set; }

    // Positive manual adjustment replaces or supplements Steam; zero/null use Steam.
    public int? ManualPlaytimeMinutes { get; set; }
    public bool ManualPlaytimeIsAdditive { get; set; }

    // The nullable level preserves the old interpretation when only the flag was stored.
    public bool IsManuallyCompleted { get; set; } = false;
    public string? ManualCompletion { get; set; }

    // Export tracking
    public bool ModifiedSinceExport { get; set; } = true;

    public int UserId { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    [JsonIgnore]
    public virtual User User { get; set; } = null!;
    [JsonIgnore]
    public virtual GameStatus Status { get; set; } = null!;
    [JsonIgnore]
    public virtual GamePlatform? Platform { get; set; }
    [JsonIgnore]
    public virtual GamePlayedStatus? PlayedStatus { get; set; }

    // Relación muchos-a-muchos con PlayWith
    [JsonIgnore]
    public virtual ICollection<GamePlayWithMapping> GamePlayWiths { get; set; } = new List<GamePlayWithMapping>();

    [JsonIgnore]
    public virtual ICollection<GameReplay> GameReplays { get; set; } = new List<GameReplay>();

    /// <summary>
    /// Calcula el score automáticamente basado en la fórmula: 10 * (Critic / 100) * (10 / (Story + 10))
    /// </summary>
    public void CalculateScore()
    {
        if (Critic.HasValue && Story.HasValue)
        {
            // Fórmula: 10 * (Critic / 100) * (10 / (Story + 10))
            var scoreValue = 10.0m * (Critic.Value / 100.0m) * (10.0m / (Story.Value + 10.0m));
            Score = Math.Round(scoreValue, 2);
        }
        else
        {
            Score = null;
        }
    }
}
