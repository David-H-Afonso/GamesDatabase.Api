namespace GamesDatabase.Api.Application.Services;

public sealed class SteamWishlistAnalysisSignal : IDisposable
{
    private readonly SemaphoreSlim ready = new(0, 1);
    public void Wake() { try { ready.Release(); } catch (SemaphoreFullException) { } }
    public Task<bool> WaitAsync(CancellationToken token) => ready.WaitAsync(TimeSpan.FromSeconds(1), token);
    public void Dispose() => ready.Dispose();
}

public sealed class SteamWishlistAnalysisWorker(
    IServiceScopeFactory scopes,
    SteamWishlistAnalysisSignal signal,
    ILogger<SteamWishlistAnalysisWorker> logger) : BackgroundService
{
    private readonly string workerId = Guid.NewGuid().ToString("N");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var jobs = scope.ServiceProvider.GetRequiredService<GamesDatabase.Api.Application.Interfaces.ISteamWishlistAnalysisJobService>();
                if (await jobs.ProcessNextAsync(workerId, stoppingToken))
                    // As long as the Steam turn: coming back earlier finds it taken and costs another second.
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                else
                    await signal.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                logger.LogWarning("Wishlist analysis worker paused after {FailureType}; only persisted requested work will resume", error.GetType().Name);
                await signal.WaitAsync(stoppingToken);
            }
        }
    }
}
