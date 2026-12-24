using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services;

/// <summary>
/// Use instead of Include(game => game.Platform) when a read can return many games: a logo can be
/// hundreds of KB and a join repeats it on every row.
/// </summary>
internal static class PlatformAttachment
{
    /// <summary>
    /// Read-only (untracked) games only. Platforms carry just what GameDto reads; an embedded logo
    /// is reduced to its "data:image/" prefix, which the mapping turns into the logo route.
    /// </summary>
    public static async Task AttachPlatformsAsync(this GamesDbContext context, IReadOnlyCollection<Game> games)
    {
        var ids = games.Where(game => game.PlatformId.HasValue).Select(game => game.PlatformId!.Value).Distinct().ToList();
        if (ids.Count == 0) return;
        var platforms = await context.GamePlatforms.AsNoTracking().Where(platform => ids.Contains(platform.Id))
            .Select(platform => new GamePlatform
            {
                Id = platform.Id,
                Name = platform.Name,
                Logo = platform.Logo != null && EF.Functions.Like(platform.Logo, "data:image/%") ? "data:image/" : platform.Logo
            })
            .ToDictionaryAsync(platform => platform.Id);
        foreach (var game in games)
            if (game.PlatformId is { } id) game.Platform = platforms.GetValueOrDefault(id);
    }
}
