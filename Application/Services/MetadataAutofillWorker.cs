using System.Threading.RateLimiting;
using GamesDatabase.Api.Application.Interfaces;

namespace GamesDatabase.Api.Application.Services;

public sealed class MetadataAutofillSignal : IDisposable
{
    private readonly SemaphoreSlim ready = new(0, 1);
    public void Wake() { try { ready.Release(); } catch (SemaphoreFullException) { } }
    public Task<bool> WaitAsync(CancellationToken token) => ready.WaitAsync(TimeSpan.FromSeconds(15), token);
    public void Dispose() => ready.Dispose();
}

/// <summary>
/// Resumes only persisted user-requested work; never discovers/schedules library work.
/// Games are still saved one at a time and in order. While one waits its turn, the public sources of
/// the next ones are read into the shared caches, so the queue is not a chain of network waits.
/// </summary>
public sealed class MetadataAutofillWorker(IServiceScopeFactory scopes, MetadataAutofillSignal signal, ILogger<MetadataAutofillWorker> logger) : BackgroundService
{
    private const int Ahead = 3;
    // Steam answers about 200 app details every five minutes. A normal batch runs at full speed; a long one settles below that.
    private readonly TokenBucketRateLimiter pace = new(new()
    {
        TokenLimit = 40,
        TokensPerPeriod = 1,
        ReplenishmentPeriod = TimeSpan.FromMilliseconds(1750),
        QueueLimit = Ahead,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    });
    private readonly string workerId = Guid.NewGuid().ToString("N");
    private readonly Dictionary<(Guid Job, int Game, int Attempt), Task> reading = [];
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<IMetadataAutofillJobService>();
                var upcoming = await service.UpcomingAsync(Ahead, stoppingToken);
                // A batch saved right after this check has already woken the signal, so it also starts by reading ahead.
                if (upcoming is null) { await signal.WaitAsync(stoppingToken); continue; }
                await ReadAheadAsync(upcoming, stoppingToken);
                if (await service.ProcessNextAsync(workerId, stoppingToken)) await Task.Delay(TimeSpan.FromMilliseconds(100), stoppingToken);
                else await signal.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                logger.LogWarning("Metadata worker paused after {FailureType}; only durable requested work will resume", error.GetType().Name);
                await signal.WaitAsync(stoppingToken);
            }
        }
        await Task.WhenAll(reading.Values);
    }

    public override void Dispose()
    {
        pace.Dispose();
        base.Dispose();
    }

    /// <summary>Waits only for the game whose turn it is; the others keep reading while it is saved.</summary>
    private async Task ReadAheadAsync(List<MetadataAutofillUpcoming> upcoming, CancellationToken token)
    {
        var wanted = upcoming.ToDictionary(item => (item.JobId, item.GameId, item.Attempts));
        foreach (var key in reading.Where(entry => entry.Value.IsCompleted && !wanted.ContainsKey(entry.Key)).Select(entry => entry.Key).ToList()) reading.Remove(key);
        foreach (var (key, item) in wanted)
            if (reading.Count < Ahead && !reading.ContainsKey(key)) reading[key] = ReadAsync(item, token);
        if (upcoming.Count > 0 && reading.TryGetValue((upcoming[0].JobId, upcoming[0].GameId, upcoming[0].Attempts), out var turn)) await turn;
    }

    private async Task ReadAsync(MetadataAutofillUpcoming item, CancellationToken token)
    {
        try
        {
            using var turn = await pace.AcquireAsync(1, token);
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IGameMetadataService>().PreviewAsync(item.GameId, item.UserId, item.Request, token);
        }
        catch (Exception error)
        {
            // Only a head start: the turn of this game repeats the lookup and records any failure.
            logger.LogDebug("Metadata read-ahead skipped ({FailureType})", error.GetType().Name);
        }
    }
}
