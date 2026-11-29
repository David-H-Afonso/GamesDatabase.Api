using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Common;

namespace GamesDatabase.Api.Application.Mapping;

public static class MappingExtensions
{
    public static GameDto ToDto(this Game game)
    {
        var manualCompletion = ManualGameCompletion.Level(game.IsManuallyCompleted, game.ManualCompletion, game.SteamAppId);
        return new GameDto
        {
            Id = game.Id,
            StatusId = game.StatusId,
            Name = game.Name,
            Developer = game.Developer,
            Grade = game.Grade,
            Critic = game.Critic,
            CriticProvider = game.CriticProvider,
            Story = game.Story,
            Completion = game.Completion,
            Score = game.Score,
            PlatformId = game.PlatformId,
            Released = game.Released,
            Started = game.Started,
            Finished = game.Finished,
            Comment = game.Comment,
            PlayWithIds = game.GamePlayWiths?.Select(gpw => gpw.PlayWithId).ToList() ?? new List<int>(),
            PlayedStatusId = game.PlayedStatusId,
            Logo = NormalizeImageUrl(game.Logo),
            Hero = NormalizeImageUrl(game.Hero),
            Cover = NormalizeImageUrl(game.Cover),
            IsCheaperByKey = game.IsCheaperByKey,
            KeyStoreUrl = game.KeyStoreUrl,
            Favorite = game.Favorite,
            IsSample = game.SampleBatchId != null,
            SampleArtworkKey = game.SampleArtworkKey,
            SteamAppId = game.SteamAppId,
            SteamPlaytimeForever = game.SteamPlaytimeForever,
            SteamPlaytime2Weeks = game.SteamPlaytime2Weeks,
            SteamLastSynced = game.SteamLastSynced.HasValue ? DateTime.SpecifyKind(game.SteamLastSynced.Value, DateTimeKind.Utc) : null,
            SteamCompletionPreserved = game.SteamCompletionPreserved,
            IsCompleted = game.IsManuallyCompleted || game.SteamCompletionPreserved,
            IsFullyCompleted = manualCompletion == ManualGameCompletion.Full,
            SteamFinishedSource = game.SteamFinishedSource,
            SteamFinishedLastValue = game.SteamFinishedLastValue,
            SteamFinishedSyncedAt = game.SteamFinishedSyncedAt.HasValue ? DateTime.SpecifyKind(game.SteamFinishedSyncedAt.Value, DateTimeKind.Utc) : null,
            SteamFinishedRejectedValue = game.SteamFinishedRejectedValue,
            SteamStartedRejectedValue = game.SteamStartedRejectedValue,
            ManualPlaytimeMinutes = game.ManualPlaytimeMinutes,
            ManualPlaytimeIsAdditive = game.ManualPlaytimeIsAdditive,
            IsManuallyCompleted = game.IsManuallyCompleted,
            ManualCompletion = manualCompletion,
            CreatedAt = DateTime.SpecifyKind(game.CreatedAt, DateTimeKind.Utc),
            UpdatedAt = DateTime.SpecifyKind(game.UpdatedAt, DateTimeKind.Utc),
            StatusName = game.Status?.Name,
            PlatformName = game.Platform?.Name,
            PlatformLogo = NormalizePlatformLogo(game.PlatformId ?? 0, game.Platform?.Logo),
            PlayWithNames = game.GamePlayWiths?.Select(gpw => gpw.PlayWith.Name).ToList() ?? new List<string>(),
            PlayedStatusName = game.PlayedStatus?.Name
        };
    }

    private static string? NormalizeImageUrl(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) ? null : value;

    private static string? NormalizePlatformLogo(int platformId, string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) ? $"/api/gameplatforms/{platformId}/logo" : value;

    public static Game ToEntity(this GameCreateDto dto)
    {
        var game = new Game
        {
            StatusId = dto.StatusId,
            Name = dto.Name,
            Developer = string.IsNullOrWhiteSpace(dto.Developer) ? null : dto.Developer.Trim(),
            Grade = dto.Grade,
            Critic = dto.Critic,
            CriticProvider = dto.CriticProvider,
            Story = dto.Story,
            Completion = dto.Completion,
            // Score se calcula automáticamente
            PlatformId = dto.PlatformId,
            Released = dto.Released,
            Started = dto.Started,
            Finished = dto.Finished,
            Comment = dto.Comment,
            PlayedStatusId = dto.PlayedStatusId,
            Logo = dto.Logo,
            Hero = dto.Hero,
            Cover = dto.Cover,
            IsCheaperByKey = dto.IsCheaperByKey,
            KeyStoreUrl = dto.KeyStoreUrl,
            Favorite = dto.Favorite ?? false,
            SteamAppId = dto.SteamAppId,
            ManualPlaytimeMinutes = GamesDatabase.Api.Common.GamePlaytime.NormalizeManual(dto.ManualPlaytimeMinutes),
            ManualPlaytimeIsAdditive = dto.ManualPlaytimeIsAdditive
        };
        ManualGameCompletion.Apply(game, dto.ManualCompletion, dto.IsManuallyCompleted);

        // Calcular el score automáticamente
        game.CalculateScore();

        return game;
    }

