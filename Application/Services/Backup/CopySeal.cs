using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GamesDatabase.Api.Controllers;

namespace GamesDatabase.Api.Application.Services.Backup;

/// <summary>
/// The first row of a full copy says how many rows follow and what they contain, so a file that was
/// cut or edited is rejected whole. Being first, a cut can never remove it and keep the rest.
/// </summary>
internal static class CopySeal
{
    public const string RowType = "Manifest";
    private const int Version = 1;

    private sealed record Manifest(int Version, int Rows, string Sha256, DateTime? CreatedAt = null, int Omitted = 0);

    private static readonly System.Reflection.PropertyInfo[] Cells =
        typeof(FullExportModel).GetProperties().OrderBy(property => property.Name, StringComparer.Ordinal).ToArray();

    public static List<FullExportModel> Seal(List<FullExportModel> rows, int omitted = 0) =>
        [new() { Type = RowType, Name = "Full copy", DataJson = JsonSerializer.Serialize(new Manifest(Version, rows.Count, Hash(rows), DateTime.UtcNow, omitted)) }, .. rows];

    /// <summary>When a verified copy was made and how many rows it had to leave out. Older files say neither.</summary>
    public static (DateTime? CreatedAt, int Omitted) Read(IReadOnlyList<FullExportModel> rows)
    {
        if (rows.Count == 0 || rows[0].Type != RowType) return (null, 0);
        var manifest = JsonSerializer.Deserialize<Manifest>(rows[0].DataJson ?? "null");
        return (manifest?.CreatedAt, manifest?.Omitted ?? 0);
    }

    /// <summary>A file without a seal (an older copy or a hand-written one) cannot be checked.</summary>
    public static void Verify(IReadOnlyList<FullExportModel> rows)
    {
        var seals = rows.Count(row => row.Type == RowType);
        if (seals == 0)
        {
            if (rows.Any(row => row.Type == AccountSnapshot.RowType)) throw Damaged();
            return;
        }
        if (seals > 1 || rows[0].Type != RowType) throw Damaged();
        Manifest? manifest;
        try { manifest = JsonSerializer.Deserialize<Manifest>(rows[0].DataJson ?? "null"); }
        catch (JsonException) { throw Damaged(); }
        if (manifest is null) throw Damaged();
        if (manifest.Version != Version) throw new ImportRejectedException("This copy was made by a newer version. Update the application first.");
        var body = rows.Skip(1).ToList();
        if (body.Count != manifest.Rows || Hash(body) != manifest.Sha256) throw Damaged();
    }

    private static ImportRejectedException Damaged() =>
        new("The file is incomplete or was changed after it was exported. Nothing was imported.");

    // Empty and missing are the same cell in a CSV.
    private static string Hash(IEnumerable<FullExportModel> rows)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var line = new StringBuilder();
        foreach (var row in rows)
        {
            line.Clear();
            foreach (var cell in Cells)
                if (cell.GetValue(row) is string { Length: > 0 } value)
                    line.Append(cell.Name).Append('\u001f').Append(value).Append('\u001e');
            line.Append('\n');
            hash.AppendData(Encoding.UTF8.GetBytes(line.ToString()));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
