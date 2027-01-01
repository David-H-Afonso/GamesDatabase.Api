using System.Text.Json;
using GamesDatabase.Api.Contracts.Steam;
using GamesDatabase.Sources;

namespace GamesDatabase.Api.Application.Services;

public sealed partial class SteamWishlistAnalysisJobService
{
    private Dictionary<string, SteamWishlistBrowserObservation>? PublicSources(
        Dictionary<string, SteamWishlistBrowserObservation>? sources)
    {
        if (sources is null) return null;
        var result = new Dictionary<string, SteamWishlistBrowserObservation>();
        foreach (var (id, value) in sources)
        {
            if (value is null || id != "akp" && !sourceRegistry.Contains(id)) continue;
            var copy = JsonSerializer.Deserialize<SteamWishlistBrowserObservation>(JsonSerializer.Serialize(value, Json), Json)!;
            for (var current = copy; current is not null; current = current.Previous)
            {
                current.Extra = null;
                current.Links = id == "akp" ? null : linkPolicy.Sanitize(current.Links);
            }
            result[id] = copy;
        }
        return result;
    }

    private async Task<Dictionary<string, SteamWishlistBrowserObservation>> ReadModulesAsync(
        int appId, string name, int? year, bool isDlc, bool exactTitle, CancellationToken token)
    {
        var results = await Task.WhenAll(sourceRegistry.Sources.Select(async info =>
        {
            if (isDlc && info.SkipsDlc)
                return (info.Id, new SteamWishlistBrowserObservation { Status = "skipped", Reason = "dlc", CheckedAt = Now });
            var value = await sourceRegistry.FindAsync(info.Id, new WishlistSourceQuery(appId, name, year, exactTitle), token);
            return (info.Id, new SteamWishlistBrowserObservation
            {
                Status = value.Status switch { "found" => "ok", "missing" or "review" => "unknown", _ => "unavailable" },
                Reason = value.Status switch { "missing" => "noExactMatch", "review" => "needsReview", "unavailable" => "unreachable", _ => null },
                SourceUrl = value.Url, BadgeId = value.BadgeId, Size = value.Size, Edition = value.Edition,
                CoverUrl = value.CoverUrl, Tags = value.Tags?.ToArray(),
                Links = value.Links?.Select(link => new SteamWishlistSourceLink
                {
                    Id = link.Id, LabelEs = link.LabelEs, LabelEn = link.LabelEn, Href = link.Href
                }).ToArray(),
                AlreadyAvailable = value.AlreadyAvailable,
                CheckedAt = value.CheckedAt ?? Now
            });
        }));
        return results.ToDictionary(result => result.Id, result => result.Item2);
    }
}
