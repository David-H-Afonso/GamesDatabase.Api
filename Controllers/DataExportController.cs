using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using CsvHelper.Configuration.Attributes;
using Microsoft.Data.Sqlite;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Application.Services.Backup;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Common;

namespace GamesDatabase.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class DataExportController : BaseApiController
{
    private const long MaxImportBytes = 200_000_000;
    private readonly IGameImportExportService _importExportService;
    private readonly ILogger<DataExportController> _logger;
    private readonly IConfiguration _configuration;
    private readonly INetworkSyncService _networkSyncService;
    private readonly IGameService _gameService;
    private readonly GuardedImport _guardedImport;
    private readonly SafetyCopies _safetyCopies;

    public DataExportController(
        IGameImportExportService importExportService,
        ILogger<DataExportController> logger,
        IConfiguration configuration,
        INetworkSyncService networkSyncService,
        IGameService gameService,
        GuardedImport guardedImport,
        SafetyCopies safetyCopies)
    {
        _guardedImport = guardedImport;
        _safetyCopies = safetyCopies;
        _importExportService = importExportService;
        _logger = logger;
        _configuration = configuration;
        _networkSyncService = networkSyncService;
        _gameService = gameService;
    }

    [HttpPost("update-image-urls")]
    [Authorize]
    public async Task<ActionResult<UpdateImageUrlsResult>> UpdateImageUrls([FromQuery] string? imageBaseUrl = null)
    {
        if (CurrentUserId is not > 0) return Unauthorized();
        if (!string.IsNullOrWhiteSpace(imageBaseUrl) && (!Uri.TryCreate(imageBaseUrl, UriKind.Absolute, out var imageOrigin)
            || imageOrigin.Scheme is not ("http" or "https") || imageOrigin.UserInfo.Length != 0 || imageOrigin.Query.Length != 0 || imageOrigin.Fragment.Length != 0 || imageBaseUrl.Length > 1500))
            return BadRequest(new { message = "Image base URL must be an absolute HTTP(S) URL without credentials, query or fragment." });

        var networkSyncPath = _configuration["NetworkSync:NetworkPath"];
        if (string.IsNullOrWhiteSpace(networkSyncPath))
            return BadRequest("NetworkSync:NetworkPath not configured");

        var userId = CurrentUserId.Value;
        var result = await _importExportService.UpdateImageUrlsAsync(
            userId,
            imageBaseUrl,
            networkSyncPath,
            _configuration["ImageSettings:BaseUrl"],
            _configuration["NetworkSync:Username"],
            _configuration["NetworkSync:Password"]);

        return Ok(result);
    }

    [HttpGet("analyze-folders")]
    [Authorize]
    public async Task<ActionResult<FolderAnalysisResult>> AnalyzeFolders()
    {
        if (CurrentUserId is not > 0) return Unauthorized();

        try
        {
            var userId = CurrentUserId.Value;
            var result = await _networkSyncService.AnalyzeFoldersAsync(userId);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error analyzing folders");
            return StatusCode(500, new { message = "Error analyzing folders" });
        }
    }

    [HttpGet("analyze-duplicate-games")]
    [Authorize]
    public async Task<ActionResult<DatabaseDuplicatesResult>> AnalyzeDuplicateGames()
    {
        try
        {
            var userId = GetCurrentUserIdOrDefault(1);
            var result = await _networkSyncService.AnalyzeDatabaseDuplicatesAsync(userId);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error analyzing database duplicates for user {UserId}", GetCurrentUserIdOrDefault(1));
            return StatusCode(500, new { message = "Error analyzing database duplicates" });
        }
    }

