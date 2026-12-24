namespace GamesDatabase.Api.Application.Services;

public sealed record ImportGameIdentity(int? Id, string Name, int? SteamAppId, string? Platform, string? Released);

/// <summary>
/// Decides which stored game each row of an import file belongs to. A stored game takes at most one
/// row, so two entries with the same title stay two entries. A null result means a new game.
/// </summary>
public static class ImportGameMatcher
{
    public static int?[] Match(IReadOnlyList<ImportGameIdentity> rows, IReadOnlyList<ImportGameIdentity> stored)
    {
        var result = new int?[rows.Count];
        var free = new HashSet<ImportGameIdentity>(stored, ReferenceEqualityComparer.Instance);
        var byAppId = stored.Where(game => game.SteamAppId > 0).ToLookup(game => game.SteamAppId!.Value);
        var byName = stored.ToLookup(game => Title(game.Name), StringComparer.OrdinalIgnoreCase);

        void Claim(int row, IEnumerable<ImportGameIdentity> candidates)
        {
            var best = candidates.Where(free.Contains).OrderByDescending(game => Score(rows[row], game)).ThenBy(game => game.Id).FirstOrDefault();
            if (best is null) return;
            free.Remove(best);
            result[row] = best.Id;
        }

        // The same Steam App ID is the same game, even under another title. These rows choose first.
        for (var row = 0; row < rows.Count; row++)
            if (rows[row].SteamAppId > 0) Claim(row, byAppId[rows[row].SteamAppId!.Value]);

        // Otherwise the title, ignoring case only. Another App ID means another edition.
        for (var row = 0; row < rows.Count; row++)
            if (result[row] is null)
                Claim(row, byName[Title(rows[row].Name)].Where(game => !(rows[row].SteamAppId > 0 && game.SteamAppId > 0)));

        return result;
    }

    private static int Score(ImportGameIdentity row, ImportGameIdentity game) =>
        (string.Equals(Title(row.Name), Title(game.Name), StringComparison.OrdinalIgnoreCase) ? 16 : 0)
        + (row.SteamAppId == game.SteamAppId ? 8 : 0)
        + (row.Id is not null && row.Id == game.Id ? 4 : 0)
        + (string.Equals(row.Platform ?? "", game.Platform ?? "", StringComparison.OrdinalIgnoreCase) ? 2 : 0)
        + (string.Equals(row.Released ?? "", game.Released ?? "", StringComparison.Ordinal) ? 1 : 0);

    private static string Title(string name) => name.Trim().Normalize();
}
