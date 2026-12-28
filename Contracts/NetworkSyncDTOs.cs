namespace GamesDatabase.Api.Contracts;

public sealed record NetworkSyncStats(double ElapsedSeconds, int TotalGames, int GamesSynced, int GamesSkipped, int ImagesSynced,
    int ImagesRetried, int ImagesFailed, int FilesWritten, int TotalPlaylists, int PlaylistsSynced, int PlaylistImagesSynced);

public sealed record NetworkSyncFailedImage(string GameName, List<string> ImageTypes, string Kind = "game", int? Id = null, string Reason = "download");

public sealed record NetworkSyncReport(NetworkSyncStats Stats, List<NetworkSyncFailedImage> FailedImages, List<string>? OmittedRows = null);

public sealed record NetworkSyncJobDto(Guid Id, bool FullExport, string State, bool CancelRequested, DateTime CreatedAt, DateTime? StartedAt,
    DateTime? FinishedAt, int TotalGames, int ProcessedGames, string? Error, NetworkSyncReport? Result);

public sealed record NetworkSyncCurrentJobResponse(NetworkSyncJobDto? Job);