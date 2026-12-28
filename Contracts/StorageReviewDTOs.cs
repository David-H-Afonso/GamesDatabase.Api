namespace GamesDatabase.Api.Contracts;

/// <summary>Folders left over from one game or playlist, or from something that is no longer in the library.</summary>
/// <param name="Current">What the game or playlist shows now, to compare. Empty without an owner.</param>
public sealed record FolderReviewDto(string EntityType, string Name, int? OwnerId, List<ReviewedImageDto> Current, List<ReviewedFolderDto> Folders);

/// <param name="Repeated">Everything inside is also in the folder in use: deleting this one loses nothing.</param>
/// <param name="CanUse">Its pictures can replace the current ones, which are saved and would not be lost.</param>
/// <param name="SavedName">The name written in the folder when it was last saved.</param>
public sealed record ReviewedFolderDto(string FolderName, bool Repeated, bool CanUse, List<ReviewedImageDto> Images,
    long SizeBytes, int FileCount, DateTime? ModifiedAt, string? SavedName);

/// <param name="Same">Identical to the current one of the same type.</param>
public sealed record ReviewedImageDto(string Type, string Url, bool Same);

public sealed record StorageFolderRequest(string FolderName, string EntityType = "Game");
