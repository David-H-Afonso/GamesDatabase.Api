using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;

namespace GamesDatabase.Api.Application.Services.Backup;

/// <summary>A stored row by identity: links are known by their two ends, everything else by its ID.</summary>
public readonly record struct RowKey(string Table, string Key);

/// <summary>What the account holds at one moment, to say what an import would change and to undo it.</summary>
internal sealed class LibraryState
{
    // Bookkeeping: a row that only differs here has not changed for its owner.
    private static readonly string[] Ignored = ["UpdatedAt", "Revision"];

    public Dictionary<RowKey, Dictionary<string, JsonElement>> Rows { get; } = [];

    public static async Task<LibraryState> ReadAsync(GamesDbContext db, int userId, CancellationToken token)
    {
        db.ChangeTracker.Clear();
        return From(await AccountSnapshot.ExportAsync(db, userId, token));
    }

    public static LibraryState From(IEnumerable<Controllers.FullExportModel> rows)
    {
        var state = new LibraryState();
        foreach (var row in rows.Where(row => row.Type == AccountSnapshot.RowType))
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row.DataJson!)!;
            state.Rows[new(row.Name, KeyOf(row.Name, name => values[name].GetRawText()))] = values;
        }
        return state;
    }

    public static string KeyOf(string table, Func<string, string> value) => table switch
    {
        nameof(GamePlayWithMapping) => $"{value(nameof(GamePlayWithMapping.GameId))}:{value(nameof(GamePlayWithMapping.PlayWithId))}",
        nameof(PlaylistItem) => $"{value(nameof(PlaylistItem.PlaylistId))}:{value(nameof(PlaylistItem.GameId))}",
        nameof(CompanionSession) => value(nameof(CompanionSession.SessionId)),
        // One per account, stored under its owner.
        nameof(CollectionPreferences) => "1",
        nameof(SteamGridDbArtworkDismissal) => $"{value(nameof(SteamGridDbArtworkDismissal.SteamGridDbId))}:{value(nameof(SteamGridDbArtworkDismissal.Role))}:{value(nameof(SteamGridDbArtworkDismissal.AssetId))}",
        _ => value("Id"),
    };

    /// <summary>A digest of everything the owner can see in a row.</summary>
    public static string Digest(string table, Dictionary<string, JsonElement> values)
    {
        var link = table is nameof(GamePlayWithMapping) or nameof(PlaylistItem);
        var text = new StringBuilder();
        foreach (var (name, value) in values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            if (!Ignored.Contains(name) && !(link && name == "Id"))
                text.Append(name).Append('=').Append(value.GetRawText()).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 12);
    }

    /// <summary>Changes when anything stored changes, bookkeeping included.</summary>
    public string Fingerprint()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (key, values) in Rows.OrderBy(pair => pair.Key.Table, StringComparer.Ordinal).ThenBy(pair => pair.Key.Key, StringComparer.Ordinal))
            hash.AppendData(Encoding.UTF8.GetBytes($"{key.Table}|{key.Key}|{JsonSerializer.Serialize(values)}\n"));
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
