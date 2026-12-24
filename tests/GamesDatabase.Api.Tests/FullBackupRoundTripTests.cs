using System.Net;
using System.Text;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static GamesDatabase.Api.Tests.FullBackupFixture;

namespace GamesDatabase.Api.Tests;

/// <summary>A full copy restored into an empty instance. Synthetic data only.</summary>
public sealed class FullBackupRoundTripTests : IAsyncLifetime
{
    private GamesDatabaseApiFactory source = null!;
    private GamesDatabaseApiFactory target = null!;
    private byte[] copy = [];
    private List<string> original = [];

    public async Task InitializeAsync()
    {
        source = new GamesDatabaseApiFactory();
        var owner = await ClientAsync(source, Source);
        await FillAsync(source, Source);
        original = await DescribeAsync(source, Source);
        copy = await owner.GetByteArrayAsync("/api/DataExport/full");
        target = new GamesDatabaseApiFactory();
    }

    public Task DisposeAsync()
    {
        source.Dispose();
        target.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task An_empty_instance_gets_back_every_row_column_and_relation()
    {
        var client = await ClientAsync(target, "Restored");

        var response = await ImportAsync(client, copy);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(original, await DescribeAsync(target, "Restored"));
    }

    [Fact]
    public async Task The_same_copy_twice_changes_nothing_the_second_time()
    {
        var client = await ClientAsync(target, "Restored");
        (await ImportAsync(client, copy)).EnsureSuccessStatusCode();
        var once = await DescribeAsync(target, "Restored");

        (await ImportAsync(client, copy)).EnsureSuccessStatusCode();

        Assert.Equal(once, await DescribeAsync(target, "Restored"));
    }

    [Fact]
    public async Task Restoring_over_the_source_account_changes_nothing()
    {
        (await ImportAsync(await ClientAsync(source, Source), copy)).EnsureSuccessStatusCode();

        Assert.Equal(original, await DescribeAsync(source, Source));
    }

    [Theory]
    [InlineData(0.05)]
    [InlineData(0.3)]
    [InlineData(0.6)]
    [InlineData(0.95)]
    [InlineData(0.999)]
    public async Task A_half_cut_file_is_rejected_and_writes_nothing(double fraction) =>
        await RejectedAsync(copy[..(int)(copy.Length * fraction)]);

    [Fact]
    public async Task A_file_cut_between_two_rows_is_rejected_and_writes_nothing()
    {
        var text = Encoding.UTF8.GetString(copy);
        await RejectedAsync(Encoding.UTF8.GetBytes(text[..(text.LastIndexOf("\nData,", StringComparison.Ordinal) + 1)]));
    }

    [Fact]
    public async Task An_altered_file_is_rejected_and_writes_nothing()
    {
        var text = Encoding.UTF8.GetString(copy);
        Assert.Contains("Folder", text);
        await RejectedAsync(Encoding.UTF8.GetBytes(text.Replace("Folder", "Fo1der")));
    }

    [Fact]
    public async Task A_file_that_is_not_a_copy_is_rejected_and_writes_nothing()
    {
        var noise = new byte[4096];
        new Random(7).NextBytes(noise);
        await RejectedAsync(noise);
        await RejectedAsync(Encoding.UTF8.GetBytes("Type,Name\n"));
        await RejectedAsync(Encoding.UTF8.GetBytes("Nothing,here\n1,2\n"));
    }

    private async Task RejectedAsync(byte[] file)
    {
        var client = await ClientAsync(target, "Restored");
        var before = await DescribeAsync(target, "Restored");

        var response = await ImportAsync(client, file);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, await DescribeAsync(target, "Restored"));
    }

    private static async Task<HttpResponseMessage> ImportAsync(HttpClient client, byte[] file)
    {
        using var form = new MultipartFormDataContent { { new ByteArrayContent(file), "csvFile", "copy.csv" } };
        return await client.PostImportAsync("/api/DataExport/full", form);
    }

    [Fact]
    public void Every_table_is_either_copied_or_left_out_on_purpose()
    {
        using var scope = source.Services.CreateScope();
        var tables = scope.ServiceProvider.GetRequiredService<GamesDbContext>().Model.GetEntityTypes().Select(type => type.ClrType).ToHashSet();
        Assert.Empty(tables.Except(Included).Except(Excluded.Keys).Select(type => type.Name));
    }
}
