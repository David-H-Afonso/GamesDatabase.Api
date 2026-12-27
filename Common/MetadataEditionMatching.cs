using GamesDatabase.Api.Contracts;

namespace GamesDatabase.Api.Common;

/// <summary>Cosmetic title matching never overrides a known year or platform conflict.</summary>
public static class MetadataEditionMatching
{
    public static int? Year(string? date) => date is { Length: >= 4 } && int.TryParse(date[..4], out var year) && year is >= 1950 and <= 2200 ? year : null;
    public static bool SameTitle(string left, string right) => MetadataNameMatching.Normalize(left) is { Length: > 0 } normalized && normalized == MetadataNameMatching.Normalize(right);

    public static string Platform(string value) => MetadataNameMatching.Normalize(value) switch
    {
        "switch 2" or "nintendo switch 2" or "swtich 2" => "switch2",
        "switch" or "nintendo switch" => "switch",
        "n64" or "nintendo 64" => "n64",
        "3ds" or "nintendo 3ds" => "3ds",
        // Stores and launchers are where a PC copy lives, not another edition of the game.
        "pc" or "steam" or "windows" or "microsoft windows" or "epic" or "epic games" or "epic games store" or "gog" or "gog com" or "gog galaxy"
            or "itch io" or "itch" or "ea" or "ea app" or "origin" or "ubisoft" or "ubisoft connect" or "uplay" or "battle net" or "amazon games"
            or "humble" or "humble bundle" or "rockstar" or "rockstar games launcher" or "microsoft store" or "steam deck" or "linux" or "archivedcatalog" or "archivedcatalog archive" or "archivedcatalog archives" => "pc",
        "ps5" or "playstation 5" or "sony playstation 5" => "ps5",
        "ps4" or "playstation 4" or "sony playstation 4" => "ps4",
        "xbox series x" or "xbox series s" or "xbox series x s" or "xbox series" or "microsoft xbox series x s" => "xboxseries",
        "xbox one" => "xboxone",
        "ps3" or "playstation 3" => "ps3",
        "xbox 360" or "x360" => "xbox360",
        var normalized => normalized
    };

    public static bool Conflicts(GameMetadataIdentityDto left, GameMetadataIdentityDto right)
    {
        // A shared verified provider ID is stronger evidence than differing
        // regional/port release years. A different ID is never cosmetic.
        if (left.SteamAppId.HasValue && right.SteamAppId.HasValue) return left.SteamAppId != right.SteamAppId;
        if (left.WikidataId is not null && right.WikidataId is not null) return left.WikidataId != right.WikidataId;
        return left.ReleaseYear.HasValue && right.ReleaseYear.HasValue && left.ReleaseYear != right.ReleaseYear
            || left.Platforms.Count > 0 && right.Platforms.Count > 0 && !left.Platforms.Select(Platform).Intersect(right.Platforms.Select(Platform), StringComparer.Ordinal).Any();
    }

    /// <summary>An emulator does not say which edition was emulated.</summary>
    public static bool KnownPlatform(string value) => Platform(value) is not ("emulator" or "emulador" or "emulation" or "other" or "otra" or "otros");

    /// <summary>
    /// A console game that reached PC later keeps its first date in a multi-platform catalog. The catalog must
    /// list PC itself and know no other game with that title, or an older game could pass for its remake.
    /// </summary>
    public static bool SameGameReleasedLaterOnSteam(GameMetadataIdentityDto catalog, GameMetadataIdentityDto steam, IEnumerable<GameMetadataIdentityDto> catalogMatches) =>
        steam.Source == "steam" && SameTitle(catalog.Name, steam.Name) && catalog.ReleaseYear < steam.ReleaseYear
        && catalog.Platforms.Any(platform => Platform(platform) == "pc")
        && catalogMatches.Count(match => SameTitle(match.Name, steam.Name)) <= 1;

    /// <summary>Settles equal titles with a year another source already verified; still null when it cannot.</summary>
    public static GameMetadataIdentityDto? ByYear(IEnumerable<GameMetadataIdentityDto> candidates, string name, GameMetadataIdentityDto context)
    {
        if (context.ReleaseYear is null) return null;
        var titled = candidates.Where(candidate => SameTitle(candidate.Name, name) && (candidate.ReleaseYear is null || candidate.ReleaseYear == context.ReleaseYear)).ToList();
        var dated = titled.Where(candidate => candidate.ReleaseYear.HasValue).ToList();
        return dated.Count == 1 ? dated[0] : dated.Count == 0 && titled.Count == 1 ? titled[0] : null;
    }

    public static T? Best<T>(IEnumerable<T> candidates, string name, Func<T, GameMetadataIdentityDto> identity, GameMetadataIdentityDto context) where T : class =>
        MetadataNameMatching.Best(candidates.Where(candidate => !Conflicts(identity(candidate), context)), name, candidate => identity(candidate).Name);
}
