using System.Text;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static GamesDatabase.Api.Tests.FullBackupFixture;

namespace GamesDatabase.Api.Tests;

/// <summary>A new installation is not empty: it has default catalogs, whose names a copy may reuse.</summary>
public sealed class FreshInstallRestoreTests : IDisposable
{
    private readonly GamesDatabaseApiFactory factory = new();

    public void Dispose() => factory.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renamed_special_statuses_restore_over_the_default_catalogs(bool sealedCopy)
    {
        var source = await ClientAsync(factory, Source);
        // The owner's special statuses carry names that a new installation gives to other statuses.
        await SeedAsync(Source, ("Done", SpecialStatusType.Playing), ("Pending", SpecialStatusType.NotFulfilled), ("Playing", SpecialStatusType.None));
        var copy = sealedCopy
            ? await source.GetByteArrayAsync("/api/DataExport/full")
            : Encoding.UTF8.GetBytes("Type,Name,Color,IsActive,SortOrder,IsDefault,StatusType,Status\n"
                + "Status,Done,#1,True,1,True,Playing,\nStatus,Pending,#1,True,2,True,NotFulfilled,\nStatus,Playing,#1,True,3,False,None,\n"
                + "Game,Game one,,,,,,Done\nGame,Game two,,,,,,Pending\nGame,Game three,,,,,,Playing\n");
        var target = await ClientAsync(factory, "Fresh");
        await SeedAsync("Fresh", ("Playing", SpecialStatusType.Playing), ("Not fulfilled", SpecialStatusType.NotFulfilled), ("Pending", SpecialStatusType.None), ("Done", SpecialStatusType.None), ("Next up", SpecialStatusType.None));

        using var form = new MultipartFormDataContent { { new ByteArrayContent(copy), "csvFile", "copy.csv" } };
        var response = await target.PostImportAsync("/api/DataExport/full", form);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var games = await WithUserAsync(factory, "Fresh", (db, id) => db.Games.Where(game => game.UserId == id).OrderBy(game => game.Name)
            .Select(game => new { game.Name, Status = game.Status.Name, game.Status.StatusType }).ToListAsync());
        Assert.Equal(["Game one|Done|Playing", "Game three|Playing|None", "Game two|Pending|NotFulfilled"],
            games.Select(game => $"{game.Name}|{game.Status}|{game.StatusType}").Order(StringComparer.Ordinal));
    }

    private Task<int> SeedAsync(string username, params (string Name, SpecialStatusType Type)[] statuses) => WithUserAsync(factory, username, async (db, userId) =>
    {
        var added = statuses.Select((status, index) => new GameStatus { UserId = userId, Name = status.Name, StatusType = status.Type, IsDefault = status.Type != SpecialStatusType.None, SortOrder = index }).ToList();
        db.GameStatuses.AddRange(added);
        await db.SaveChangesAsync();
        if (username == Source)
            db.Games.AddRange(added.Select((status, index) => new Game { UserId = userId, StatusId = status.Id, Name = "Game " + new[] { "one", "two", "three" }[index] }));
        return await db.SaveChangesAsync();
    });
}
