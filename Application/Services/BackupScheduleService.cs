using System.Globalization;
using System.Text.RegularExpressions;
using GamesDatabase.Api.Application.Services.Backup;
using GamesDatabase.Api.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using GamesDatabase.Api.Infrastructure.Persistence;
using GamesDatabase.Api.Domain.Entities;

namespace GamesDatabase.Api.Application.Services;

/// <summary>
/// Background service that checks every minute whether a scheduled backup is due
/// and executes it. Configuration is read from the BackupSchedules table at runtime,
/// so changes made through the admin panel take effect on the next minute tick.
/// </summary>
public class BackupScheduleService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BackupScheduleService> _logger;
    private readonly IConfiguration? _configuration;
    private readonly IHostEnvironment? _environment;

    public BackupScheduleService(IServiceScopeFactory scopeFactory, ILogger<BackupScheduleService> logger, IConfiguration? configuration = null, IHostEnvironment? environment = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _configuration = configuration;
        _environment = environment;
    }

    public static string ResolveDestination(BackupSchedule schedule, bool isolated, string? localRoot)
    {
        if (!isolated) return schedule.DestinationPath.Trim();
        if (string.IsNullOrWhiteSpace(localRoot) || !Path.IsPathFullyQualified(localRoot) || localRoot.StartsWith("\\\\", StringComparison.Ordinal)) throw new InvalidOperationException("Local test backups require an explicit local export root.");
        return Path.Combine(Path.GetFullPath(localRoot), "backups", schedule.UserId.ToString(CultureInfo.InvariantCulture));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("BackupScheduleService started");

        // Align to the next full minute, then tick every 60 s
        var now = DateTime.UtcNow;
        var msUntilNextMinute = (60 - now.Second) * 1000 - now.Millisecond;
        await Task.Delay(msUntilNextMinute, stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await CheckAndRunBackupsAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in BackupScheduleService tick");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task CheckAndRunBackupsAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();

        var now = DateTime.UtcNow;
        var schedules = await db.BackupSchedules
            .Where(s => s.IsEnabled)
            .ToListAsync(ct);

        foreach (var schedule in schedules)
        {
            if (schedule.BackupHour != now.Hour || schedule.BackupMinute != now.Minute)
                continue;

            // Skip if already ran within the last 2 minutes (prevents double-fire on timer drift
            // within the same minute tick, while allowing manual runs not to block auto-backups)
            if (schedule.LastRunAt.HasValue &&
                (now - schedule.LastRunAt.Value).TotalMinutes < 2)
            {
                _logger.LogDebug(
                    "Skipping scheduled backup for user {UserId}: ran {MinutesAgo:F1} min ago",
                    schedule.UserId, (now - schedule.LastRunAt.Value).TotalMinutes);
                continue;
            }

            _logger.LogInformation(
                "Running scheduled backup for user {UserId}: type={Type} dest={Dest}",
                schedule.UserId, schedule.BackupType, schedule.DestinationPath);

            await RunBackupNowAsync(schedule, db, ct);
        }
    }

    /// <summary>Public entry point so the controller can trigger an immediate manual backup.</summary>
    public async Task RunBackupNowAsync(BackupSchedule schedule, GamesDbContext db, CancellationToken ct)
    {
        await RunBackupAsync(db, schedule, DateTime.UtcNow, ct);
    }

    private async Task RunBackupAsync(GamesDbContext db, BackupSchedule schedule, DateTime now, CancellationToken ct)
    {
        // Mark as running
        schedule.LastRunAt = now;
        schedule.LastRunStatus = "running";
        schedule.LastRunMessage = null;
        await db.SaveChangesAsync(ct);

        try
        {
            // Ensure destination directory exists
            var isolated = _environment?.IsDevelopment() == true && _configuration?.GetValue<bool>("LocalDevelopment:DisableScheduledBackups") == true;
            var dest = ResolveDestination(schedule, isolated, _configuration?["ExportSettings:DefaultExportPath"]);
            if (!Directory.Exists(dest))
                Directory.CreateDirectory(dest);

            var userId = schedule.UserId;
            FullCopy copy;
            using (var scope = _scopeFactory.CreateScope())
            {
                var exporter = new FullExportBuilder(db, scope.ServiceProvider.GetRequiredService<IOptions<ExportSettings>>());
                copy = await exporter.BuildWithReportAsync(userId, changedOnly: schedule.BackupType == "partial", ct);
            }

            var date = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var prefix = string.IsNullOrWhiteSpace(schedule.FileNamePrefix) ? "" : $"{schedule.FileNamePrefix.Trim()}-";
            var suffix = string.IsNullOrWhiteSpace(schedule.FileNameSuffix) ? "" : $"-{schedule.FileNameSuffix.Trim()}";
            // The owner is part of the name: accounts may share one destination folder.
            var ending = $"-{schedule.BackupType}-u{userId}{suffix}.csv";
            var fileName = $"{prefix}{date}{ending}";
            var filePath = Path.Combine(dest, fileName);
            await AtomicFile.WriteAsync(filePath, copy.Content, ct);
            _logger.LogInformation("Backup written to {FilePath} ({Bytes} bytes)", filePath, copy.Content.Length);
            if (copy.Omitted.Count > 0) _logger.LogWarning("Backup of user {UserId} left out {Count} rows with broken references: {Rows}", userId, copy.Omitted.Count, copy.Omitted);

            // Retention removes only older files of this same series, never anything else in the folder.
            if (schedule.RetentionCount > 0)
            {
                var series = new Regex($@"^{Regex.Escape(prefix)}\d{{8}}{Regex.Escape(ending)}$", RegexOptions.CultureInvariant);
                foreach (var old in Directory.GetFiles(dest)
                    .Where(file => series.IsMatch(Path.GetFileName(file)))
                    .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                    .Skip(schedule.RetentionCount))
                {
                    try { File.Delete(old); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Could not delete old backup file {File}", old); }
                }
            }
            schedule.LastRunStatus = "success";
            schedule.LastRunMessage = copy.Omitted.Count == 0 ? $"Wrote {fileName}"
                : $"Wrote {fileName}. Left out {copy.Omitted.Count} rows with broken references: {string.Join("; ", copy.Omitted.Take(5))}{(copy.Omitted.Count > 5 ? "; …" : "")}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Backup failed for user {UserId}", schedule.UserId);
            schedule.LastRunStatus = "failed";
            schedule.LastRunMessage = ex.Message;
        }
        finally
        {
            await db.SaveChangesAsync(ct);
        }
    }
}
