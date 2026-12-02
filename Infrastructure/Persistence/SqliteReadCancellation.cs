using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SQLitePCL;

namespace GamesDatabase.Api.Infrastructure.Persistence;

internal static class SqliteReadCancellation
{
    public static async Task<T> RunAsync<T>(GamesDbContext db, Func<Task<T>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!token.CanBeCanceled || !db.Database.IsSqlite() || db.Database.GetDbConnection() is not SqliteConnection connection)
            return await read();

        // Microsoft.Data.Sqlite runs statements synchronously. Check the request
        // token inside SQLite, including during COUNT, when EF has no rows to inspect.
        await db.Database.OpenConnectionAsync(token);
        var handle = connection.Handle!;
        try
        {
            raw.sqlite3_progress_handler(handle, 1000, static state => ((CancellationToken)state).IsCancellationRequested ? 1 : 0, token);
            var result = await read();
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (SqliteException error) when (error.SqliteErrorCode == raw.SQLITE_INTERRUPT && token.IsCancellationRequested)
        {
            throw new OperationCanceledException("The database read was cancelled.", error, token);
        }
        finally
        {
            // The physical connection can be reused by an unrelated request.
            raw.sqlite3_progress_handler(handle, 0, null, null);
            await db.Database.CloseConnectionAsync();
        }
    }
}
