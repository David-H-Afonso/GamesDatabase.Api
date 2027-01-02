using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services;

public static class DefaultGameStatus
{
    public static async Task<GameStatus?> FindAsync(GamesDbContext db, int userId) =>
        await db.GameStatuses.FirstOrDefaultAsync(s => s.UserId == userId && s.StatusType == SpecialStatusType.NotFulfilled && s.IsDefault)
        ?? await db.GameStatuses.FirstOrDefaultAsync(s => s.UserId == userId);
}
