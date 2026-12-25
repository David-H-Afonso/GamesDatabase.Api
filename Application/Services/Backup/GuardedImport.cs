using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services.Backup;

public sealed record ImportTableCounts(string Table, int Added, int Overwritten, int Removed, int NewerThanCopy);

/// <summary>What confirming would do. <see cref="Confirmation"/> is only valid for this file and this library state.</summary>
public sealed record ImportPreview(
    DateTime? CopyDate, string Confirmation, int Added, int Overwritten, int Removed, int NewerThanCopy,
    int EditedSince, int Kept, int Skipped, int OmittedInCopy, List<string> OmittedNow, List<string> Warnings,
    List<ImportTableCounts> Tables);

public sealed record ImportApplied(string SafetyCopyId, ImportPreview Summary, object? Result);

public sealed class ImportStateChangedException() : Exception("The library or the file changed after the summary. Review it again.");

public sealed class NotLatestImportException() : Exception("Only the latest import can be undone. Older copies can still be downloaded and imported.");

public sealed class SafetyCopyFailedException(Exception inner)
    : Exception("The copy of the current library could not be saved, so nothing was imported.", inner);

/// <summary>
/// The only way a web request writes a copy into an account: a preview that is rolled back, then the
/// same work again once confirmed, with a full copy of the previous state saved first.
/// </summary>
public sealed class GuardedImport(
    GamesDbContext db, IGameImportExportService importer, FullExportBuilder exporter, SafetyCopies copies,
    ILogger<GuardedImport> logger)
{
    private sealed record Change(object? Result, UndoOutcome? Undo, DateTime? CopyDate, int Omitted);

    public async Task<ImportPreview> PreviewImportAsync(int userId, byte[] file, CancellationToken token) =>
        (await RunAsync(userId, "import", file, null, null, ImportChange(userId, file), null, token)).Summary;

    public Task<ImportApplied> ImportAsync(int userId, byte[] file, string? fileName, string confirmation, CancellationToken token) =>
        RunAsync(userId, "import", file, confirmation, fileName, ImportChange(userId, file), null, token);

    /// <summary>Null when the account has no such copy, or nothing is known about the import that followed it.</summary>
    public async Task<ImportPreview?> PreviewUndoAsync(int userId, string id, CancellationToken token) =>
        await ReadLatestAsync(userId, id, token) is (var copy, { } record)
            ? (await RunAsync(userId, $"undo {id}", copy, null, null, UndoChange(userId, copy, record, token), record, token)).Summary
            : null;

    public async Task<ImportApplied?> UndoAsync(int userId, string id, string confirmation, CancellationToken token) =>
        await ReadLatestAsync(userId, id, token) is (var copy, { } record)
            ? await RunAsync(userId, $"undo {id}", copy, confirmation, id, UndoChange(userId, copy, record, token), record, token)
            : null;

    private async Task<(byte[] Copy, SafetyRecord? Record)?> ReadLatestAsync(int userId, string id, CancellationToken token)
    {
        var found = await copies.ReadAsync(userId, id, token);
        if (found?.Record is not null && !(await copies.ListAsync(userId, token)).Any(copy => copy.Id == id && copy.CanUndo))
            throw new NotLatestImportException();
        return found;
    }

    private Func<Task<Change>> ImportChange(int userId, byte[] file) => async () =>
    {
        using var stream = new MemoryStream(file, writable: false);
        var result = await importer.ImportFullDatabaseAsync(stream, userId);
        var (created, omitted) = CopySeal.Read(importer.ReadCopy(file));
        return new(result, null, created, omitted);
    };

    private Func<Task<Change>> UndoChange(int userId, byte[] copy, SafetyRecord record, CancellationToken token) => async () =>
    {
        var rows = importer.ReadCopy(copy);
        CopySeal.Verify(rows);
        var outcome = await ImportUndo.ApplyAsync(db, userId, LibraryState.From(rows), record, token);
        return new(null, outcome, CopySeal.Read(rows).CreatedAt, 0);
    };

    private async Task<ImportApplied> RunAsync(int userId, string operation, byte[] source, string? confirmation, string? sourceName,
        Func<Task<Change>> apply, SafetyRecord? undoing, CancellationToken token)
    {
        using var gate = await GameImportExportService.EnterImportAsync(userId);
        using var longWrite = SqliteBusyTimeoutInterceptor.LongWrite();
        // SQLite takes the write lock here: nothing can change between the check below and the commit.
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var before = await LibraryState.ReadAsync(db, userId, token);
        var code = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{userId}|{operation}|{Convert.ToHexString(SHA256.HashData(source))}|{before.Fingerprint()}")));
        if (confirmation is not null && !string.Equals(confirmation, code, StringComparison.Ordinal)) throw new ImportStateChangedException();

        string? copyId = null;
        var omittedNow = new List<string>();
        var committed = false;
        try
        {
            if (confirmation is not null)
            {
                try
                {
                    var current = await exporter.BuildWithReportAsync(userId, token: token);
                    omittedNow.AddRange(current.Omitted);
                    copyId = await copies.CreateAsync(userId, current.Content, token);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
                {
                    logger.LogError(error, "Could not save the copy that precedes an import for user {UserId}", userId);
                    throw new SafetyCopyFailedException(error);
                }
            }
            else await AccountSnapshot.ExportAsync(db, userId, token, omittedNow);

            var change = await apply();
            var after = await LibraryState.ReadAsync(db, userId, token);

            var added = after.Rows.Keys.Where(key => !before.Rows.ContainsKey(key))
                .Select(key => new RowChange(key.Table, key.Key, LibraryState.Digest(key.Table, after.Rows[key]))).ToList();
            var removed = before.Rows.Keys.Where(key => !after.Rows.ContainsKey(key)).Select(key => new RowChange(key.Table, key.Key, null)).ToList();
            var overwritten = before.Rows.Keys.Where(after.Rows.ContainsKey)
                .Select(key => (Key: key, Old: LibraryState.Digest(key.Table, before.Rows[key]), New: LibraryState.Digest(key.Table, after.Rows[key])))
                .Where(row => row.Old != row.New).Select(row => new RowChange(row.Key.Table, row.Key.Key, row.New)).ToList();
            var newer = overwritten.Where(row => IsNewer(before.Rows[new(row.Table, row.Key)], change.CopyDate)).ToList();
            // Rows the import wrote that have a different content now: undoing would lose that later work.
            var editedSince = undoing is null ? 0 : undoing.Added.Concat(undoing.Overwritten)
                .Count(row => before.Rows.TryGetValue(new(row.Table, row.Key), out var now) && LibraryState.Digest(row.Table, now) != row.After);

            var tables = added.Select(row => row.Table).Concat(overwritten.Select(row => row.Table)).Concat(removed.Select(row => row.Table))
                .Distinct().Select(table => new ImportTableCounts(table, added.Count(row => row.Table == table), overwritten.Count(row => row.Table == table),
                    removed.Count(row => row.Table == table), newer.Count(row => row.Table == table))).ToList();
            var summary = new ImportPreview(change.CopyDate, code, added.Count, overwritten.Count, removed.Count, newer.Count,
                editedSince, change.Undo?.Kept ?? 0, change.Undo?.Skipped ?? 0, change.Omitted, omittedNow, Warnings(change.Result), tables);

            // A preview ends here: leaving the transaction uncommitted discards everything.
            if (copyId is null) return new(string.Empty, summary, change.Result);

            await copies.DescribeAsync(userId, copyId, new(undoing is null ? "import" : "undo", sourceName, change.CopyDate, change.Omitted, added, overwritten, removed), token);
            await transaction.CommitAsync(token);
            committed = true;
            await copies.PruneAsync(userId, logger);
            return new(copyId, summary, change.Result);
        }
        finally
        {
            db.ChangeTracker.Clear();
            // A copy of an import that did not happen must not push out a real one.
            if (!committed && copyId is not null) await copies.DeleteAsync(userId, copyId);
        }
    }

    private static bool IsNewer(Dictionary<string, JsonElement> row, DateTime? copyDate) =>
        copyDate is { } made && row.TryGetValue("UpdatedAt", out var updated) && updated.ValueKind == JsonValueKind.String
        && updated.GetDateTime() > made;

    private static List<string> Warnings(object? result)
    {
        if (result is null) return [];
        var element = JsonSerializer.SerializeToElement(result);
        return element.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array
            ? errors.EnumerateArray().Select(error => error.GetString() ?? "").ToList()
            : [];
    }
}
