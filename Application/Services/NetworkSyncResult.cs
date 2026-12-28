namespace GamesDatabase.Api.Application.Services;

public class NetworkSyncResult
{
    public bool Success { get; set; }
    public TimeSpan ElapsedTime { get; set; }
    public int TotalGames { get; set; }
    public int GamesSynced { get; set; }
    public int GamesSkipped { get; set; }
    public int ImagesSynced { get; set; }
    public int ImagesRetried { get; set; }
    public int ImagesFailed { get; set; }
    public int FilesWritten { get; set; }
    public int TotalPlaylists { get; set; }
    public int PlaylistsSynced { get; set; }
    public int PlaylistImagesSynced { get; set; }
    public string? ErrorMessage { get; set; }
    public List<FailedImageInfo> FailedImages { get; set; } = new();
    public List<string> OmittedRows { get; set; } = new();
}

public class FailedImageInfo
{
    public string GameName { get; set; } = string.Empty;
    public List<string> ImageTypes { get; set; } = new();
    /// <summary>"game" or "playlist".</summary>
    public string Kind { get; set; } = "game";
    public int? Id { get; set; }
    /// <summary>"missing": our own address without a file. "download": the site did not give the image.</summary>
    public string Reason { get; set; } = "download";
}