    public static void UpdateEntity(this Game entity, GameUpdateDto dto)
    {
        if (dto.StatusId.HasValue) entity.StatusId = dto.StatusId.Value;
        if (!string.IsNullOrEmpty(dto.Name)) entity.Name = dto.Name;
        if (dto.Grade.HasValue) entity.Grade = dto.Grade.Value;
        if (dto.Critic.HasValue) entity.Critic = dto.Critic.Value;
        entity.CriticProvider = dto.CriticProvider;
        if (dto.Story.HasValue) entity.Story = dto.Story.Value;
        if (dto.Completion.HasValue) entity.Completion = dto.Completion.Value;
        if (dto.PlatformId.HasValue) entity.PlatformId = dto.PlatformId.Value;
        if (dto.Released != null) entity.Released = dto.Released;
        if (dto.Started != null) entity.Started = dto.Started;
        if (dto.Finished != null) entity.Finished = dto.Finished;
        if (dto.Comment != null) entity.Comment = dto.Comment;
        if (dto.PlayedStatusId.HasValue) entity.PlayedStatusId = dto.PlayedStatusId.Value;
        if (dto.Logo != null) entity.Logo = dto.Logo;
        if (dto.Hero != null) entity.Hero = dto.Hero;
        if (dto.Cover != null) entity.Cover = dto.Cover;

        // Always update IsCheaperByKey if present in DTO (even if null, to allow clearing)
        entity.IsCheaperByKey = dto.IsCheaperByKey;
        if (dto.Favorite.HasValue) entity.Favorite = dto.Favorite.Value;

        if (dto.KeyStoreUrl != null) entity.KeyStoreUrl = dto.KeyStoreUrl;
        if (dto.SteamAppId.HasValue) entity.SteamAppId = dto.SteamAppId.Value;
        if (dto.ManualPlaytimeMinutes.HasValue) entity.ManualPlaytimeMinutes = GamesDatabase.Api.Common.GamePlaytime.NormalizeManual(dto.ManualPlaytimeMinutes.Value);
        if (dto.ManualPlaytimeIsAdditive.HasValue) entity.ManualPlaytimeIsAdditive = dto.ManualPlaytimeIsAdditive.Value;
        ManualGameCompletion.Apply(entity, dto.ManualCompletion, dto.IsManuallyCompleted);

        entity.CalculateScore();
    }

    public static GamePlatformDto ToDto(this GamePlatform platform)
    {
        return new GamePlatformDto
        {
            Id = platform.Id,
            Name = platform.Name,
            SortOrder = platform.SortOrder,
            IsActive = platform.IsActive,
            Color = platform.Color,
            Logo = NormalizePlatformLogo(platform.Id, platform.Logo)
        };
    }

    public static GameStatusDto ToDto(this GameStatus status)
    {
        return new GameStatusDto
        {
            Id = status.Id,
            Name = status.Name,
            SortOrder = status.SortOrder,
            IsActive = status.IsActive,
            Color = status.Color,
            IsDefault = status.IsDefault,
            StatusType = status.StatusType.ToString(),
            IsSpecialStatus = status.IsSpecialStatus
        };
    }

    public static SpecialStatusDto ToSpecialStatusDto(this GameStatus status)
    {
        return new SpecialStatusDto
        {
            Id = status.Id,
            Name = status.Name,
            StatusType = status.StatusType.ToString(),
            IsDefault = status.IsDefault,
            Color = status.Color
        };
    }

    public static GamePlayWithDto ToDto(this GamePlayWith playWith)
    {
        return new GamePlayWithDto
        {
            Id = playWith.Id,
            Name = playWith.Name,
            SortOrder = playWith.SortOrder,
            IsActive = playWith.IsActive,
            Color = playWith.Color
        };
    }

    public static GamePlayedStatusDto ToDto(this GamePlayedStatus playedStatus)
    {
        return new GamePlayedStatusDto
        {
            Id = playedStatus.Id,
            Name = playedStatus.Name,
            SortOrder = playedStatus.SortOrder,
            IsActive = playedStatus.IsActive,
            Color = playedStatus.Color
        };
    }

    public static GameReplayTypeDto ToDto(this GameReplayType replayType)
    {
        return new GameReplayTypeDto
        {
            Id = replayType.Id,
            Name = replayType.Name,
            SortOrder = replayType.SortOrder,
            IsActive = replayType.IsActive,
            Color = replayType.Color,
            IsDefault = replayType.IsDefault,
            ReplayType = replayType.ReplayType.ToString(),
            IsSpecialType = replayType.IsSpecialType
        };
    }

    public static GameReplayDto ToDto(this GameReplay replay)
    {
        return new GameReplayDto
        {
            Id = replay.Id,
            GameId = replay.GameId,
            ReplayTypeId = replay.ReplayTypeId,
            ReplayTypeName = replay.ReplayType?.Name,
            ReplayTypeColor = replay.ReplayType?.Color,
            Started = replay.Started,
            Finished = replay.Finished,
            Grade = replay.Grade,
            Notes = replay.Notes,
            Released = replay.Released,
            CreatedAt = replay.CreatedAt,
            UpdatedAt = replay.UpdatedAt
        };
    }

    public static GameHistoryEntryDto ToDto(this GameHistoryEntry entry)
    {
        return new GameHistoryEntryDto
        {
            Id = entry.Id,
            GameId = entry.GameId,
            GameName = entry.GameName,
            Field = entry.Field,
            OldValue = entry.OldValue,
            NewValue = entry.NewValue,
            Description = entry.Description,
            ActionType = entry.ActionType,
            ChangedAt = entry.ChangedAt
        };
    }
}
