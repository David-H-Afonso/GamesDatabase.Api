using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Contracts.Steam;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using GamesDatabase.Api.Application.Services.Steam;
using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services;

/// <summary>Durable, owner-scoped Steam price work; one globally throttled Store request per item.</summary>
public sealed partial class SteamWishlistAnalysisJobService(
    GamesDbContext db,
    ISteamStoreService store,
    TimeProvider clock,
    SteamWishlistAnalysisSignal signal,
    ArchivedCatalogWishlistCatalog archivedCatalogCatalog,
    GgDealsKeyPrices keyPrices,
    ILogger<SteamWishlistAnalysisJobService> logger) : ISteamWishlistAnalysisJobService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex CountryCode = new("^[A-Z]{2}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private sealed class Entry : SteamWishlistAnalysisItemDto
    {
        public BrowserLease? BrowserLease { get; set; }
        public Dictionary<string, BrowserLease>? BrowserLeases { get; set; }
        public HashSet<string>? Probed { get; set; }
        public bool WaitForArchivedCatalogCatalog { get; set; }
        public string? ArchivedCatalogBrowserBlockedReason { get; set; }
        /// <summary>One game checked on request: its archive is looked up in the browser even when the daily catalog lacks it.</summary>
        public bool RecheckInBrowser { get; set; }
        public bool KeyPricesAsked { get; set; }
        /// <summary>Failures in a row per provider, kept on the first entry of the job.</summary>
        public Dictionary<string, int>? Failures { get; set; }
    }
    private static List<Entry> Entries(SteamWishlistAnalysisJob job) =>
        JsonSerializer.Deserialize<List<Entry>>(job.ItemsJson, Json) ?? [];
    private static bool Pending(Entry entry) => entry.Status is "pending" or "waiting" or "working";
    public async Task<List<SteamWishlistAnalysisItemDto>> GetObservationsAsync(int userId, string country, CancellationToken token)
    {
        var saved = await db.SteamWishlistAnalysisJobs.AsNoTracking()
            .Where(job => job.UserId == userId && job.Country == country && job.State != "manual")
            .OrderByDescending(job => job.CreatedAt).ThenByDescending(job => job.Id)
            .Select(job => job.ItemsJson).Take(100).ToListAsync(token);
        var results = new Dictionary<int, SteamWishlistAnalysisItemDto>();
        foreach (var json in saved)
        {
            foreach (var item in JsonSerializer.Deserialize<List<Entry>>(json, Json) ?? [])
            {
                if (!results.TryGetValue(item.AppId, out var output))
                    results[item.AppId] = output = new() { AppId = item.AppId, Name = item.Name, Sources = new() };
                output.IsDlc ??= item.IsDlc;
                output.OnlineHeavy ??= item.OnlineHeavy;
                output.KeyPrices ??= item.KeyPrices;
                foreach (var (provider, source) in item.Sources ?? [])
                {
                    if (source.Status is "pending" or "cancelled") continue;
                    if (!output.Sources!.TryAdd(provider, source) && output.Sources[provider] is
                        { Status: "blocked" or "unavailable", Previous: null } latest &&
                        source is { Status: "ok", CheckedAt: { } priorAt } &&
                        latest.CheckedAt is { } latestAt && priorAt <= latestAt)
                        latest.Previous = source;
                }
            }
        }
        await Task.WhenAll(results.Values.Where(item => item.IsDlc != true && item.Sources?.ContainsKey("archivedcatalog") == true)
            .Select(async item =>
            {
                var source = item.Sources!["archivedcatalog"];
                var verified = source.Status == "ok" ? source : source.Previous;
                if (verified?.SourceUrl is null) return;
                var (catalog, _) = await archivedCatalogCatalog.FindAsync(item.Name, token, releaseYear: item.SteamReleaseYear);
                if (catalog?.SourceUrl == verified.SourceUrl &&
                    EquivalentVariant(verified.Variant, catalog.Variant))
                {
                    verified.ArchiveDetails = catalog.ArchiveDetails;
                    verified.CatalogSource ??= catalog.CatalogSource;
                }
            }));
        foreach (var item in await ReadManualObservationsAsync(userId, country, token))
        {
            if (!results.TryGetValue(item.AppId, out var output))
                results[item.AppId] = output = new() { AppId = item.AppId, Name = item.Name, Sources = new() };
            foreach (var (provider, source) in item.Sources ?? []) output.Sources![provider] = source;
        }
        return results.Values.ToList();
    }

    private async Task<List<Entry>> ReadManualObservationsAsync(int userId, string country, CancellationToken token, int? appId = null)
    {
        var jobs = db.SteamWishlistAnalysisJobs.AsNoTracking()
            .Where(job => job.UserId == userId && job.Country == country && job.State == "manual");
        if (appId is int id)
        {
            var prefix = $"manual:{id}:";
            jobs = jobs.Where(job => job.RequestHash.StartsWith(prefix));
        }
        var records = await jobs.Select(job => job.ItemsJson).ToListAsync(token);
        return records.SelectMany(json => JsonSerializer.Deserialize<List<Entry>>(json, Json) ?? []).ToList();
    }
    private static DateTime Utc(DateTime date) => DateTime.SpecifyKind(date, DateTimeKind.Utc);

    private static SteamWishlistAnalysisJobDto Snapshot(SteamWishlistAnalysisJob job)
    {
        var items = Entries(job);
        return new()
        {
            Id = job.Id,
            Country = job.Country,
            State = job.State,
            CancelRequested = job.CancelRequested,
            Total = items.Count,
            Processed = items.Count(item => !Pending(item) && item.Status != "cancelled"),
            Succeeded = items.Count(item => item.Status == "ok"),
            Unknown = items.Count(item => item.Status == "unknown"),
            Failed = items.Count(item => item.Status == "failed"),
            CurrentAppId = items.FirstOrDefault(item => item.Status == "working")?.AppId,
            CreatedAt = Utc(job.CreatedAt),
            UpdatedAt = Utc(job.UpdatedAt),
            FinishedAt = job.FinishedAt.HasValue ? Utc(job.FinishedAt.Value) : null,
            Items = items.Select(item => new SteamWishlistAnalysisItemDto
            {
                AppId = item.AppId,
                Name = item.Name,
                Status = item.Status,
                Attempts = item.Attempts,
                ErrorCode = item.ErrorCode,
                IsDlc = item.IsDlc,
                OnlineHeavy = item.OnlineHeavy,
                Sources = item.Sources,
                KeyPrices = item.KeyPrices
            }).ToList()
        };
    }

    private void Store(SteamWishlistAnalysisJob job, List<Entry> items, bool releaseLease = true)
    {
        if (job.CancelRequested)
        {
            // With every game read, only the browser checks are given up: the analysis did finish.
            var unread = items.Any(Pending);
            foreach (var item in items.Where(Pending)) item.Status = "cancelled";
            foreach (var source in items.SelectMany(item => item.Sources?.Values.AsEnumerable() ?? []).Where(BrowserPending))
                source.Status = "cancelled";
            job.State = unread ? "cancelled" : "completedPartial";
        }
        else if (!items.Any(Pending))
        {
            job.State = items.Any(item => item.Sources?.Values.Any(BrowserPending) == true)
                ? "waitingBrowser"
                : items.Any(item => item.Sources is not null &&
                    (item.Status != "ok" || item.Sources.Values.Any(source => source.Status != "ok")))
                    ? "completedPartial" : "completed";
        }
        else if (job.NextAttemptAt > Now)
        {
            job.State = "waiting";
        }
        else if (!releaseLease && job.LeaseUntil > Now && items.Any(item => item.Status == "working"))
        {
            job.State = "running";
        }
        else
        {
            job.State = "queued";
        }

        if (job.State is "cancelled" or "completed" or "completedPartial")
        {
            job.ActiveUserId = null;
            job.FinishedAt = Now;
            job.NextAttemptAt = null;
            releaseLease = true;
        }
        job.ItemsJson = JsonSerializer.Serialize(items, Json);
        job.UpdatedAt = Now;
        job.Revision++;
        if (releaseLease)
        {
            job.LeaseOwner = null;
            job.LeaseUntil = null;
        }
    }

    public async Task<(SteamWishlistAnalysisJobDto? Job, string? Error)> StartAsync(
        int userId, SteamWishlistAnalysisStartRequest request, CancellationToken token = default)
    {
        var country = request.Country?.Trim().ToUpperInvariant() ?? string.Empty;
        if (request.ClientRequestId == Guid.Empty || !CountryCode.IsMatch(country) || request.AppId is <= 0 ||
            request.AppIds is { } ids && (request.AppId.HasValue || ids.Length is 0 or > 2000 || ids.Any(id => id <= 0)))
            return (null, "invalidWishlistAnalysisRequest");

        var appIds = request.AppIds?.Distinct().Order().ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(appIds is not null
            ? JsonSerializer.SerializeToUtf8Bytes(new { country, request.BrowserSources, appIds }, Json)
            : request.AppId.HasValue
            ? JsonSerializer.SerializeToUtf8Bytes(new { country, request.BrowserSources, request.AppId }, Json)
            : request.BrowserSources
            ? JsonSerializer.SerializeToUtf8Bytes(new { country, request.BrowserSources }, Json)
            : JsonSerializer.SerializeToUtf8Bytes(new { country }, Json)));
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var replay = await db.SteamWishlistAnalysisJobs.SingleOrDefaultAsync(
            job => job.UserId == userId && job.ClientRequestId == request.ClientRequestId, token);
        if (replay is not null)
            return replay.RequestHash == hash ? (Snapshot(replay), null) : (null, "wishlistAnalysisRequestChanged");
        if (await db.SteamWishlistAnalysisJobs.AnyAsync(job => job.ActiveUserId == userId, token))
            return (null, "wishlistAnalysisAlreadyActive");
        if (await db.SteamWishlistAnalysisJobs.CountAsync(job => job.ActiveUserId != null, token) >= 8)
            return (null, "wishlistAnalysisQueueFull");

        var wishlist = await db.SteamWishlistItems.AsNoTracking()
            .Where(item => item.UserId == userId && item.RemovedAt == null &&
                (item.OwnedAt == null || request.AppId.HasValue || appIds != null) &&
                (!request.AppId.HasValue || item.SteamAppId == request.AppId) &&
                (appIds == null || appIds.Contains(item.SteamAppId)))
            .OrderBy(item => item.Position).ThenBy(item => item.SteamAppId)
            .Select(item => new { item.SteamAppId, item.Name })
            .Take(2001)
            .ToListAsync(token);
        if (appIds is not null && wishlist.Count != appIds.Length) return (null, "invalidWishlistAnalysisRequest");
        if (wishlist.Count == 0) return (null, "wishlistEmpty");
        if (wishlist.Count > 2000) return (null, "wishlistTooLarge");

        var now = Now;
        var items = wishlist.Select(item => new Entry
        {
            AppId = item.SteamAppId,
            Name = item.Name,
            Status = "pending",
            // The existing one-game refresh is an explicit DealForge recheck.
            WaitForArchivedCatalogCatalog = request.BrowserSources && archivedCatalogCatalog.Enabled,
            RecheckInBrowser = request.AppId.HasValue,
            Sources = request.BrowserSources ? new() { ["akp"] = new(), ["archivedcatalog"] = new() } : null
        }).ToList();
        if (request.BrowserSources)
        {
            var previous = (await GetObservationsAsync(userId, country, token)).ToDictionary(item => item.AppId);
            foreach (var item in items)
            {
                if (!previous.TryGetValue(item.AppId, out var saved)) continue;
                item.IsDlc = saved.IsDlc;
                item.OnlineHeavy = saved.OnlineHeavy;
                foreach (var (provider, source) in saved.Sources!)
                {
                    if (!item.Sources!.TryGetValue(provider, out var pending)) continue;
                    if (source.Status == "ok") source.Previous = null;
                    pending.Previous = source.Status == "ok" ? source : source.Previous;
                }
                if (!item.WaitForArchivedCatalogCatalog) SkipDlcArchivedCatalog(item);
            }
        }
        var job = new SteamWishlistAnalysisJob
        {
            UserId = userId,
            ActiveUserId = userId,
            ClientRequestId = request.ClientRequestId,
            RequestHash = hash,
            Country = country,
            State = "queued",
            ItemsJson = JsonSerializer.Serialize(items, Json),
            CreatedAt = now,
            UpdatedAt = now
        };
        db.SteamWishlistAnalysisJobs.Add(job);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        signal.Wake();
        logger.LogInformation("Wishlist price analysis {JobId} explicitly queued for user {UserId}: {Count} frozen AppIDs, country {Country}",
            job.Id, userId, items.Count, country);
        return (Snapshot(job), null);
    }

    public async Task<SteamWishlistAnalysisJobDto?> GetCurrentAsync(int userId, CancellationToken token = default)
    {
        var job = await db.SteamWishlistAnalysisJobs.AsNoTracking()
            .Where(job => job.UserId == userId && job.State != "manual")
            .OrderByDescending(job => job.ActiveUserId != null)
            .ThenByDescending(job => job.CreatedAt)
            .FirstOrDefaultAsync(token);
        return job is null ? null : Snapshot(job);
    }

    public async Task<SteamWishlistAnalysisJobDto?> GetAsync(int userId, Guid jobId, CancellationToken token = default)
    {
        var job = await db.SteamWishlistAnalysisJobs.AsNoTracking()
            .SingleOrDefaultAsync(job => job.UserId == userId && job.Id == jobId, token);
        return job is null ? null : Snapshot(job);
    }

    public async Task<SteamWishlistAnalysisJobDto?> CancelAsync(int userId, Guid jobId, CancellationToken token = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var job = await db.SteamWishlistAnalysisJobs.SingleOrDefaultAsync(
            value => value.UserId == userId && value.Id == jobId, token);
        if (job is null) return null;
        if (job.ActiveUserId.HasValue)
        {
            job.CancelRequested = true;
            var items = Entries(job);
            if (job.LeaseOwner is null || job.LeaseUntil <= Now)
                Store(job, items);
            else
            {
                job.State = "cancelling";
                job.UpdatedAt = Now;
                job.Revision++;
            }
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            signal.Wake();
        }
        return Snapshot(job);
    }

    public async Task<bool> ProcessNextAsync(string workerId, CancellationToken token = default)
    {
        var now = Now;
        var candidate = await db.SteamWishlistAnalysisJobs.AsNoTracking()
            .Where(job => job.ActiveUserId != null &&
                (job.State != "waitingBrowser" || job.CancelRequested) &&
                (job.NextAttemptAt == null || job.NextAttemptAt <= now || job.CancelRequested) &&
                (job.LeaseOwner == null || job.LeaseUntil <= now))
            .OrderBy(job => job.UpdatedAt).ThenBy(job => job.CreatedAt)
            .FirstOrDefaultAsync(token);
        if (candidate is null) return false;

        var claimed = await db.SteamWishlistAnalysisJobs
            .Where(job => job.Id == candidate.Id && job.Revision == candidate.Revision &&
                (job.LeaseOwner == null || job.LeaseUntil <= now))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(job => job.LeaseOwner, workerId)
                .SetProperty(job => job.LeaseUntil, now.AddMinutes(2))
                .SetProperty(job => job.Revision, job => job.Revision + 1), token);
        if (claimed == 0) return true;

        SteamWishlistAnalysisJob job;
        List<Entry> items;
        Entry? item;
        int[] keyPriceBatch;
        await using (var transaction = await db.Database.BeginTransactionAsync(token))
        {
            db.ChangeTracker.Clear();
            job = await db.SteamWishlistAnalysisJobs.SingleAsync(value => value.Id == candidate.Id, token);
            items = Entries(job);
            item = items.FirstOrDefault(Pending);
            if (job.CancelRequested || item is null)
            {
                Store(job, items);
                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
                return true;
            }

            keyPriceBatch = NextKeyPriceBatch(job.Country, items);
            if (keyPriceBatch.Length == 0)
            {
                // Persist the in-flight item before making the external request. Expired leases resume this item.
                item.Status = "working";
                item.Attempts++;
                job.State = "running";
                job.NextAttemptAt = null;
                job.ItemsJson = JsonSerializer.Serialize(items, Json);
                job.UpdatedAt = Now;
                job.Revision++;
                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
            }
        }
        if (keyPriceBatch.Length > 0)
        {
            await ReadKeyPricesAsync(candidate.Id, candidate.Country, keyPriceBatch, workerId, token);
            return true;
        }

        // A DB-backed gate coordinates multiple worker instances and survives restarts.
        var gateClaimed = await db.SteamWishlistAnalysisGates
            .Where(value => value.Id == 1 && value.NextAllowedAt <= Now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.NextAllowedAt, Now.AddSeconds(1)), token);
        if (gateClaimed == 0)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            db.ChangeTracker.Clear();
            var nextAllowedAt = await db.SteamWishlistAnalysisGates.AsNoTracking()
                .Where(value => value.Id == 1).Select(value => value.NextAllowedAt).SingleAsync(token);
            job = await db.SteamWishlistAnalysisJobs.SingleAsync(value => value.Id == candidate.Id, token);
            items = Entries(job);
            item = items.Single(value => value.AppId == item!.AppId);
            item.Status = "pending";
            item.Attempts--;
            job.NextAttemptAt = nextAllowedAt;
            Store(job, items);
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return true;
        }

        try
        {
            var app = await store.GetAppDetailsForCountryAsync(item.AppId, job.Country, token);
            if (app is null)
            {
                await RecordFailure(job.Id, item.AppId, workerId, "steamUnavailable", retry: item.Attempts < 3, token);
                return true;
            }

            var price = app.PriceOverview;
            var isKnownPrice = app.IsFree || price?.Final is >= 0 && !string.IsNullOrWhiteSpace(price.Currency);
            var localArchivedCatalog = item.WaitForArchivedCatalogCatalog &&
                string.Equals(app.Type, "game", StringComparison.OrdinalIgnoreCase) &&
                app.ReleaseDate is not null && !string.IsNullOrWhiteSpace(app.Name)
                ? await archivedCatalogCatalog.FindAsync(app.Name, token, releaseYear: ReleaseYear(app.ReleaseDate.Date))
                : (Observation: (SteamWishlistBrowserObservation?)null, Coverage: (string?)null);
            // A match for a game that is not out yet is an older one with the same name; only its absence counts.
            if (localArchivedCatalog.Observation is not null && app.ReleaseDate?.ComingSoon != false)
                localArchivedCatalog = (null, null);
            var snapshot = new SteamWishlistPriceSnapshot
            {
                UserId = job.UserId,
                SteamAppId = item.AppId,
                Provider = "steam",
                Country = job.Country,
                Status = isKnownPrice ? "ok" : "unknown",
                FinalMinor = app.IsFree ? 0 : price?.Final,
                InitialMinor = app.IsFree ? 0 : price?.Initial,
                Currency = price?.Currency,
                DiscountPercent = price?.DiscountPercent,
                IsFree = app.IsFree,
                SourceUrl = $"https://store.steampowered.com/app/{item.AppId}/",
                CheckedAt = Now
            };

            await using var transaction = await db.Database.BeginTransactionAsync(token);
            db.ChangeTracker.Clear();
            job = await db.SteamWishlistAnalysisJobs.SingleAsync(value => value.Id == candidate.Id && value.LeaseOwner == workerId, token);
            items = Entries(job);
            item = items.Single(value => value.AppId == item!.AppId);
            if (job.CancelRequested)
            {
                Store(job, items);
                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
                return true;
            }
            db.SteamWishlistPriceSnapshots.Add(snapshot);
            if (app.Type is not null) item.IsDlc = app.Type.Equals("dlc", StringComparison.OrdinalIgnoreCase);
            item.OnlineHeavy = app.Categories?.Any(category => category.Id is 36 or 38 or 44 or 49 or 9) ?? item.OnlineHeavy;
            if (app.ReleaseDate is { } release)
            {
                item.IsComingSoon = release.ComingSoon;
                item.SteamReleaseYear = ReleaseYear(release.Date) ?? item.SteamReleaseYear;
            }
            if (item.Sources?.TryGetValue("akp", out var key) == true && DifferentRelease(item, key))
                item.Sources["akp"] = RejectDifferentRelease(key);
            SkipDlcArchivedCatalog(item);
            if (item.WaitForArchivedCatalogCatalog && item.Sources?["archivedcatalog"] is { Status: "pending" } archivedCatalog)
            {
                var previous = archivedCatalog.Previous;
                var local = localArchivedCatalog.Observation;
                // A verified browser result or explicit correction wins if the daily data disagrees.
                if (local is not null && (previous is null || previous.CorrectionSource is null &&
                    (previous.CatalogSource == local.CatalogSource ||
                     previous.SourceUrl == local.SourceUrl && EquivalentVariant(previous.Variant, local.Variant))))
                    item.Sources["archivedcatalog"] = local;
                // The daily catalog lists every archive, so opening the site for a missing one only adds minutes.
                else if (localArchivedCatalog.Coverage is not null && previous is null && !item.RecheckInBrowser)
                    item.Sources["archivedcatalog"] = new()
                    {
                        Status = "unknown",
                        // A possible match is left for the user: it must never read as "no archive".
                        Reason = localArchivedCatalog.Coverage == "catalogNoCandidate" ? "noExactMatch" : null,
                        CheckedAt = Now,
                        CatalogSource = "archivedcatalogDaily",
                        CatalogCoverage = localArchivedCatalog.Coverage
                    };
                else
                {
                    archivedCatalog.CatalogCoverage = local is not null ? "catalogNeedsReview" : localArchivedCatalog.Coverage;
                    SkipBlockedArchivedCatalog(items, archivedCatalog);
                }
            }
            item.Status = isKnownPrice ? "ok" : "unknown";
            item.ErrorCode = isKnownPrice ? null : "steamPriceUnknown";
            Store(job, items);
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            logger.LogInformation(
                "Wishlist analysis {JobId} AppID {AppId} market {Country}: Steam {Status}, reason {Reason}",
                job.Id, item.AppId, job.Country, item.Status, item.ErrorCode);
            if (item.WaitForArchivedCatalogCatalog && item.Sources?.TryGetValue("archivedcatalog", out var catalogResult) == true)
                logger.LogInformation(
                    "Wishlist analysis {JobId} AppID {AppId} market {Country}: ArchivedCatalog catalog {Status}, coverage {Coverage}, reason {Reason}",
                    job.Id, item.AppId, job.Country, catalogResult.Status, catalogResult.CatalogCoverage,
                    catalogResult.Reason ?? (catalogResult.Status == "pending" && catalogResult.CatalogCoverage is null ? "catalogUnavailable" : null));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogWarning("Wishlist analysis {JobId}, AppID {AppId} provider request failed ({FailureType})",
                candidate.Id, item.AppId, error.GetType().Name);
            var retryAfter = error is SteamStoreTransientException transient ? transient.RetryAfterSeconds : null;
            await RecordFailure(candidate.Id, item.AppId, workerId, "steamUnavailable",
                retry: item.Attempts < 3, token, retryAfter);
        }
        return true;
    }

    private static int? ReleaseYear(string? date) =>
        Regex.Match(date ?? "", @"\b(?:19|20)\d{2}\b") is { Success: true } year ? int.Parse(year.Value) : null;

    private void SkipDlcArchivedCatalog(Entry item)
    {
        if (item.IsDlc == true && item.Sources?.TryGetValue("archivedcatalog", out var source) == true)
            item.Sources["archivedcatalog"] = new() { Status = "skipped", Reason = "dlc", CheckedAt = Now, Previous = source.Previous };
    }

    private static bool EquivalentVariant(string? left, string? right) =>
        left is null or "unknown" || left == right || left == "standard" && right == "without";

    private async Task RecordFailure(Guid jobId, int appId, string workerId, string errorCode, bool retry, CancellationToken token, int? retryAfterSeconds = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        db.ChangeTracker.Clear();
        var job = await db.SteamWishlistAnalysisJobs.SingleOrDefaultAsync(
            value => value.Id == jobId && value.LeaseOwner == workerId, token);
        if (job is null) return;
        var items = Entries(job);
        var item = items.SingleOrDefault(value => value.AppId == appId);
        if (item is null || !Pending(item)) return;
        if (retry && !job.CancelRequested)
        {
            item.Status = "waiting";
            item.ErrorCode = errorCode;
            var backoff = retryAfterSeconds.HasValue
                ? Math.Clamp(retryAfterSeconds.Value, 1, 3600)
                : item.Attempts == 1 ? 15 : 60;
            job.NextAttemptAt = Now.AddSeconds(backoff);
        }
        else
        {
            item.Status = "unknown";
            item.ErrorCode = "steamPriceUnknown";
            SkipDlcArchivedCatalog(item);
            if (item.WaitForArchivedCatalogCatalog && item.Sources?["archivedcatalog"] is { Status: "pending" } archivedCatalog)
                SkipBlockedArchivedCatalog(items, archivedCatalog);
            if (!job.CancelRequested)
            {
                db.SteamWishlistPriceSnapshots.Add(new SteamWishlistPriceSnapshot
                {
                    UserId = job.UserId,
                    SteamAppId = item.AppId,
                    Provider = "steam",
                    Country = job.Country,
                    Status = "unknown",
                    SourceUrl = $"https://store.steampowered.com/app/{item.AppId}/",
                    CheckedAt = Now
                });
            }
        }
        Store(job, items);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }
}
