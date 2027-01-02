using System.Globalization;
using GamesDatabase.Api.Application.Mapping;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Application.Services.Steam;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services;

public sealed class PlaySessionService(GamesDbContext db)
{
    private async Task<List<PlaySessionMerger.Session>> Load(int userId, int? gameId, CancellationToken cancellationToken)
    {
        var records = await db.CompanionSessions.AsNoTracking()
            .Where(s => s.UserId == userId && s.GameId != null && s.Game!.UserId == userId && (gameId == null || s.GameId == gameId))
            .Select(s => new PlaySessionMerger.Record(s.UserId, s.GameId!.Value, s.Source, s.StartUnixSeconds, s.EndUnixSeconds, s.DurationSeconds))
            .ToListAsync(cancellationToken);
        return PlaySessionMerger.Merge(records);
    }

    private static DateTime Utc(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
    private static DateTime? Utc(long? seconds) => seconds.HasValue ? Utc(seconds.Value) : null;

    public async Task<GamePlaySessionsDto?> ForGame(int userId, int gameId, CancellationToken cancellationToken)
    {
        if (!await db.Games.AsNoTracking().AnyAsync(g => g.UserId == userId && g.Id == gameId, cancellationToken)) return null;
        var sessions = await Load(userId, gameId, cancellationToken);
        return new(sessions.Sum(s => s.Seconds), sessions.Select(s => new PlaySessionDto(
            Utc(s.Start), Utc(s.End), s.Seconds,
            s.Records.Select(r => new PlaySessionRecordDto(r.Source, Utc(r.Start), Utc(r.End), r.Seconds)).ToList())).ToList());
    }

    public async Task<CollectionPlaySessionsDto> ForMonth(int userId, int year, int month, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var all = await Load(userId, null, cancellationToken);
        DateTime Local(long seconds) => TimeZoneInfo.ConvertTimeFromUtc(Utc(seconds), zone);
        var selected = all.Select(s => new { Session = s, Date = Local(s.Start) })
            .Where(x => x.Date.Year == year && x.Date.Month == month).ToList();
        var ids = selected.Select(x => x.Session.GameId).Distinct().ToList();
        var entities = await db.Games.AsNoTracking().AsSplitQuery().Where(g => g.UserId == userId && ids.Contains(g.Id))
            .Include(g => g.Status).Include(g => g.PlayedStatus)
            .Include(g => g.GamePlayWiths).ThenInclude(mapping => mapping.PlayWith).ToListAsync(cancellationToken);
        await db.AttachPlatformsAsync(entities);
        var games = entities.Select(g => g.ToDto()).ToList();
        await SteamAchievementProgress.FillGamesAsync(db, games, userId);
        var byId = games.ToDictionary(g => g.Id);
        var longest = selected.OrderByDescending(x => x.Session.Seconds).ThenBy(x => x.Session.Start).FirstOrDefault();
        var byDay = selected.ToLookup(x => x.Date.Day, x => x.Session);
        var days = Enumerable.Range(1, DateTime.DaysInMonth(year, month)).Select(day =>
            new PlaySessionDayDto(new DateOnly(year, month, day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                byDay[day].Sum(s => s.Seconds),
                byDay[day].GroupBy(s => s.GameId).Select(game => new PlaySessionDayGameDto(game.Key, game.Sum(s => s.Seconds)))
                    .OrderByDescending(game => game.Seconds).ThenBy(game => byId[game.GameId].Name, StringComparer.OrdinalIgnoreCase).ToList())).ToList();
        return new(selected.Sum(x => x.Session.Seconds), selected.Select(x => x.Date.Day).Distinct().Count(), selected.Count,
            longest is null ? null : new(longest.Session.GameId, byId[longest.Session.GameId].Name, Utc(longest.Session.Start), longest.Session.Seconds),
            all.Count == 0 ? null : Local(all.Min(s => s.Start)).ToString("yyyy-MM", CultureInfo.InvariantCulture),
            days, selected.GroupBy(x => x.Session.GameId).Select(group => new PlaySessionGameDto(byId[group.Key], group.Sum(x => x.Session.Seconds), group.Count()))
                .OrderByDescending(g => g.Seconds).ThenBy(g => g.Game.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }
}
