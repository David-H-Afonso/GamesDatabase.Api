using GamesDatabase.Api.Contracts.Steam;
using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services;

public sealed partial class SteamWishlistAnalysisJobService
{
    private sealed record BrowserLease(Guid Id, string Provider, bool Probe, DateTime Until);
    /// <summary>After this many failures in a row the provider is down or refusing: the rest is skipped, not retried for hours.</summary>
    private const int MaxBrowserFailures = 3;
    /// <summary>AllKeyShop limits by number of requests, so the extension asks for these titles together with the claimed one.</summary>
    private const int UpcomingTitles = 19;
    private static bool BrowserPending(SteamWishlistBrowserObservation source) => source.Status == "pending";

    public async Task<SteamWishlistBrowserTask?> ClaimBrowserAsync(int userId, Guid jobId, CancellationToken token, string? lane = null)
    {
        if (lane is not (null or "akp")) return null;
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var job = await db.SteamWishlistAnalysisJobs.SingleOrDefaultAsync(value =>
            value.Id == jobId && value.ActiveUserId == userId && (lane != null || value.State == "waitingBrowser") && !value.CancelRequested, token);
        if (job is null) return null;

        var items = Entries(job);
        if (items.Any(item => item.BrowserLease?.Until > Now)) return null;
        if (items.Any(item => item.BrowserLeases?.Values.Any(lease => lease.Until > Now &&
            (lane is null || lease.Provider == lane)) == true)) return null;
        var batch = items[0];
        batch.Probed ??= [];
        foreach (var item in items) item.BrowserLease = null;
        var providers = new[] { "akp" };
        foreach (var provider in providers)
        {
            var item = items.FirstOrDefault(entry => entry.Sources?.TryGetValue(provider, out var source) == true &&
                BrowserPending(source));
            if (item is null) continue;
            if (item.Sources![provider].CheckedAt?.AddSeconds(10) > Now ||
                items.Any(entry => entry.Sources?.TryGetValue(provider, out var source) == true &&
                    source is { Reason: not "dlc" } &&
                    source.CheckedAt?.AddSeconds(1) > Now)) continue;
            var lease = new BrowserLease(Guid.NewGuid(), provider, lane is null && !batch.Probed.Contains(provider), Now.AddMinutes(2));
            if (lane is null) item.BrowserLease = lease;
            else (item.BrowserLeases ??= new())[provider] = lease;
            Store(job, items, releaseLease: false);
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return new(lease.Id, provider, item.AppId, item.Name, job.Country, lease.Probe,
                null, item.IsDlc,
                provider == "akp" && !lease.Probe
                    ? items.Where(entry => entry != item && entry.Sources?.TryGetValue(provider, out var source) == true && BrowserPending(source))
                        .Select(entry => entry.Name).Take(UpcomingTitles).ToList()
                    : null);
        }
        return null;
    }

