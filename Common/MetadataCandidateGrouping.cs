using GamesDatabase.Api.Contracts;

namespace GamesDatabase.Api.Common;

/// <summary>
/// Turns per-provider search results into one list of games. Grouping only presents choices:
/// it never selects an identity, and the preview still checks every chosen ID.
/// </summary>
public static class MetadataCandidateGrouping
{
    private const int Limit = 8;
    private static readonly string[] SourceOrder = ["steam", "wikidata", "dekudeals", "steamgriddb", "launchbox", "nintendo"];
    private static readonly HashSet<string> AddOnWords = new(StringComparer.Ordinal)
    {
        "soundtrack", "ost", "demo", "dlc", "upgrade", "pack", "bundle", "amiibo", "costume", "skin", "skins", "pass",
        "expansion", "artbook", "guide", "supporter", "bonus", "kit", "trial", "playtest", "wallpaper", "wallpapers"
    };

    public static List<GameMetadataCandidateDto> Group(IEnumerable<GameMetadataIdentityDto> matches, string title, IReadOnlyCollection<GameMetadataIdentityDto> used)
    {
        // The identities the preview already read know their year and platforms; a search row does not.
        var known = used.GroupBy(identity => identity.Url).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var identities = used.Concat(matches).DistinctBy(identity => identity.Url)
            .Select(identity => (Identity: known.GetValueOrDefault(identity.Url, identity), Image: identity.ImageUrl ?? matches.FirstOrDefault(match => match.Url == identity.Url)?.ImageUrl))
            .Where(item => !string.IsNullOrWhiteSpace(item.Identity.Name)).ToList();
        var groups = new List<GameMetadataCandidateDto>();
        foreach (var (identity, image) in identities)
        {
            var selected = known.ContainsKey(identity.Url);
            var group = groups.FirstOrDefault(group => selected && group.Selected || Same(group, identity));
            if (group is null) groups.Add(group = new() { Name = identity.Name });
            group.Sources.Add(identity);
            group.Selected |= selected;
            group.ReleaseYear ??= identity.ReleaseYear;
            group.ImageUrl ??= image;
            group.Platforms = group.Platforms.Concat(identity.Platforms).DistinctBy(MetadataEditionMatching.Platform).Take(12).ToList();
        }
        foreach (var group in groups)
            group.Sources = group.Sources.OrderBy(source => Array.IndexOf(SourceOrder, source.Source) is >= 0 and var index ? index : SourceOrder.Length).ToList();
        return groups.Where(group => group.Selected || Related(group.Name, title))
            .OrderByDescending(group => group.Selected)
            .ThenByDescending(group => MetadataEditionMatching.SameTitle(group.Name, title))
            .ThenByDescending(group => MetadataNameMatching.Normalize(group.Name).StartsWith(MetadataNameMatching.Normalize(title), StringComparison.Ordinal))
            .Take(Limit).ToList();
    }

    private static bool Same(GameMetadataCandidateDto group, GameMetadataIdentityDto identity) =>
        MetadataEditionMatching.SameTitle(group.Name, identity.Name)
        && group.Sources.All(source => source.Source != identity.Source)
        && (group.ReleaseYear is null || identity.ReleaseYear is null || group.ReleaseYear == identity.ReleaseYear);

    private static bool Related(string name, string title)
    {
        var (full, search) = (MetadataNameMatching.Normalize(name), MetadataNameMatching.Normalize(title));
        var words = full.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var wanted = search.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (words.Count == 0 || wanted.Count == 0) return false;
        if (words.Any(word => AddOnWords.Contains(word) && !wanted.Contains(word))) return false;
        if ($" {full} ".Contains($" {search} ", StringComparison.Ordinal) || $" {search} ".Contains($" {full} ", StringComparison.Ordinal)) return true;
        var shared = words.Count(wanted.Contains);
        return shared >= wanted.Count * 0.6 && words.Count - shared <= 2;
    }
}
