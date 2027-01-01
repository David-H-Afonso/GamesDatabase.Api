namespace GamesDatabase.Sources;

public interface IWishlistSource
{
    WishlistSourceInfo Info { get; }
    Task<WishlistSourceResult> FindAsync(WishlistSourceQuery query, CancellationToken token);
}

public sealed record WishlistSourceInfo(string Id, string Name, bool SkipsDlc, IReadOnlyList<WishlistSourceBadge> Badges);
public sealed record WishlistSourceBadge(string Id, string LabelEs, string LabelEn, string Tone);
public sealed record WishlistSourceQuery(int AppId, string Name, int? ReleaseYear, bool ExactTitle);
public sealed record WishlistSourceResult(string Status)
{
    public string? Url { get; init; }
    public string? BadgeId { get; init; }
    public string? Size { get; init; }
    public string? Edition { get; init; }
    public string? CoverUrl { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public IReadOnlyList<WishlistSourceLink>? Links { get; init; }
    public bool AlreadyAvailable { get; init; }
    public DateTime? CheckedAt { get; init; }
}

public sealed record WishlistSourceLink(string Id, string LabelEs, string LabelEn, string Href);
