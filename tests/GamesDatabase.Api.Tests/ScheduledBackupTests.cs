using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static GamesDatabase.Api.Tests.FullBackupFixture;

namespace GamesDatabase.Api.Tests;

/// <summary>Scheduled backups write into a folder the person chose, which may hold other files.</summary>
public sealed class ScheduledBackupTests : IDisposable
{
    private readonly GamesDatabaseApiFactory factory = new();
    private readonly string folder = Directory.CreateTempSubdirectory("gdb-scheduled-").FullName;

    public void Dispose()
    {
        factory.Dispose();
        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task A_scheduled_full_backup_is_the_same_complete_copy_as_the_download()
    {
        var client = await ClientAsync(factory, Source);
        await FillAsync(factory, Source);

        var file = await RunAsync(Source);
        var download = await client.GetStringAsync("/api/DataExport/full");

        // The seal says when each copy was made; everything it seals has to match.
        static string Body(string copy) => string.Join('\n', copy.ReplaceLineEndings("\n").Split('\n').Where(line => !line.StartsWith("Manifest", StringComparison.Ordinal)));
        Assert.Equal(Body(download), Body(await File.ReadAllTextAsync(file)));
    }

    [Fact]
    public async Task Retention_only_removes_older_backups_of_its_own_series()
    {
        await ClientAsync(factory, Source);
        var foreign = new[] { "steam-wishlist.csv", "20200101-partial.csv", "mine-20200101-full.csv", "20200101-full-u999999.csv" };
        foreach (var name in foreign) await File.WriteAllTextAsync(Path.Combine(folder, name), "not ours");
        var userId = await WithUserAsync(factory, Source, (_, id) => Task.FromResult(id));
        foreach (var day in new[] { "20200101", "20200102", "20200103" })
            await File.WriteAllTextAsync(Path.Combine(folder, $"{day}-full-u{userId}.csv"), "older copy");

        var written = await RunAsync(Source, retention: 2);

        Assert.All(foreign, name => Assert.True(File.Exists(Path.Combine(folder, name)), name));
        Assert.True(File.Exists(written));
        Assert.Equal([$"20200103-full-u{userId}.csv"],
            Directory.GetFiles(folder, $"2020????-full-u{userId}.csv").Select(Path.GetFileName));
    }

    [Fact]
    public async Task Two_accounts_sharing_a_folder_do_not_overwrite_each_other()
    {
        await ClientAsync(factory, Source);
        await ClientAsync(factory, "Neighbour");

        Assert.NotEqual(await RunAsync(Source), await RunAsync("Neighbour"));
    }

    [Fact]
    public async Task A_failed_write_keeps_the_previous_file_of_the_day()
    {
        await ClientAsync(factory, Source);
        var file = await RunAsync(Source);
        var before = await File.ReadAllBytesAsync(file);
        // Windows refuses to replace an open file. Linux allows it, but not a change in a read-only folder.
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            const UnixFileMode readOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, readOnly);
            try { await RunAsync(Source, expected: "failed"); }
            finally { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, readOnly | UnixFileMode.UserWrite); }
        }

        Assert.Equal(before, await File.ReadAllBytesAsync(file));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    private Task<string> RunAsync(string username, int retention = 7, string expected = "success") => WithUserAsync(factory, username, async (db, userId) =>
    {
        var schedule = new BackupSchedule { UserId = userId, DestinationPath = folder, RetentionCount = retention, BackupType = "full" };
        db.BackupSchedules.Add(schedule);
        await db.SaveChangesAsync();
        var service = new BackupScheduleService(factory.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BackupScheduleService>.Instance);
        await service.RunBackupNowAsync(schedule, db, default);
        Assert.Equal(expected, schedule.LastRunStatus);
        return Directory.GetFiles(folder, $"{DateTime.UtcNow:yyyyMMdd}-full*.csv").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault(path => path.EndsWith($"-u{userId}.csv"))
            ?? Directory.GetFiles(folder, $"{DateTime.UtcNow:yyyyMMdd}-full*.csv").First();
    });
}
