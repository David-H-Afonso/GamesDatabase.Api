using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GamesDatabase.Api.Application.Services;

/// <summary>
/// Maintenance from the server: copies the images of the given accounts to the storage and then points
/// their addresses at it. The same two actions each person has in Administration, without signing in as them.
/// <c>dotnet GamesDatabase.Api.dll copy-images https://host 2 3</c>
/// </summary>
public static class ImageCopyCommand
{
    public const string Name = "copy-images";

    public static async Task<int> RunAsync(IServiceProvider services, string imageBaseUrl, IReadOnlyCollection<string> accounts, TextWriter output)
    {
        if (!Uri.TryCreate(imageBaseUrl, UriKind.Absolute, out var origin) || origin.Scheme is not ("http" or "https") || origin.PathAndQuery != "/"
            || accounts.Count == 0 || !accounts.All(account => int.TryParse(account, out var id) && id > 0))
        {
            await output.WriteLineAsync($"Usage: {Name} <https://host> <user id> [user id…]");
            return 2;
        }
        var failed = false;
        foreach (var userId in accounts.Select(int.Parse).Distinct())
        {
            using var scope = services.CreateScope();
            var provider = scope.ServiceProvider;
            if (!await provider.GetRequiredService<GamesDbContext>().Users.AnyAsync(user => user.Id == userId))
            {
                await output.WriteLineAsync($"User {userId}: not found");
                failed = true;
                continue;
            }
            var copy = await provider.GetRequiredService<INetworkSyncService>().SyncToNetworkAsync(userId, fullSync: true);
            if (!copy.Success)
            {
                await output.WriteLineAsync($"User {userId}: not copied ({copy.ErrorMessage}); addresses unchanged");
                failed = true;
                continue;
            }
            await output.WriteLineAsync($"User {userId}: {copy.GamesSynced} of {copy.TotalGames} games copied, {copy.ImagesSynced} images, {copy.ImagesFailed} failed");
            foreach (var image in copy.FailedImages) await output.WriteLineAsync($"  {image.Kind} \"{image.GameName}\": {string.Join(", ", image.ImageTypes)} ({image.Reason})");

            using var linking = services.CreateScope();
            var storage = linking.ServiceProvider.GetRequiredService<IOptions<NetworkSyncOptions>>().Value;
            var linked = await linking.ServiceProvider.GetRequiredService<IGameImportExportService>()
                .UpdateImageUrlsAsync(userId, imageBaseUrl, storage.NetworkPath, storage.ImageBaseUrl, storage.Username, storage.Password);
            await output.WriteLineAsync($"User {userId}: {linked.UpdatedGames} of {linked.TotalGames} games now point to {origin.Host}");
        }
        return failed ? 1 : 0;
    }
}
