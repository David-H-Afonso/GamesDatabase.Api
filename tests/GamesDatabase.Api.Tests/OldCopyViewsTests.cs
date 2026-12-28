using System.Text;
using System.Text.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

/// <summary>Copies made when views existed still open: what they showed arrives as playlists.</summary>
public sealed class OldCopyViewsTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private const string Head = "Type,Name,Description,FiltersJson,SortingJson,IsPublic,SortOrder,ViewPinnedSlot,CollectionPreferencesJson\n";
    private static string Cell(string text) => $"\"{text.Replace("\"", "\"\"")}\"";
    private static string View(string name, string filters, string slot = "") => $"View,{name},Mine,{Cell(filters)},[],true,1,{slot},\n";

    [Fact]
    public async Task Views_and_the_Home_rows_that_showed_them_arrive_as_playlists()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var user = new User { Username = "Old-copy-" + Guid.NewGuid().ToString("N"), Role = UserRole.Standard };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var home = JsonSerializer.Serialize(new
        {
            version = 1,
            home = new { version = 1, rows = new[] { new { id = "a", title = "Shelf", source = new { kind = "view", viewId = 7 }, presentation = "covers", previewCount = 12 }, new { id = "b", title = "Other", source = new { kind = "view", viewId = 8 }, presentation = "covers", previewCount = 12 } } },
            views = new Dictionary<string, string> { ["7"] = "Favorites", ["8"] = "By comment" }
        });
        var csv = Head
            + View("Favorites", "[{\"Field\":\"Favorite\",\"Operator\":\"Equals\",\"Value\":true}]", "1")
            + View("By comment", "[{\"Field\":\"Comment\",\"Operator\":\"Contains\",\"Value\":\"x\"}]")
            + $"CollectionPreferences,Collection experience v1,,,,,,,{Cell(home)}\n";

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var result = JsonSerializer.SerializeToElement(await scope.ServiceProvider.GetRequiredService<IGameImportExportService>().ImportFullDatabaseAsync(stream, user.Id));

        var list = await db.Playlists.AsNoTracking().SingleAsync(item => item.UserId == user.Id);
        Assert.Equal(("Favorites", true, true), (list.Name, list.IsAutomatic, list.Pinned));
        var row = Assert.Single((await scope.ServiceProvider.GetRequiredService<ICollectionService>().GetHomeAsync(user.Id)).Rows);
        Assert.Equal(("Shelf", "playlist", (int?)list.Id), (row.Title, row.Source.Kind, row.Source.PlaylistId));
        // The one that no playlist can express is kept and named, never dropped in silence.
        Assert.Equal("By comment", (await db.GameViews.AsNoTracking().SingleAsync(view => view.UserId == user.Id)).Name);
        Assert.Contains(result.GetProperty("errors").EnumerateArray(), warning => warning.GetString()!.Contains("By comment"));
    }
}
