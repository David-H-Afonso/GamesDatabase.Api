using System.Net.Http.Json;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

/// <summary>What is already on the share survives a write that fails.</summary>
public sealed class NetworkBackupFileSafetyTests : IDisposable
{
    private readonly NetworkShareFixture share = new();
    public void Dispose() => share.Dispose();

    [Fact]
    public async Task A_new_image_that_cannot_be_written_keeps_the_old_one()
    {
        var host = share.Start();
        var owner = await NetworkShareFixture.SeedAsync(host, "Keep", games: 1);
        (await owner.Client.PostAsJsonAsync("/api/export/sync-to-network", new { fullExport = true })).EnsureSuccessStatusCode();
        var folder = share.GamePath(owner);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            (await db.Games.SingleAsync(game => game.UserId == owner.Id)).Logo = "https://images.backup-fixture.invalid/Keep/new.jpg";
            await db.SaveChangesAsync();
        }
        var old = await File.ReadAllBytesAsync(Path.Combine(folder, "logo.png"));
        // A folder where the new file must go makes the write fail.
        Directory.CreateDirectory(Path.Combine(folder, "logo.jpg"));

        await owner.Client.PostAsJsonAsync("/api/export/sync-to-network", new { fullExport = false });

        Assert.True(File.Exists(Path.Combine(folder, "logo.png")), "the previous image was deleted");
        Assert.Equal(old, await File.ReadAllBytesAsync(Path.Combine(folder, "logo.png")));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }
}
