using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Contracts;

namespace GamesDatabase.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ExportController : BaseApiController
{
    private readonly IZipExportService _zipExportService;
    private readonly INetworkSyncService _networkSyncService;
    private readonly ILogger<ExportController> _logger;
    private readonly IConfiguration _configuration;
    private readonly NetworkSyncJobService _networkJobs;

    public ExportController(
        IZipExportService zipExportService,
        INetworkSyncService networkSyncService,
        ILogger<ExportController> logger,
        IConfiguration configuration,
        NetworkSyncJobService networkJobs)
    {
        _networkJobs = networkJobs;
        _zipExportService = zipExportService;
        _networkSyncService = networkSyncService;
        _logger = logger;
        _configuration = configuration;
    }

    /// <summary>
    /// Downloads a complete ZIP export of the Games Database
    /// </summary>
    /// <param name="full">If true, exports all games regardless of cache. If false, only exports modified games and retries failed images.</param>
    /// <returns>ZIP file containing games, settings, and backup CSV</returns>
    [HttpGet("zip")]
    public async Task<IActionResult> GetZip([FromQuery] bool full = false, [FromQuery] bool? fullExport = null)
    {
        try
        {
            var effectiveFullExport = fullExport ?? full;
            _logger.LogInformation("Starting ZIP export generation (full: {Full})", effectiveFullExport);

            // The ZIP service uses the authenticated owner context and generates
            // CSV directly. No request credential is needed by its media transport.
            var result = await _zipExportService.BuildZipAsync(null, effectiveFullExport);
            var fileName = $"games_database_export_{DateTime.UtcNow:yyyy-MM-dd}.zip";

            _logger.LogInformation(
                "ZIP export completed successfully: {FileName} ({Size:N0} bytes) - " +
                "Time: {Time:F2}s, Games: {Exported}/{Total} exported, {Skipped} skipped, " +
                "Images: {ImagesDownloaded} downloaded ({ImagesRetried} retried, {ImagesFailed} failed)",
                fileName,
                result.ZipBytes.Length,
                result.ElapsedTime.TotalSeconds,
                result.GamesExported,
                result.TotalGames,
                result.GamesSkipped,
                result.ImagesDownloaded,
                result.ImagesRetried,
                result.ImagesFailed
            );

            // Add export stats as custom headers
            Response.Headers["X-Export-Time-Seconds"] = result.ElapsedTime.TotalSeconds.ToString("F2");
            Response.Headers["X-Export-Total-Games"] = result.TotalGames.ToString();
            Response.Headers["X-Export-Games-Exported"] = result.GamesExported.ToString();
            Response.Headers["X-Export-Games-Skipped"] = result.GamesSkipped.ToString();
            Response.Headers["X-Export-Images-Downloaded"] = result.ImagesDownloaded.ToString();
            Response.Headers["X-Export-Images-Retried"] = result.ImagesRetried.ToString();
            Response.Headers["X-Export-Images-Failed"] = result.ImagesFailed.ToString();
            Response.Headers["X-Export-Omitted-Count"] = result.OmittedRows.Count.ToString();

            return File(result.ZipBytes, "application/zip", fileName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to generate ZIP export");
            return StatusCode(500, new { message = "Failed to generate ZIP export", code = "zipExportFailed" });
        }
    }

    /// <summary>
    /// Synchronizes the Games Database to a network share
    /// </summary>
    /// <param name="request">Sync request with fullExport flag</param>
    /// <returns>Sync operation result with statistics</returns>
    [HttpPost("sync-to-network")]
    public async Task<IActionResult> SyncToNetwork([FromBody] SyncToNetworkRequest request)
    {
        if (CurrentUserId is not > 0) return Unauthorized();

        try
        {
            var userId = CurrentUserId.Value;
            _logger.LogInformation("Starting network sync for user {UserId} (full: {Full})", userId, request.FullExport);

            var result = await _networkSyncService.SyncToNetworkAsync(userId, request.FullExport);

            if (!result.Success)
            {
                _logger.LogWarning("Network sync failed: {Error}", result.ErrorMessage);
                if (result.ErrorMessage == "syncAlreadyRunning") return Conflict(new { message = "A backup for this account is already running.", code = "syncAlreadyRunning" });
                return StatusCode(500, new
                {
                    message = "Network sync failed",
                    error = "The account backup could not complete. Check the server backup configuration.",
                    code = "networkSyncFailed",
                    stats = new
                    {
                        elapsedSeconds = result.ElapsedTime.TotalSeconds,
                        totalGames = result.TotalGames,
                        gamesSynced = result.GamesSynced,
                        gamesSkipped = result.GamesSkipped,
                        imagesSynced = result.ImagesSynced,
                        imagesRetried = result.ImagesRetried,
                        imagesFailed = result.ImagesFailed,
                        filesWritten = result.FilesWritten,
                        totalPlaylists = result.TotalPlaylists,
                        playlistsSynced = result.PlaylistsSynced,
                        playlistImagesSynced = result.PlaylistImagesSynced
                    }
                });
            }

            _logger.LogInformation(
                "Network sync completed successfully - " +
                "Time: {Time:F2}s, Games: {Synced}/{Total} synced, {Skipped} skipped, " +
                "Images: {ImagesSynced} synced ({ImagesRetried} retried, {ImagesFailed} failed), " +
                "Files: {FilesWritten} written",
                result.ElapsedTime.TotalSeconds,
                result.GamesSynced,
                result.TotalGames,
                result.GamesSkipped,
                result.ImagesSynced,
                result.ImagesRetried,
                result.ImagesFailed,
                result.FilesWritten
            );

            return Ok(new
            {
                message = "Network sync completed successfully",
                stats = new
                {
                    elapsedSeconds = result.ElapsedTime.TotalSeconds,
                    totalGames = result.TotalGames,
                    gamesSynced = result.GamesSynced,
                    gamesSkipped = result.GamesSkipped,
                    imagesSynced = result.ImagesSynced,
                    imagesRetried = result.ImagesRetried,
                    imagesFailed = result.ImagesFailed,
                    filesWritten = result.FilesWritten,
                    totalPlaylists = result.TotalPlaylists,
                    playlistsSynced = result.PlaylistsSynced,
                    playlistImagesSynced = result.PlaylistImagesSynced
                },
                failedImages = result.FailedImages.Select(f => new
                {
                    gameName = f.GameName,
                    imageTypes = f.ImageTypes
                }).ToList()
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Network sync failed with exception: {Message}", ex.Message);

            // Details remain in server logs, not in an authenticated browser's
            // response, copied diagnostics, or reverse-proxy error documents.
            return StatusCode(500, new { message = "Network sync failed", code = "networkSyncFailed" });
        }
    }

    /// <summary>Starts a network backup in the background, or returns the one already running.</summary>
    [HttpPost("network-jobs")]
    public async Task<IActionResult> StartNetworkJob([FromBody] SyncToNetworkRequest request, CancellationToken token)
    {
        if (CurrentUserId is not > 0) return Unauthorized();
        return Accepted(new NetworkSyncCurrentJobResponse(await _networkJobs.QueueAsync(CurrentUserId.Value, request.FullExport, token)));
    }

    [HttpGet("network-jobs/current")]
    public async Task<IActionResult> CurrentNetworkJob(CancellationToken token)
    {
        if (CurrentUserId is not > 0) return Unauthorized();
        return Ok(new NetworkSyncCurrentJobResponse(await _networkJobs.GetCurrentAsync(CurrentUserId.Value, token)));
    }

    [HttpGet("network-jobs/{id:guid}")]
    public async Task<IActionResult> GetNetworkJob(Guid id, CancellationToken token)
    {
        if (CurrentUserId is not > 0) return Unauthorized();
        return await _networkJobs.GetAsync(CurrentUserId.Value, id, token) is { } job ? Ok(new NetworkSyncCurrentJobResponse(job)) : NotFound();
    }

    [HttpPost("network-jobs/{id:guid}/cancel")]
    public async Task<IActionResult> CancelNetworkJob(Guid id, CancellationToken token)
    {
        if (CurrentUserId is not > 0) return Unauthorized();
        return await _networkJobs.CancelAsync(CurrentUserId.Value, id, token) is { } job ? Ok(new NetworkSyncCurrentJobResponse(job)) : NotFound();
    }

    /// <summary>
    /// Automated network sync endpoint for scheduled tasks (uses API Key authentication)
    /// </summary>
    /// <param name="apiKey">API Key for authentication</param>
    /// <param name="full">If true, performs full sync. If false, performs partial sync (default: false)</param>
    /// <returns>Sync operation result</returns>
    [HttpPost("auto-sync")]
    public async Task<IActionResult> AutoSync([FromQuery] string? apiKey = null, [FromQuery] bool full = false,
        [FromHeader(Name = "X-Api-Key")] string? headerKey = null)
    {
        if (!LocalAutomationRequest.IsLocal(HttpContext))
        {
            _logger.LogWarning("Auto-sync attempted from outside the local network");
            return StatusCode(403, new { message = "Auto-sync is only available on local installations" });
        }

        try
        {
            // Validate API Key from environment variable
            var configuredApiKey = Environment.GetEnvironmentVariable("AUTOMATION_API_KEY")
                                ?? _configuration["AutomationSettings:ApiKey"];

            if (string.IsNullOrWhiteSpace(configuredApiKey))
            {
                _logger.LogWarning("Auto-sync attempted but API Key is not configured");
                return Unauthorized(new { message = "Invalid API Key" });
            }

            var given = string.IsNullOrWhiteSpace(headerKey) ? apiKey : headerKey;
            if (string.IsNullOrWhiteSpace(given) || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(configuredApiKey)))
            {
                _logger.LogWarning("Auto-sync attempted with invalid API Key");
                return Unauthorized(new { message = "Invalid API Key" });
            }

            if (string.IsNullOrWhiteSpace(headerKey))
                _logger.LogWarning("Auto-sync received its API Key in the address, where it can be logged. Send it in the X-Api-Key header");

            var userId = GetCurrentUserIdOrDefault(1);
            _logger.LogInformation("Starting automated network sync for user {UserId} (full: {Full})", userId, full);

            var result = await _networkSyncService.SyncToNetworkAsync(userId, full);

            if (!result.Success)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = "Sync failed",
                    stats = new
                    {
                        elapsedSeconds = result.ElapsedTime.TotalSeconds,
                        totalGames = result.TotalGames,
                        gamesSynced = result.GamesSynced,
                        gamesSkipped = result.GamesSkipped,
                        imagesSynced = result.ImagesSynced,
                        imagesRetried = result.ImagesRetried,
                        imagesFailed = result.ImagesFailed,
                        filesWritten = result.FilesWritten,
                        totalPlaylists = result.TotalPlaylists,
                        playlistsSynced = result.PlaylistsSynced,
                        playlistImagesSynced = result.PlaylistImagesSynced
                    }
                });
            }

            _logger.LogInformation(
                "Automated sync completed - Time: {Time:F2}s, Games: {Synced}/{Total}, " +
                "Images: {ImagesSynced} synced ({ImagesRetried} retried, {ImagesFailed} failed)",
                result.ElapsedTime.TotalSeconds,
                result.GamesSynced,
                result.TotalGames,
                result.ImagesSynced,
                result.ImagesRetried,
                result.ImagesFailed
            );

            return Ok(new
            {
                success = true,
                message = $"Sync completed: {result.GamesSynced} games synced, {result.GamesSkipped} skipped",
                stats = new
                {
                    elapsedSeconds = result.ElapsedTime.TotalSeconds,
                    totalGames = result.TotalGames,
                    gamesSynced = result.GamesSynced,
                    gamesSkipped = result.GamesSkipped,
                    imagesSynced = result.ImagesSynced,
                    imagesRetried = result.ImagesRetried,
                    imagesFailed = result.ImagesFailed,
                    filesWritten = result.FilesWritten,
                    totalPlaylists = result.TotalPlaylists,
                    playlistsSynced = result.PlaylistsSynced,
                    playlistImagesSynced = result.PlaylistImagesSynced
                },
                failedImages = result.FailedImages.Any() ? result.FailedImages.Select(f => new
                {
                    gameName = f.GameName,
                    imageTypes = f.ImageTypes
                }).ToList() : null
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Automated sync failed with exception");
            return StatusCode(500, new { success = false, message = "Sync failed", code = "networkSyncFailed" });
        }
    }
}

public record SyncToNetworkRequest(bool FullExport);