    [HttpDelete("orphan-folder")]
    [Authorize]
    public IActionResult DeleteOrphanFolder([FromBody] DeleteOrphanFolderRequest request)
    {
        if (CurrentUserId is not > 0) return Unauthorized();

        if (request == null || string.IsNullOrWhiteSpace(request.FolderName))
            return BadRequest(new { message = "Folder name is required" });
        if (request.FolderName.IndexOfAny(['/', '\\']) >= 0 || request.FolderName is "." or "..") return BadRequest(new { message = "Invalid folder name" });

        var networkSyncPath = _configuration["NetworkSync:NetworkPath"];
        if (string.IsNullOrWhiteSpace(networkSyncPath))
            return StatusCode(500, new { message = "NetworkSync:NetworkPath is not configured" });

        var userId = CurrentUserId.Value;
        var entityRootName = string.Equals(request.EntityType, "Playlist", StringComparison.OrdinalIgnoreCase) ? "Playlists" : "Games";
        var gamesRoot = Path.GetFullPath(Path.Combine(networkSyncPath, userId.ToString(), entityRootName));
        var folderPath = Path.GetFullPath(Path.Combine(gamesRoot, request.FolderName));

        if (!folderPath.StartsWith(gamesRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = "Invalid folder path" });

        if (!Directory.Exists(folderPath))
            return NotFound(new { message = "Folder does not exist" });
        if ((System.IO.File.GetAttributes(folderPath) & FileAttributes.ReparsePoint) != 0) return BadRequest(new { message = "Invalid folder path" });

        try
        {
            DeleteDirectoryRobust(folderPath);
            _logger.LogInformation("Deleted orphan folder {FolderPath} for user {UserId}", folderPath, userId);
            return Ok(new { folderName = request.FolderName, deleted = true, message = $"Carpeta eliminada: {request.FolderName}" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting orphan folder {FolderPath} for user {UserId}", folderPath, userId);
            return StatusCode(500, new { message = "Error deleting orphan folder" });
        }
    }

    [HttpPost("duplicate-games/dismiss")]
    [Authorize]
    public async Task<IActionResult> DismissDuplicateGames([FromBody] DismissDuplicateGamesRequest request)
    {
        if (request == null || request.GameIds == null || request.GameIds.Count < 2)
            return BadRequest(new { message = "At least two game IDs are required" });

        var userId = GetCurrentUserIdOrDefault(1);
        var dismissed = await _networkSyncService.DismissDuplicateGamesAsync(userId, request.GameIds);

        return Ok(new { dismissed, message = dismissed > 0 ? $"Duplicado descartado ({dismissed} pareja/s)." : "No había parejas nuevas para descartar." });
    }

    [HttpDelete("duplicate-games/{id:int}")]
    [Authorize]
    public async Task<IActionResult> DeleteDuplicateGame(int id)
    {
        var userId = GetCurrentUserIdOrDefault(1);
        var deleted = await _gameService.DeleteGameAsync(id, userId);

        if (!deleted)
            return NotFound(new { message = "Game not found" });

        _logger.LogInformation("Deleted duplicate game candidate {GameId} for user {UserId}", id, userId);
        return Ok(new { gameId = id, deleted = true, message = $"Juego eliminado: #{id}" });
    }

    // Busy is left to the middleware, which answers it as retryable.
    private static bool IsDatabaseBusy(Exception error) =>
        (error as SqliteException ?? error.InnerException as SqliteException)?.SqliteErrorCode is 5 or 6;

    private static void DeleteDirectoryRobust(string folderPath)
    {
        foreach (var file in Directory.EnumerateFiles(folderPath, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            TryWithRetries(() =>
            {
                System.IO.File.SetAttributes(file, FileAttributes.Normal);
                System.IO.File.Delete(file);
            });
        }

        var directories = Directory.EnumerateDirectories(folderPath, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .OrderByDescending(path => path.Length)
            .ToList();

        foreach (var directory in directories)
        {
            TryWithRetries(() => Directory.Delete(directory, recursive: false));
        }

        TryWithRetries(() => Directory.Delete(folderPath, recursive: false));
    }

    private static void TryWithRetries(Action action)
    {
        const int maxAttempts = 4;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch when (attempt < maxAttempts)
            {
                Thread.Sleep(100 * attempt);
            }
        }

        action();
    }

    [HttpGet("full")]
    public async Task<IActionResult> ExportFullDatabase()
    {
        try
        {
            var userId = GetCurrentUserIdOrDefault(1);
            var copy = await _importExportService.ExportFullCopyAsync(userId);
            ReportOmitted(copy.Omitted);
            var csvBytes = copy.Content;
            var fileName = $"games_database_full_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
            return File(csvBytes, "text/csv", fileName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error exporting full database");
            return StatusCode(500, new { message = "Error al exportar la base de datos completa" });
        }
    }

    /// <summary>The stored rows the current full copy has to leave out, and why.</summary>
    [HttpGet("full/omissions")]
    public async Task<IActionResult> FullExportOmissions() =>
        Ok((await _importExportService.ExportFullCopyAsync(GetCurrentUserIdOrDefault(1))).Omitted);

    private void ReportOmitted(IReadOnlyList<string> omitted)
    {
        Response.Headers["X-Export-Omitted-Count"] = omitted.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (omitted.Count > 0) _logger.LogWarning("Full export left out {Count} rows with broken references: {Rows}", omitted.Count, omitted);
    }

    // A full copy of a large library is bigger than the 28 MB a request may have by default.
    [HttpPost("full/preview")]
    [RequestSizeLimit(MaxImportBytes), RequestFormLimits(MultipartBodyLengthLimit = MaxImportBytes)]
    public Task<IActionResult> PreviewFullImport(IFormFile csvFile, CancellationToken token) =>
        GuardImportAsync(csvFile, async file => Ok(await _guardedImport.PreviewImportAsync(GetCurrentUserIdOrDefault(1), file, token)), token);

    /// <summary>Writes a copy that was previewed; a full copy of the current library is saved first.</summary>
    [HttpPost("full")]
    [RequestSizeLimit(MaxImportBytes), RequestFormLimits(MultipartBodyLengthLimit = MaxImportBytes)]
    public Task<IActionResult> ImportFullDatabase(IFormFile csvFile, [FromForm] string? confirmation, CancellationToken token) =>
        string.IsNullOrWhiteSpace(confirmation)
            ? Task.FromResult<IActionResult>(BadRequest(new { code = "confirmationRequired", message = "Preview the file and confirm it before importing." }))
            : GuardImportAsync(csvFile, async file => Ok(await _guardedImport.ImportAsync(GetCurrentUserIdOrDefault(1), file, csvFile.FileName, confirmation, token)), token);

    [HttpGet("safety-copies")]
    public async Task<IActionResult> ListSafetyCopies(CancellationToken token) =>
        Ok(await _safetyCopies.ListAsync(GetCurrentUserIdOrDefault(1), token));

    [HttpGet("safety-copies/{id}")]
    public async Task<IActionResult> DownloadSafetyCopy(string id, CancellationToken token) =>
        await _safetyCopies.ReadAsync(GetCurrentUserIdOrDefault(1), id, token) is { } found
            ? File(found.Copy, "text/csv", $"games_database_before_import_{id}.csv")
            : NotFound(new { message = "Copy not found" });

    [HttpPost("safety-copies/{id}/preview")]
    public Task<IActionResult> PreviewUndo(string id, CancellationToken token) =>
        RunImportAsync(async () => await _guardedImport.PreviewUndoAsync(GetCurrentUserIdOrDefault(1), id, token) is { } preview
            ? Ok(preview) : NotFound(new { message = "Copy not found" }));

    /// <summary>Takes back the import that followed this copy; another copy is saved first.</summary>
    [HttpPost("safety-copies/{id}/restore")]
    public Task<IActionResult> UndoImport(string id, [FromForm] string? confirmation, CancellationToken token) =>
        string.IsNullOrWhiteSpace(confirmation)
            ? Task.FromResult<IActionResult>(BadRequest(new { code = "confirmationRequired", message = "Preview the restore and confirm it first." }))
            : RunImportAsync(async () => await _guardedImport.UndoAsync(GetCurrentUserIdOrDefault(1), id, confirmation, token) is { } applied
                ? Ok(applied) : NotFound(new { message = "Copy not found" }));

    private async Task<IActionResult> GuardImportAsync(IFormFile? csvFile, Func<byte[], Task<IActionResult>> action, CancellationToken token)
    {
        if (csvFile == null || csvFile.Length == 0)
            return BadRequest(new { message = "No se proporcionó ningún archivo CSV" });
        if (!csvFile.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = "El archivo debe tener extensión .csv" });
        using var buffer = new MemoryStream();
        await csvFile.CopyToAsync(buffer, token);
        return await RunImportAsync(() => action(buffer.ToArray()));
    }

    private async Task<IActionResult> RunImportAsync(Func<Task<IActionResult>> action)
    {
        try
        {
            return await action();
        }
        catch (ImportRejectedException ex)
        {
            return BadRequest(new { message = ex.Message, errors = ex.Errors });
        }
        catch (ImportStateChangedException ex)
        {
            return Conflict(new { code = "importStateChanged", message = ex.Message });
        }
        catch (NotLatestImportException ex)
        {
            return Conflict(new { code = "notLatestImport", message = ex.Message });
        }
        catch (SafetyCopyFailedException ex)
        {
            return StatusCode(500, new { code = "safetyCopyFailed", message = ex.Message });
        }
        catch (Exception ex) when (ImportRejectedException.IsBadData(ex))
        {
            _logger.LogWarning(ex, "Rejected a full import");
            return BadRequest(new { message = ImportRejectedException.BadValue, errors = new[] { ImportRejectedException.BadValue } });
        }
        catch (Exception ex) when (!IsDatabaseBusy(ex))
        {
            _logger.LogError(ex, "Error importing full database");
            return StatusCode(500, new { message = "Error al importar la base de datos completa" });
        }
    }
    [HttpPost("selective-games-export")]
    public async Task<IActionResult> SelectiveExportGames([FromBody] SelectiveExportRequest request)
    {
        if (request.GameIds == null || request.GameIds.Count == 0)
            return BadRequest(new { message = "No game IDs provided" });

        try
        {
            var userId = GetCurrentUserIdOrDefault(1);
            var csvBytes = await _importExportService.SelectiveExportGamesAsync(request, userId);
            var fileName = $"games_selective_export_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
            return File(csvBytes, "text/csv", fileName);
        }
        catch (SelectiveConfigurationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in selective export");
            return StatusCode(500, new { message = "Error generating selective export" });
        }
    }

    [HttpPost("selective-games-import")]
    public async Task<IActionResult> SelectiveImportGames(
        [FromForm] IFormFile? csvFile,
        [FromForm] string? csvText,
        [FromForm] string? configJson)
    {
        if (csvFile == null && string.IsNullOrWhiteSpace(csvText))
            return BadRequest(new { message = "No CSV source provided. Supply csvFile or csvText." });

        try
        {
            var userId = GetCurrentUserIdOrDefault(1);
            Stream? fileStream = csvFile?.OpenReadStream();
            try
            {
                var result = await _importExportService.SelectiveImportGamesAsync(fileStream, csvText, configJson, userId);
                return Ok(result);
            }
            finally
            {
                fileStream?.Dispose();
            }
        }
        catch (SelectiveConfigurationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (ImportRejectedException ex)
        {
            return BadRequest(new { message = ex.Message, errors = ex.Errors });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in selective import");
            return StatusCode(500, new { message = "Error during selective import" });
        }
    }

    [HttpPost("clear-image-cache")]
    [Authorize]
    public IActionResult ClearImageCache()
    {
        if (CurrentUserId is not > 0) return Unauthorized();

        var networkSyncPath = _configuration["NetworkSync:NetworkPath"];
        if (string.IsNullOrWhiteSpace(networkSyncPath))
            return StatusCode(500, new { message = "NetworkSync:NetworkPath is not configured" });

        var cacheRoot = Path.Combine(Path.GetFullPath(networkSyncPath), "_proxy_cache");
        var cacheDir = User.IsInRole("Admin") ? cacheRoot : Path.Combine(cacheRoot, CurrentUserId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!Directory.Exists(cacheDir))
            return Ok(new { deletedFiles = 0, message = "Cache directory does not exist, nothing to clear." });

        var deleted = 0;
        if ((System.IO.File.GetAttributes(cacheDir) & FileAttributes.ReparsePoint) != 0) return BadRequest(new { message = "Invalid image cache path." });
        foreach (var file in Directory.EnumerateFiles(cacheDir, "*.webp", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            try { System.IO.File.Delete(file); deleted++; }
            catch { /* ignore locked files */ }
        }

        _logger.LogInformation("Image proxy cache cleared: {Count} files deleted", deleted);
        return Ok(new { deletedFiles = deleted, message = $"Cache limpiado: {deleted} archivos eliminados." });
    }
}

public class FullExportModel
{
    public string Type { get; set; } = "";
    public string Name { get; set; } = "";
    [Optional]
    public string? Developer { get; set; }
    [Optional]
    public string? CollectionPreferencesJson { get; set; }
    public string Color { get; set; } = "";
    public string? IsActive { get; set; }
    public string? SortOrder { get; set; }
    public string? IsDefault { get; set; }
    public string? StatusType { get; set; }
    public string? Status { get; set; }
    public string? Platform { get; set; }
    public string? PlayWith { get; set; }
    public string? PlayedStatus { get; set; }
    public string? Released { get; set; }
    public string? Started { get; set; }
    public string? Finished { get; set; }
    public string? Score { get; set; }
    public string? Critic { get; set; }
    public string? CriticProvider { get; set; }
    public string? Grade { get; set; }
    public string? Completion { get; set; }
    public string? Story { get; set; }
    public string? Comment { get; set; }
    public string? Logo { get; set; }
    public string? Hero { get; set; }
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
    [Optional]
    public string? IsManuallyCompleted { get; set; }
    [Optional]
    public string? ManualCompletion { get; set; }
    [Optional]
    public string? SteamCompletionPreserved { get; set; }
    public string? Description { get; set; }
    public string? FiltersJson { get; set; }
    public string? SortingJson { get; set; }
    public string? IsPublic { get; set; }
    public string? CreatedBy { get; set; }
    [Optional]
    public string? ViewPinnedSlot { get; set; }
    [Optional]
    public string? ViewLastUsedAt { get; set; }
    public string? HistoryField { get; set; }
    public string? HistoryOldValue { get; set; }
    public string? HistoryNewValue { get; set; }
    public string? PlaylistId { get; set; }
    public string? PlaylistName { get; set; }
    public string? PlaylistHeroUrl { get; set; }
    public string? PlaylistCoverUrl { get; set; }
    public string? PlaylistLogoUrl { get; set; }
    public string? PlaylistMaxLength { get; set; }
    public string? GameId { get; set; }
    public string? Position { get; set; }
    // Last on purpose: a file cut anywhere then loses part of a value and fails its seal.
    [Optional]
    public string? DataJson { get; set; }
}

public class UpdateImageUrlsResult
{
    public int TotalGames { get; set; }
    public int UpdatedGames { get; set; }
    public int SkippedGames { get; set; }
    public int AlreadyCorrect { get; set; }
    public int NoImagesFound { get; set; }
    public List<string> Errors { get; set; } = new();
    public bool NasAccessible { get; set; }
    public string? NasWarning { get; set; }
}
