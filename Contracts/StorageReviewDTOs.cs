namespace GamesDatabase.Api.Contracts;

/// <summary>Folders on disk that belong together, or one that nothing uses.</summary>
public sealed record FolderReviewDto(string EntityType, string Name, int? OwnerId, List<ReviewedFolderDto> Folders);

/// <param name="SavesHere">The next copy of the game or playlist is written in this folder.</param>
/// <param name="ShowsImages">A stored image address points inside this folder.</param>
/// <param name="SavedName">The name written in the folder when it was last saved.</param>
public sealed record ReviewedFolderDto(string FolderName, bool SavesHere, bool ShowsImages, List<ReviewedImageDto> Images,
    long SizeBytes, int FileCount, DateTime? ModifiedAt, string? SavedName)
{
    public bool InUse => SavesHere || ShowsImages;
}

public sealed record ReviewedImageDto(string Type, string Url, long SizeBytes);

public sealed record StorageFolderRequest(string FolderName, string EntityType = "Game");
