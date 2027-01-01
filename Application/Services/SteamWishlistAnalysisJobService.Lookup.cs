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
        foreach (var json in history)
        {
            List<Entry>? entries;
            try { entries = JsonSerializer.Deserialize<List<Entry>>(json, Json); }
            catch (JsonException) { continue; }
            var item = entries?.FirstOrDefault(entry => entry?.AppId == appId);
            if (item is null) continue;
            known ??= item;
            foreach (var (provider, source) in item.Sources ?? [])
            {
                if (provider != "akp" && !sourceRegistry.Contains(provider) || source is null ||
                    source.CheckedAt is null || source.CheckedAt > Now.AddMinutes(5) ||
                    provider == "akp" && (!ValidSavedAkp(source) || DifferentRelease(item, source) || DifferentRelease(known, source)) ||
                    sources.TryGetValue(provider, out var current) && current.CheckedAt >= source.CheckedAt)
                    continue;
                if (provider == "akp")
                {
                    var previous = source.Previous;
                    source.Previous = source.Status != "ok" && previous is { Status: "ok", Previous: null } &&
                        previous.CheckedAt <= source.CheckedAt && ValidSavedAkp(previous) &&
                        source.Reason != "differentRelease" &&
                        !DifferentRelease(item, previous) && !DifferentRelease(known, previous) ? previous : null;
                }
                sources[provider] = source;
            }
        }

        var steamName = await db.SteamAppCaches.AsNoTracking().Where(app => app.AppId == appId)
            .Select(app => app.Name).FirstOrDefaultAsync(token);
        var wishlistName = await db.SteamWishlistItems.AsNoTracking()
            .Where(item => item.UserId == owner && item.SteamAppId == appId && item.RemovedAt == null)
            .Select(item => item.Name).FirstOrDefaultAsync(token);
        var title = new[] { steamName, wishlistName, known?.Name, name }
            .First(value => !string.IsNullOrWhiteSpace(value))!;
        foreach (var (id, result) in await ReadModulesAsync(appId, title, known?.SteamReleaseYear,
                     known?.IsDlc == true, string.IsNullOrWhiteSpace(steamName), token))
        {
            var prior = sources.GetValueOrDefault(id);
            result.Previous = result.Status == "ok" ? null : prior?.Status == "ok" ? prior : prior?.Previous;
            sources[id] = result;
        }
        var overrides = await ReadManualObservationsAsync(owner, country, token, appId);
        foreach (var entry in overrides)
            foreach (var (provider, source) in entry.Sources ?? []) sources[provider] = source;
        return new(PublicSources(sources)!);
    }

    private static bool ValidSavedAkp(SteamWishlistBrowserObservation source)
    {
        if (source.CorrectionSource is not null) return false;
        var value = new SteamWishlistBrowserObservation
        {
            Status = source.Status, Reason = source.Reason, SourceUrl = source.SourceUrl,
            Currency = source.Currency, FinalMinor = source.FinalMinor, Edition = source.Edition,
            Region = source.Region, Merchant = source.Merchant, ReleaseYear = source.ReleaseYear,
            UnverifiedGift = source.UnverifiedGift
        };
        return ValidBrowserResult(new(Guid.Empty, "akp", false, default), value);
    }
}
