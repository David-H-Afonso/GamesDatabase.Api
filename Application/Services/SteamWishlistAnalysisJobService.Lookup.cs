using System.Text.Json;
using GamesDatabase.Api.Contracts.Steam;
using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services;

public sealed partial class SteamWishlistAnalysisJobService
{
    public async Task<SteamWishlistBrowserLookupResult> LookupBrowserAsync(
        int owner, int appId, string name, string country, CancellationToken token)
    {
        var sources = new Dictionary<string, SteamWishlistBrowserObservation>(StringComparer.Ordinal);
        var history = await db.SteamWishlistAnalysisJobs.AsNoTracking()
            .Where(job => job.UserId == owner && job.Country == country && job.State != "manual")
            .OrderByDescending(job => job.CreatedAt).ThenByDescending(job => job.Id)
            .Select(job => job.ItemsJson).Take(100).ToListAsync(token);
        Entry? known = null;
        bool? isDlc = null;
        bool? comingSoon = null;
        foreach (var json in history)
        {
            List<Entry>? entries;
            try { entries = JsonSerializer.Deserialize<List<Entry>>(json, Json); }
            catch (JsonException) { continue; }
            var item = entries?.FirstOrDefault(entry => entry?.AppId == appId);
            if (item is null) continue;

            known ??= item;
            isDlc ??= item.IsDlc;
            comingSoon ??= item.IsComingSoon;
            foreach (var (provider, source) in item.Sources ?? [])
            {
                if (provider is not ("akp" or "archivedcatalog") || source is null ||
                    !ValidLookupObservation(provider, source) ||
                    (provider == "akp" && (DifferentRelease(item, source) || DifferentRelease(known, source))) ||
                    (sources.TryGetValue(provider, out var current) && current.CheckedAt >= source.CheckedAt))
                    continue;

                var previous = source.Previous;
                source.Previous = source.Status != "ok" && previous is { Status: "ok", Previous: null } &&
                    previous.CheckedAt <= source.CheckedAt && ValidLookupObservation(provider, previous) &&
                    source.Reason != "differentRelease" &&
                    (provider != "akp" || !DifferentRelease(item, previous) && !DifferentRelease(known, previous))
                    ? previous : null;
                sources[provider] = source;
            }
        }

        var overrides = await ReadManualObservationsAsync(owner, country, token, appId);
        foreach (var entry in overrides)
            foreach (var (provider, source) in entry.Sources ?? []) sources[provider] = source;
        if (isDlc == true || comingSoon == true)
        {
            sources.Remove("archivedcatalog");
            return new(sources);
        }

        var savedArchivedCatalog = sources.GetValueOrDefault("archivedcatalog");
        if (savedArchivedCatalog?.CorrectionSource == "manual") return new(sources);
        var usableArchivedCatalog = savedArchivedCatalog?.Status == "ok" ? savedArchivedCatalog : savedArchivedCatalog?.Previous;
        var steamName = await db.SteamAppCaches.AsNoTracking().Where(app => app.AppId == appId)
            .Select(app => app.Name).FirstOrDefaultAsync(token);
        var wishlistName = await db.SteamWishlistItems.AsNoTracking()
            .Where(item => item.UserId == owner && item.SteamAppId == appId && item.RemovedAt == null)
            .Select(item => item.Name).FirstOrDefaultAsync(token);
        var title = new[] { steamName, wishlistName, known?.Name, name }
            .First(value => !string.IsNullOrWhiteSpace(value))!;
        // A name supplied by an extension is not proof of AppID identity. Only
        // a unique literal catalog title is eligible when no Steam name is cached.
        var (catalog, _) = await archivedCatalogCatalog.FindAsync(title, token, exactTitle: string.IsNullOrWhiteSpace(steamName),
            releaseYear: known?.SteamReleaseYear);
        if (catalog is not null && (usableArchivedCatalog is null ||
            catalog.CheckedAt > usableArchivedCatalog.CheckedAt && usableArchivedCatalog.CorrectionSource is null &&
            (usableArchivedCatalog.CatalogSource == catalog.CatalogSource ||
             usableArchivedCatalog.SourceUrl == catalog.SourceUrl && EquivalentVariant(usableArchivedCatalog.Variant, catalog.Variant))))
            sources["archivedcatalog"] = catalog;

        return new(sources);
    }

    private bool ValidLookupObservation(string provider, SteamWishlistBrowserObservation source)
    {
        if (source.CheckedAt is not { } checkedAt || checkedAt == default || checkedAt > Now.AddMinutes(5) ||
            source.CorrectionSource is not null || source.CatalogOriginal is not null ||
            source.CatalogSource is not null &&
            !(provider == "archivedcatalog" && source.CatalogSource == "archivedcatalogDaily" && source.Status == "ok" &&
              source.Variant is "with" or "without") ||
            source.CatalogCoverage is not (null or "catalogNoCandidate" or "catalogNeedsReview")) return false;

        // Reuse report validation without the server-owned annotations.
        return ValidBrowserResult(new(Guid.Empty, provider, false, default), new()
        {
            Status = source.Status,
            Reason = source.Reason,
            SourceUrl = source.SourceUrl,
            Currency = source.Currency,
            FinalMinor = source.FinalMinor,
            Variant = source.Variant,
            Edition = source.Edition,
            Region = source.Region,
            Merchant = source.Merchant,
            ReleaseYear = source.ReleaseYear,
            UnverifiedGift = source.UnverifiedGift
        });
    }
}
