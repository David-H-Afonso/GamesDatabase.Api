using System.Globalization;
using System.Text;
using CsvHelper;
using CsvHelper.Configuration;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Controllers;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GamesDatabase.Api.Application.Services.Backup;

/// <summary>
/// The only writer of the full CSV: download, ZIP, network backup and scheduled backup all use it.
/// A full copy carries the readable rows plus <see cref="AccountSnapshot"/>; a partial one only the
/// readable rows of the games changed since the last export. Both are sealed.
/// </summary>
public sealed class FullExportBuilder(GamesDbContext db, IOptions<ExportSettings> settings)
{
    public string Delimiter => settings.Value.CsvDelimiter;

    public async Task<byte[]> BuildAsync(int userId, bool changedOnly = false, CancellationToken token = default) =>
        (await BuildWithReportAsync(userId, changedOnly, token)).Content;

    /// <summary>The copy and every stored row it had to leave out because of a broken reference.</summary>
    public async Task<FullCopy> BuildWithReportAsync(int userId, bool changedOnly = false, CancellationToken token = default)
    {
        // One read snapshot: a game saved while the copy is written cannot appear half.
        if (db.Database.CurrentTransaction is not null) return await WriteAsync(userId, changedOnly, token);
        await db.Database.OpenConnectionAsync(token);
        try
        {
            await using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await db.Database.UseTransactionAsync(transaction, token);
            try { return await WriteAsync(userId, changedOnly, token); }
            finally { await db.Database.UseTransactionAsync(null, token); }
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private async Task<FullCopy> WriteAsync(int userId, bool changedOnly, CancellationToken token)
    {
        var allRecords = new List<FullExportModel>();
        var platforms = await db.GamePlatforms.Where(p => p.UserId == userId).OrderBy(p => p.SortOrder).ThenBy(p => EF.Functions.Collate(p.Name, "NOCASE")).ToListAsync(token);
        foreach (var p in platforms)
        {
            allRecords.Add(new FullExportModel { Type = "Platform", Name = p.Name, Color = p.Color, Logo = p.Logo ?? "", IsActive = p.IsActive.ToString(), SortOrder = p.SortOrder.ToString() });
        }
        var statuses = await db.GameStatuses.Where(s => s.UserId == userId).OrderBy(s => s.SortOrder).ThenBy(s => EF.Functions.Collate(s.Name, "NOCASE")).ToListAsync(token);
        foreach (var s in statuses)
        {
            allRecords.Add(new FullExportModel { Type = "Status", Name = s.Name, Color = s.Color, IsActive = s.IsActive.ToString(), SortOrder = s.SortOrder.ToString(), IsDefault = s.IsDefault.ToString(), StatusType = s.StatusType.ToString() });
        }
        var playWiths = await db.GamePlayWiths.Where(p => p.UserId == userId).OrderBy(p => p.SortOrder).ThenBy(p => EF.Functions.Collate(p.Name, "NOCASE")).ToListAsync(token);
        foreach (var p in playWiths)
        {
            allRecords.Add(new FullExportModel { Type = "PlayWith", Name = p.Name, Color = p.Color, IsActive = p.IsActive.ToString(), SortOrder = p.SortOrder.ToString() });
        }
        var playedStatuses = await db.GamePlayedStatuses.Where(p => p.UserId == userId).OrderBy(p => p.SortOrder).ThenBy(p => EF.Functions.Collate(p.Name, "NOCASE")).ToListAsync(token);
        foreach (var p in playedStatuses)
        {
            allRecords.Add(new FullExportModel { Type = "PlayedStatus", Name = p.Name, Color = p.Color, IsActive = p.IsActive.ToString(), SortOrder = p.SortOrder.ToString() });
        }
        var views = await db.GameViews.Where(v => v.UserId == userId).OrderBy(v => EF.Functions.Collate(v.Name, "NOCASE")).ToListAsync(token);
        foreach (var v in views)
        {
            allRecords.Add(GameViewArchive.Export(v));
        }

        var playlists = await db.Playlists
            .Where(playlist => playlist.UserId == userId)
            .Include(playlist => playlist.Items)
                .ThenInclude(item => item.Game)
            .OrderBy(playlist => playlist.SortOrder)
            .ThenBy(playlist => EF.Functions.Collate(playlist.Name, "NOCASE"))
            .ToListAsync(token);
        foreach (var playlist in playlists)
        {
            allRecords.Add(new FullExportModel
            {
                Type = "Playlist",
                Name = playlist.Name,
                Description = playlist.Description ?? "",
                PlaylistId = playlist.Id.ToString(CultureInfo.InvariantCulture),
                PlaylistName = playlist.Name,
                PlaylistHeroUrl = playlist.HeroUrl ?? "",
                PlaylistCoverUrl = playlist.CoverUrl ?? "",
                PlaylistLogoUrl = playlist.LogoUrl ?? "",
                PlaylistMaxLength = playlist.MaxLength?.ToString(CultureInfo.InvariantCulture) ?? "",
                SortOrder = playlist.SortOrder.ToString(CultureInfo.InvariantCulture)
            });

            foreach (var item in playlist.Items.OrderBy(item => item.Position).ThenBy(item => item.Id))
            {
                allRecords.Add(new FullExportModel
                {
                    Type = "PlaylistItem",
                    Name = item.Game.Name,
                    PlaylistId = playlist.Id.ToString(CultureInfo.InvariantCulture),
                    PlaylistName = playlist.Name,
                    GameId = item.GameId.ToString(CultureInfo.InvariantCulture),
                    Position = item.Position.ToString(CultureInfo.InvariantCulture)
                });
            }
        }

        var games = await db.Games
            .Where(g => g.UserId == userId && (!changedOnly || g.ModifiedSinceExport))
            .Include(g => g.Status)
            .Include(g => g.Platform)
            .Include(g => g.GamePlayWiths)
                .ThenInclude(gpw => gpw.PlayWith)
            .Include(g => g.PlayedStatus)
            .OrderBy(g => EF.Functions.Collate(g.Name, "NOCASE"))
            .ToListAsync(token);
        foreach (var g in games)
        {
            var playWithNames = g.GamePlayWiths != null && g.GamePlayWiths.Any()
                ? string.Join(", ", g.GamePlayWiths.Select(gpw => gpw.PlayWith.Name))
                : "";
            allRecords.Add(new FullExportModel
            {
                Type = "Game",
                Name = g.Name,
                Developer = g.Developer,
                GameId = g.Id.ToString(CultureInfo.InvariantCulture),
                Status = g.Status?.Name ?? "",
                Platform = g.Platform?.Name ?? "",
                PlayWith = playWithNames,
                PlayedStatus = g.PlayedStatus?.Name ?? "",
                Released = g.Released ?? "",
                Started = g.Started ?? "",
                Finished = g.Finished ?? "",
                Score = g.Score?.ToString() ?? "",
                Critic = g.Critic?.ToString() ?? "",
                CriticProvider = g.CriticProvider ?? "",
                Grade = g.Grade?.ToString() ?? "",
                Completion = g.Completion?.ToString() ?? "",
                Story = g.Story?.ToString() ?? "",
                Comment = g.Comment ?? "",
                Logo = g.Logo ?? "",
                Hero = g.Hero ?? "",
                Cover = g.Cover ?? "",
                IsCheaperByKey = g.IsCheaperByKey?.ToString() ?? "",
                KeyStoreUrl = g.KeyStoreUrl ?? "",
                Favorite = g.Favorite.ToString(),
                SteamAppId = g.SteamAppId?.ToString() ?? "",
                SteamPlaytimeForever = g.SteamPlaytimeForever?.ToString() ?? "",
                SteamPlaytime2Weeks = g.SteamPlaytime2Weeks?.ToString() ?? "",
                SteamLastSynced = g.SteamLastSynced?.ToString("O") ?? "",
                ManualPlaytimeMinutes = g.ManualPlaytimeMinutes?.ToString() ?? "",
                ManualPlaytimeIsAdditive = g.ManualPlaytimeIsAdditive.ToString(),
                IsManuallyCompleted = g.IsManuallyCompleted.ToString(),
                ManualCompletion = g.ManualCompletion,
                SteamCompletionPreserved = g.SteamCompletionPreserved.ToString()
            });
        }

        var replayTypes = await db.GameReplayTypes.Where(r => r.UserId == userId).OrderBy(r => r.SortOrder).ThenBy(r => EF.Functions.Collate(r.Name, "NOCASE")).ToListAsync(token);
        foreach (var rt in replayTypes)
        {
            allRecords.Add(new FullExportModel
            {
                Type = "ReplayType",
                Name = rt.Name,
                Color = rt.Color,
                IsActive = rt.IsActive.ToString(),
                SortOrder = rt.SortOrder.ToString(),
                IsDefault = rt.IsDefault.ToString(),
                StatusType = rt.ReplayType.ToString()
            });
        }

        var replays = await db.GameReplays
            .Where(r => r.UserId == userId && (!changedOnly || r.Game.ModifiedSinceExport))
            .Include(r => r.Game)
            .Include(r => r.ReplayType)
            .OrderBy(r => r.Game.Name)
            .ThenBy(r => r.CreatedAt)
            .ToListAsync(token);
        foreach (var r in replays)
        {
            allRecords.Add(new FullExportModel
            {
                Type = "Replay",
                Name = r.Game?.Name ?? "",
                GameId = r.GameId.ToString(CultureInfo.InvariantCulture),
                Status = r.ReplayType?.Name ?? "",
                Released = r.Released ?? "",
                Started = r.Started ?? "",
                Finished = r.Finished ?? "",
                Grade = r.Grade?.ToString() ?? "",
                Comment = r.Notes ?? ""
            });
        }

        var historyEntries = await db.GameHistoryEntries
            .Where(h => h.UserId == userId)
            .OrderBy(h => h.GameName)
            .ThenBy(h => h.ChangedAt)
            .ToListAsync(token);
        foreach (var h in historyEntries)
        {
            allRecords.Add(new FullExportModel
            {
                Type = "History",
                Name = h.GameName,
                GameId = h.GameId?.ToString(CultureInfo.InvariantCulture) ?? "",
                Status = h.ActionType,
                Started = h.ChangedAt.ToString("O"),
                HistoryField = h.Field,
                HistoryOldValue = h.OldValue ?? "",
                HistoryNewValue = h.NewValue ?? ""
            });
        }

        if (await CollectionPreferencesArchive.ExportAsync(db, userId, token) is { } preferences) allRecords.Add(preferences);

        var omitted = new List<string>();
        if (!changedOnly) allRecords.AddRange(await AccountSnapshot.ExportAsync(db, userId, token, omitted));

        using var memoryStream = new MemoryStream();
        using var writer = new StreamWriter(memoryStream, Encoding.UTF8);
        using var csv = new CsvWriter(writer, new CsvConfiguration(CultureInfo.InvariantCulture) { Delimiter = settings.Value.CsvDelimiter });
        await csv.WriteRecordsAsync(CopySeal.Seal(allRecords, omitted.Count), token);
        await writer.FlushAsync(token);
        return new(memoryStream.ToArray(), omitted);
    }
}

public sealed record FullCopy(byte[] Content, IReadOnlyList<string> Omitted);