    public async Task<bool> ReportBrowserAsync(int userId, Guid jobId, SteamWishlistBrowserReport report, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var job = await db.SteamWishlistAnalysisJobs.SingleOrDefaultAsync(value =>
            value.Id == jobId && value.ActiveUserId == userId && !value.CancelRequested, token);
        if (job is null) return false;
        var items = Entries(job);
        var item = items.FirstOrDefault(entry => entry.BrowserLease?.Id == report.Lease ||
            entry.BrowserLeases?.Values.Any(lease => lease.Id == report.Lease) == true);
        if (item is null) return false;
        var legacy = item.BrowserLease?.Id == report.Lease;
        var lease = legacy ? item.BrowserLease : item.BrowserLeases?.Values.First(value => value.Id == report.Lease);
        if (lease is null || lease.Until <= Now || report.Result is not { } result ||
            !ValidBrowserResult(lease, result)) return false;
        if (legacy) item.BrowserLease = null;
        else item.BrowserLeases!.Remove(lease.Provider);
        result.CheckedAt = Now;
        // Only modules fill these in, and unknown fields from a browser are never stored.
        result.Extra = null;
        result.BadgeId = result.Size = result.CoverUrl = null;
        result.Tags = null;
        result.Links = null;
        result.AlreadyAvailable = false;
        var provider = lease.Provider;
        if (provider != "akp") return false;
        if (lease.Probe)
        {
            items[0].Probed!.Add(provider);
        }
        var refused = result.Status == "blocked" || result is { Status: "unavailable", Reason: "unreachable" };
        var failures = 0;
        if (!lease.Probe)
        {
            var streaks = items[0].Failures ??= new();
            failures = streaks[provider] = refused ? streaks.GetValueOrDefault(provider) + 1 : 0;
        }
        if (lease.Probe && result.Status is ("blocked" or "unavailable") || failures >= MaxBrowserFailures)
        {
            foreach (var entry in items.Where(entry => entry.Sources?.TryGetValue(provider, out var pending) == true && BrowserPending(pending)))
            {
                var skipped = entry.Sources![provider];
                skipped.Status = "skipped";
                skipped.Reason = result.Reason ?? result.Status;
                skipped.CheckedAt = Now;
            }
        }
        else if (!lease.Probe)
        {
            if (provider == "akp" && DifferentRelease(item, result)) result = RejectDifferentRelease(result);
            result.Attempts = item.Sources![provider].Attempts + 1;
            if (result.Status is ("unavailable" or "blocked") && result.Attempts < 2) result.Status = "pending";
            result.Previous = result.Status == "ok" ? null : item.Sources[provider].Previous;
            item.Sources[provider] = result;
        }
        Store(job, items, releaseLease: false);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        logger.LogInformation(
            "Wishlist analysis {JobId} AppID {AppId} market {Country} provider {Provider}: {Status}, reason {Reason}, probe {Probe}, attempt {Attempt}",
            jobId, item.AppId, job.Country, provider, result.Status, result.Reason, lease.Probe, result.Attempts);
        return true;
    }

    private static bool ValidBrowserResult(BrowserLease lease, SteamWishlistBrowserObservation value)
    {
        if (lease.Provider != "akp" || value.Previous is not null || value.CorrectionSource is not null ||
            value.Extra is { Count: > 0 } || value.BadgeId is not null || value.Size is not null ||
            value.CoverUrl is not null || value.Tags is not null || value.AlreadyAvailable) return false;
        if (value.ReleaseYear is < 1900 or > 2099 || value.ReleaseYear is not null && lease.Provider != "akp") return false;
        if (value.UnverifiedGift is { } gift && (lease.Probe || lease.Provider != "akp" || value.SourceUrl is null ||
            value.Status is not ("ok" or "unknown") || value.Status == "unknown" && value.Reason != "ambiguousOffer" ||
            gift.FinalMinor is <= 0 or > 10000000 || gift.Currency is not ("EUR" or "USD" or "GBP") ||
            string.IsNullOrWhiteSpace(gift.Merchant) || gift.Merchant.Length > 120 ||
            value.FinalMinor is { } verified && (gift.FinalMinor >= verified || gift.Currency != value.Currency))) return false;
        if (value.Reason is not (null or "blocked" or "unreachable" or "timeout" or "markup" or "noExactMatch" or "ambiguousOffer" or "differentRelease"))
            return false;
        if (value.Status is not ("ok" or "blocked" or "unavailable" or "unknown") ||
            (lease.Probe && value.Status == "unknown")) return false;
        if (value.SourceUrl is { } url && (url.Length > 500 || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0
            || uri.Host != "www.allkeyshop.com")) return false;
        if (new[] { value.Edition, value.Region, value.Merchant }.Any(text => text?.Length > 120)) return false;
        if (lease.Probe || value.Status != "ok")
            return value.FinalMinor is null && value.Currency is null;
        if (value.SourceUrl is null) return false;
        return value.FinalMinor is > 0 and <= 10000000 && value.Currency is "EUR" or "USD" or "GBP";
    }

    private static bool DifferentRelease(Entry item, SteamWishlistBrowserObservation offer) =>
        item.IsComingSoon == true && item.SteamReleaseYear is int expected &&
        offer.ReleaseYear is int found && found < expected;

    private static SteamWishlistBrowserObservation RejectDifferentRelease(SteamWishlistBrowserObservation offer) => new()
    {
        Status = "unknown",
        Reason = "differentRelease",
        CheckedAt = offer.CheckedAt,
        Attempts = offer.Attempts,
        ReleaseYear = offer.ReleaseYear
    };
}
