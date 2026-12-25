using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services;

public sealed partial class SteamWishlistAnalysisJobService
{
    /// <summary>The next games whose key price has not been asked for in this job.</summary>
    private int[] NextKeyPriceBatch(string country, List<Entry> items) => keyPrices.Supports(country)
        ? items.Where(item => !item.KeyPricesAsked && Pending(item)).Take(GgDealsKeyPrices.BatchSize).Select(item => item.AppId).ToArray()
        : [];

    private async Task ReadKeyPricesAsync(Guid jobId, string country, int[] appIds, string workerId, CancellationToken token)
    {
        var found = await keyPrices.ReadAsync(appIds, country, token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        db.ChangeTracker.Clear();
        var job = await db.SteamWishlistAnalysisJobs.SingleOrDefaultAsync(value => value.Id == jobId && value.LeaseOwner == workerId, token);
        if (job is null) return;
        var items = Entries(job);
        foreach (var item in items)
        {
            // Without an answer the job goes on with the other sources instead of asking again for every batch.
            if (found is null) item.KeyPricesAsked = true;
            else if (found.TryGetValue(item.AppId, out var prices)) (item.KeyPricesAsked, item.KeyPrices) = (true, prices);
        }
        Store(job, items);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }
}
