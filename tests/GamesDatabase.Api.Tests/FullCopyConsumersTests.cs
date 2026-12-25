using System.IO.Compression;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using GamesDatabase.Api.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static GamesDatabase.Api.Tests.FullBackupFixture;

namespace GamesDatabase.Api.Tests;

/// <summary>Everything else that reads the full copy, and restoring next to other accounts.</summary>
public sealed class FullCopyConsumersTests : IDisposable
{
    private readonly GamesDatabaseApiFactory factory = new();

    public void Dispose() => factory.Dispose();

    [Fact]
    public async Task Restoring_beside_another_account_leaves_it_exactly_as_it_was()
    {
        var source = await ClientAsync(factory, Source);
        await FillAsync(factory, Source);
        var copy = await source.GetByteArrayAsync("/api/DataExport/full");
        var other = await ClientAsync(factory, "Bystander");
        using var target = new GamesDatabaseApiFactory();
        var bystander = await ClientAsync(target, "Bystander");
        await FillAsync(target, "Bystander");
        // Someone else's account has its own Steam link; the fixture would give both the same one.
        await WithUserAsync(target, "Bystander", async (db, userId) =>
        {
            (await db.Users.SingleAsync(user => user.Id == userId)).SteamId = "76561190000000002";
            return await db.SaveChangesAsync();
        });
        var before = await DescribeAsync(target, "Bystander");
        var restored = await ClientAsync(target, "Restored");

        var response = await UploadAsync(restored, "/api/DataExport/full", copy);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(before, await DescribeAsync(target, "Bystander"));
        Assert.Equal(await DescribeAsync(factory, Source), await DescribeAsync(target, "Restored"));
    }

    [Fact]
    public async Task A_copy_saved_again_with_or_without_the_byte_order_mark_still_restores()
    {
        var source = await ClientAsync(factory, Source);
        await FillAsync(factory, Source);
        var copy = await source.GetByteArrayAsync("/api/DataExport/full");
        var text = Encoding.UTF8.GetString(copy).TrimStart('\uFEFF');

        foreach (var variant in new[] { Encoding.UTF8.GetBytes(text), [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text)] })
        {
            var response = await UploadAsync(source, "/api/DataExport/full", variant);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task The_full_copy_still_works_for_the_ZIP_and_the_selective_import()
    {
        var source = await ClientAsync(factory, Source);
        await FillAsync(factory, Source);
        var copy = await source.GetByteArrayAsync("/api/DataExport/full");
        var before = await DescribeAsync(factory, Source);

        var zip = await source.GetAsync("/api/export/zip?full=true");
        Assert.True(zip.IsSuccessStatusCode, await zip.Content.ReadAsStringAsync());
        using var archive = new ZipArchive(await zip.Content.ReadAsStreamAsync());
        Assert.NotEmpty(archive.Entries);

        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(copy), "csvFile", "copy.csv" },
            { new StringContent("{}"), "configJson" }
        };
        var selective = await source.PostAsync("/api/DataExport/selective-games-import", form);
        Assert.True(selective.IsSuccessStatusCode, await selective.Content.ReadAsStringAsync());
        // An import updates the date, recomputes the score and stores an empty cell as empty text.
        Assert.Equal(Comparable(before), Comparable(await DescribeAsync(factory, Source)));
    }

    [Fact]
    public async Task Two_games_with_the_same_title_each_get_their_own_folder_in_the_ZIP()
    {
        var client = await ClientAsync(factory, Source);
        await WithUserAsync(factory, Source, async (db, userId) =>
        {
            var status = db.GameStatuses.Add(new GameStatus { UserId = userId, Name = "Twin status" }).Entity;
            await db.SaveChangesAsync();
            db.Games.AddRange(new Game { UserId = userId, StatusId = status.Id, Name = "Twin", Comment = "FIRST_TWIN" },
                new Game { UserId = userId, StatusId = status.Id, Name = "Twin", Comment = "SECOND_TWIN" });
            var playlist = db.Playlists.Add(new Playlist { UserId = userId, Name = "Twins" }).Entity;
            return await db.SaveChangesAsync();
        });

        var zip = await client.GetAsync("/api/export/zip?full=true");

        Assert.True(zip.IsSuccessStatusCode, await zip.Content.ReadAsStringAsync());
        using var archive = new ZipArchive(await zip.Content.ReadAsStreamAsync());
        var infos = archive.Entries.Where(entry => entry.FullName.StartsWith("Games Database/Games/", StringComparison.Ordinal) && entry.Name == "info.json").ToList();
        Assert.Equal(2, infos.Select(entry => entry.FullName).Distinct().Count());
        var text = string.Concat(infos.Select(entry => { using var reader = new StreamReader(entry.Open()); return reader.ReadToEnd(); }));
        Assert.Contains("FIRST_TWIN", text);
        Assert.Contains("SECOND_TWIN", text);
    }

    private static List<string> Comparable(List<string> rows) => rows
        .Select(row => Regex.Replace(row, @"(UpdatedAt|Score)=[^|]*", "$1=").Replace("=null", "=")).Order(StringComparer.Ordinal).ToList();

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, string route, byte[] content)
    {
        using var form = new MultipartFormDataContent { { new ByteArrayContent(content), "csvFile", "copy.csv" } };
        return await client.PostImportAsync(route, form);
    }
}