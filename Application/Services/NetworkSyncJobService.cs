using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services;

/// <summary>
/// Runs network backups outside the request. A job belongs to this process: one that is active in the
/// database but unknown here was cut by a restart, is reported as interrupted and is not repeated.
/// </summary>
public sealed class NetworkSyncJobService(IServiceScopeFactory scopes, ILogger<NetworkSyncJobService> logger) : BackgroundService
{
    private const int KeptJobs = 5;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class Live
    {
        public CancellationTokenSource Cancel { get; } = new();
        public int TotalGames;
        public int ProcessedGames;
    }

    private readonly ConcurrentDictionary<Guid, Live> live = new();
    private readonly Channel<Guid> queue = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });

    /// <summary>Returns the account's active job when there is one, so a double click starts one backup.</summary>
    public async Task<NetworkSyncJobDto> QueueAsync(int userId, bool fullSync, CancellationToken token = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        if (await ActiveAsync(db, userId, token) is { } active) return Snapshot(active);

        var job = new NetworkSyncJob { UserId = userId, ActiveUserId = userId, FullSync = fullSync };
        live[job.Id] = new Live();
        db.NetworkSyncJobs.Add(job);
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateException)
        {
            live.TryRemove(job.Id, out _);
            db.ChangeTracker.Clear();
            if (await ActiveAsync(db, userId, token) is { } other) return Snapshot(other);
            throw;
        }
        var snapshot = Snapshot(job);
        queue.Writer.TryWrite(job.Id);

        var old = await db.NetworkSyncJobs.Where(item => item.UserId == userId && item.ActiveUserId == null)
            .OrderByDescending(item => item.CreatedAt).Skip(KeptJobs).Select(item => item.Id).ToListAsync(CancellationToken.None);
        if (old.Count > 0) await db.NetworkSyncJobs.Where(item => old.Contains(item.Id)).ExecuteDeleteAsync(CancellationToken.None);
        return snapshot;
    }

    public async Task<NetworkSyncJobDto?> GetCurrentAsync(int userId, CancellationToken token = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var job = await db.NetworkSyncJobs.AsNoTracking().Where(item => item.UserId == userId).OrderByDescending(item => item.CreatedAt).FirstOrDefaultAsync(token);
        return job is null ? null : Snapshot(await ReconcileAsync(db, job, token));
    }

    public async Task<NetworkSyncJobDto?> GetAsync(int userId, Guid id, CancellationToken token = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var job = await FindAsync(db, userId, id, token);
        return job is null ? null : Snapshot(await ReconcileAsync(db, job, token));
    }

    public async Task<NetworkSyncJobDto?> CancelAsync(int userId, Guid id, CancellationToken token = default)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            if (await FindAsync(db, userId, id, token) is null) return null;
            var queued = await db.NetworkSyncJobs.Where(item => item.Id == id && item.State == "queued")
                .ExecuteUpdateAsync(set => set.SetProperty(item => item.State, "cancelled")
                    .SetProperty(item => item.ActiveUserId, (int?)null).SetProperty(item => item.FinishedAt, DateTime.UtcNow), token);
            if (live.TryGetValue(id, out var running))
            {
                if (queued > 0) live.TryRemove(id, out _);
                else running.Cancel.Cancel();
            }
        }
        return await GetAsync(userId, id, token);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var id in queue.Reader.ReadAllAsync(stoppingToken))
            {
                try { await RunAsync(id, stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Network backup job {JobId} could not record its state", id);
                }
                finally { live.TryRemove(id, out _); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task RunAsync(Guid id, CancellationToken stoppingToken)
    {
        if (!live.TryGetValue(id, out var running)) return;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var claimed = await db.NetworkSyncJobs.Where(item => item.Id == id && item.State == "queued")
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.State, "running").SetProperty(item => item.StartedAt, DateTime.UtcNow), stoppingToken);
        if (claimed == 0) return;
        var job = await db.NetworkSyncJobs.AsNoTracking().SingleAsync(item => item.Id == id, stoppingToken);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, running.Cancel.Token);
        string state;
        string? error = null;
        string? report = null;
        try
        {
            // Its own scope: the backup clears its change tracker after a failed save.
            await using var work = scopes.CreateAsyncScope();
            var result = await work.ServiceProvider.GetRequiredService<INetworkSyncService>().SyncToNetworkAsync(job.UserId, job.FullSync,
                (total, processed) => { running.TotalGames = total; running.ProcessedGames = processed; }, cancel.Token);
            state = result.Success ? "completed" : "failed";
            if (!result.Success) error = result.ErrorMessage == "syncAlreadyRunning" ? "syncAlreadyRunning" : "networkSyncFailed";
            report = JsonSerializer.Serialize(Report(result), Json);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            state = stoppingToken.IsCancellationRequested ? "interrupted" : "cancelled";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Network backup job {JobId} failed", id);
            state = "failed";
            error = "networkSyncFailed";
        }

        await db.NetworkSyncJobs.Where(item => item.Id == id).ExecuteUpdateAsync(set => set
            .SetProperty(item => item.State, state).SetProperty(item => item.Error, error).SetProperty(item => item.ResultJson, report)
            .SetProperty(item => item.TotalGames, running.TotalGames).SetProperty(item => item.ProcessedGames, running.ProcessedGames)
            .SetProperty(item => item.ActiveUserId, (int?)null).SetProperty(item => item.FinishedAt, DateTime.UtcNow), CancellationToken.None);
    }

    public static NetworkSyncReport Report(NetworkSyncResult result) => new(
        new(result.ElapsedTime.TotalSeconds, result.TotalGames, result.GamesSynced, result.GamesSkipped, result.ImagesSynced,
            result.ImagesRetried, result.ImagesFailed, result.FilesWritten, result.TotalPlaylists, result.PlaylistsSynced, result.PlaylistImagesSynced),
        result.FailedImages.Select(image => new NetworkSyncFailedImage(image.GameName, image.ImageTypes, image.Kind, image.Id, image.Reason)).ToList(), result.OmittedRows);

    private static Task<NetworkSyncJob?> FindAsync(GamesDbContext db, int userId, Guid id, CancellationToken token) =>
        db.NetworkSyncJobs.AsNoTracking().FirstOrDefaultAsync(item => item.Id == id && item.UserId == userId, token);

    private async Task<NetworkSyncJob?> ActiveAsync(GamesDbContext db, int userId, CancellationToken token)
    {
        var job = await db.NetworkSyncJobs.AsNoTracking().FirstOrDefaultAsync(item => item.ActiveUserId == userId, token);
        if (job is not null) job = await ReconcileAsync(db, job, token);
        return job?.ActiveUserId is null ? null : job;
    }

    private async Task<NetworkSyncJob> ReconcileAsync(GamesDbContext db, NetworkSyncJob job, CancellationToken token)
    {
        if (job.ActiveUserId is null || live.ContainsKey(job.Id)) return job;
        // Guarded by ActiveUserId: a job that has just finished keeps its real outcome.
        await db.NetworkSyncJobs.Where(item => item.Id == job.Id && item.ActiveUserId != null).ExecuteUpdateAsync(set => set
            .SetProperty(item => item.State, "interrupted").SetProperty(item => item.Error, "syncInterrupted")
            .SetProperty(item => item.ActiveUserId, (int?)null).SetProperty(item => item.FinishedAt, DateTime.UtcNow), token);
        return await db.NetworkSyncJobs.AsNoTracking().SingleAsync(item => item.Id == job.Id, token);
    }

    // SQLite gives dates back without a zone; without it a browser would read them as local time.
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    private static DateTime? Utc(DateTime? value) => value is { } date ? Utc(date) : null;

    private NetworkSyncJobDto Snapshot(NetworkSyncJob job)
    {
        var active = job.ActiveUserId is not null && live.TryGetValue(job.Id, out var found) ? found : null;
        return new(job.Id, job.FullSync, job.State, active?.Cancel.IsCancellationRequested ?? false, Utc(job.CreatedAt), Utc(job.StartedAt), Utc(job.FinishedAt),
            active?.TotalGames ?? job.TotalGames, active?.ProcessedGames ?? job.ProcessedGames, job.Error,
            job.ResultJson is null ? null : JsonSerializer.Deserialize<NetworkSyncReport>(job.ResultJson, Json));
    }
}