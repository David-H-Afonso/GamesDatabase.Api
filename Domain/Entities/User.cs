using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace GamesDatabase.Api.Domain.Entities;

public enum UserRole
{
    Standard = 0,
    Admin = 1
}

public class User
{
    public int Id { get; set; }

    [Required]
    [MaxLength(50)]
    public string Username { get; set; } = string.Empty;

    /// <summary>Optional second identifier for signing in, stored trimmed and in lower case.</summary>
    [MaxLength(254)]
    public string? Email { get; set; }

    [JsonIgnore]
    public string? PasswordHash { get; set; }

    [Required]
    public UserRole Role { get; set; } = UserRole.Standard;

    public bool IsDefault { get; set; } = false;

    // User preferences
    public bool UseScoreColors { get; set; } = false;
    public string ScoreProvider { get; set; } = "Metacritic";
    public bool ShowPriceComparisonIcon { get; set; } = false;
    // Existing accounts stay uninterrupted; new users explicitly choose the guide.
    public bool TutorialEnabled { get; set; }
    public string? PreferredLanguage { get; set; }

    /// <summary>Small profile photo as a data URL; without one the Steam avatar or the initial is shown.</summary>
    public string? AvatarUrl { get; set; }

    // Steam integration
    public string? SteamId { get; set; }
    public string? SteamNickname { get; set; }
    public string? SteamAvatarUrl { get; set; }
    public DateTime? SteamLinkedAt { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    [JsonIgnore]
    public virtual ICollection<Game> Games { get; set; } = new List<Game>();
    [JsonIgnore]
    public virtual ICollection<GamePlatform> Platforms { get; set; } = new List<GamePlatform>();
    [JsonIgnore]
    public virtual ICollection<GameStatus> Statuses { get; set; } = new List<GameStatus>();
    [JsonIgnore]
    public virtual ICollection<GamePlayWith> PlayWiths { get; set; } = new List<GamePlayWith>();
    [JsonIgnore]
    public virtual ICollection<GamePlayedStatus> PlayedStatuses { get; set; } = new List<GamePlayedStatus>();
    [JsonIgnore]
    public virtual ICollection<GameView> Views { get; set; } = new List<GameView>();
    [JsonIgnore]
    public virtual ICollection<Playlist> Playlists { get; set; } = new List<Playlist>();
    [JsonIgnore]
    public virtual ICollection<GameReplayType> ReplayTypes { get; set; } = new List<GameReplayType>();
    [JsonIgnore]
    public virtual ICollection<GameReplay> Replays { get; set; } = new List<GameReplay>();
    [JsonIgnore]
    public virtual ICollection<GameHistoryEntry> HistoryEntries { get; set; } = new List<GameHistoryEntry>();
}
