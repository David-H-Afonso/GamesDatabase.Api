using CsvHelper.Configuration.Attributes;

namespace GamesDatabase.Api.Domain.Entities;

public class ExportRecord
{
    [Name("Type")]
    public string Type { get; set; } = string.Empty;

    [Name("Name")]
    public string Name { get; set; } = string.Empty;
    [Optional, Name("Developer")]
    public string? Developer { get; set; }
    [Optional, Name("CollectionPreferencesJson")]
    public string? CollectionPreferencesJson { get; set; }

    [Name("Color")]
    public string? Color { get; set; }

    [Name("IsActive")]
    public string? IsActive { get; set; }

    [Name("SortOrder")]
    public string? SortOrder { get; set; }

    [Name("IsDefault")]
    public string? IsDefault { get; set; }

    [Name("StatusType")]
    public string? StatusType { get; set; }

    [Name("Status")]
    public string? Status { get; set; }

    [Name("Platform")]
    public string? Platform { get; set; }

    [Name("PlayWith")]
    public string? PlayWith { get; set; }

    [Name("PlayedStatus")]
    public string? PlayedStatus { get; set; }

    [Name("Released")]
    public string? Released { get; set; }

    [Name("Started")]
    public string? Started { get; set; }

    [Name("Finished")]
    public string? Finished { get; set; }

    [Name("Score")]
    public string? Score { get; set; }

    [Name("Critic")]
    public string? Critic { get; set; }

    [Name("CriticProvider")]
    public string? CriticProvider { get; set; }

    [Name("Grade")]
    public string? Grade { get; set; }

    [Name("Completion")]
    public string? Completion { get; set; }

    [Name("Story")]
    public string? Story { get; set; }

    [Name("Comment")]
    public string? Comment { get; set; }

    [Name("Logo")]
    public string? Logo { get; set; }

    [Name("Hero")]
    public string? Hero { get; set; }

    [Name("Cover")]
    public string? Cover { get; set; }

    [Name("IsCheaperByKey")]
    public string? IsCheaperByKey { get; set; }

    [Name("KeyStoreUrl")]
    public string? KeyStoreUrl { get; set; }

    [Name("Favorite")]
    public string? Favorite { get; set; }

    [Name("SteamAppId")]
    public string? SteamAppId { get; set; }

    [Name("SteamPlaytimeForever")]
    public string? SteamPlaytimeForever { get; set; }

    [Name("SteamPlaytime2Weeks")]
    public string? SteamPlaytime2Weeks { get; set; }

    [Name("SteamLastSynced")]
    public string? SteamLastSynced { get; set; }

    [Name("ManualPlaytimeMinutes")]
    public string? ManualPlaytimeMinutes { get; set; }
    [Optional, Name("ManualPlaytimeIsAdditive")]
    public string? ManualPlaytimeIsAdditive { get; set; }

    [Optional, Name("IsManuallyCompleted")]
    public string? IsManuallyCompleted { get; set; }

    [Optional, Name("ManualCompletion")]
    public string? ManualCompletion { get; set; }

    [Optional, Name("SteamCompletionPreserved")]
    public string? SteamCompletionPreserved { get; set; }

    [Name("Description")]
    public string? Description { get; set; }

    [Name("FiltersJson")]
    public string? FiltersJson { get; set; }

    [Name("SortingJson")]
    public string? SortingJson { get; set; }

    [Name("IsPublic")]
    public string? IsPublic { get; set; }

    [Name("CreatedBy")]
    public string? CreatedBy { get; set; }

    [Optional, Name("ViewPinnedSlot")]
    public string? ViewPinnedSlot { get; set; }

    [Optional, Name("ViewLastUsedAt")]
    public string? ViewLastUsedAt { get; set; }

    [Name("PlaylistId")]
    public string? PlaylistId { get; set; }

    [Name("PlaylistName")]
    public string? PlaylistName { get; set; }

    [Name("PlaylistHeroUrl")]
    public string? PlaylistHeroUrl { get; set; }

    [Name("PlaylistCoverUrl")]
    public string? PlaylistCoverUrl { get; set; }

    [Name("PlaylistLogoUrl")]
    public string? PlaylistLogoUrl { get; set; }

    [Name("PlaylistMaxLength")]
    public string? PlaylistMaxLength { get; set; }

    [Name("GameId")]
    public string? GameId { get; set; }

    [Name("Position")]
    public string? Position { get; set; }
}
