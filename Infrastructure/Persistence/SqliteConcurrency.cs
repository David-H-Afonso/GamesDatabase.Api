using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GamesDatabase.Api.Infrastructure.Persistence;

/// <summary>
/// Microsoft.Data.Sqlite retries a busy step, but not the commit that sqlite3_reset performs for an
/// autocommit UPDATE/INSERT ... RETURNING (what EF emits for a one-row save). Without a native busy
/// timeout that save fails immediately while any reader holds the rollback journal's shared lock.
/// </summary>
public sealed class SqliteBusyTimeoutInterceptor : DbConnectionInterceptor
{
    public const int BusyTimeoutMilliseconds = 5000;
    public const int LongWriteTimeoutMilliseconds = 60_000;
    private static int longWrites;

    private static string Pragma => $"PRAGMA busy_timeout = {(Volatile.Read(ref longWrites) > 0 ? LongWriteTimeoutMilliseconds : BusyTimeoutMilliseconds)};";

    /// <summary>
    /// A restore holds the single write lock in one transaction, longer than a normal save. While it
    /// runs, connections opened by other requests wait for it instead of answering 503.
    /// </summary>
    public static IDisposable LongWrite()
    {
        Interlocked.Increment(ref longWrites);
        return new Lease();
    }

    private sealed class Lease : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) Interlocked.Decrement(ref longWrites);
        }
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = connection.CreateCommand();
        command.CommandText = Pragma;
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = Pragma;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

public static class SqliteJournal
{
    /// <summary>
    /// The journal mode is stored in the database file. WAL lets readers and the single writer work
    /// at the same time; DELETE restores the previous rollback journal.
    /// </summary>
    public static void Apply(GamesDbContext context, string? mode, ILogger logger)
    {
        var requested = mode?.Trim().ToUpperInvariant();
        if (requested is not ("WAL" or "DELETE"))
            throw new InvalidOperationException("DatabaseSettings:JournalMode must be WAL or DELETE.");

        try
        {
            context.Database.OpenConnection();
            using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = $"PRAGMA journal_mode = {requested};";
            var effective = command.ExecuteScalar()?.ToString();
            if (!string.Equals(effective, requested, StringComparison.OrdinalIgnoreCase))
                logger.LogWarning("SQLite journal mode is {Effective}; {Requested} was requested", effective, requested);
            else
                logger.LogInformation("SQLite journal mode is {Effective}", effective);
        }
        catch (SqliteException error)
        {
            // Another process holding the file must not stop startup: the busy timeout still applies.
            logger.LogWarning("SQLite journal mode could not be changed (error {SqliteErrorCode})", error.SqliteErrorCode);
        }
        finally
        {
            context.Database.CloseConnection();
        }
    }
}
