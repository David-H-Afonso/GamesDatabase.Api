using System.Text.Json.Serialization;

namespace GamesDatabase.Api.Contracts;

public sealed record PlaySessionRecordDto(string Source, DateTime StartUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? EndUtc, long Seconds);
public sealed record PlaySessionDto(DateTime StartUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? EndUtc, long Seconds, List<PlaySessionRecordDto> Records);
public sealed record GamePlaySessionsDto(long TotalSeconds, List<PlaySessionDto> Sessions);
public sealed record PlaySessionDayDto(string Day, long Seconds, List<PlaySessionDayGameDto> Games);
public sealed record PlaySessionDayGameDto(int GameId, long Seconds);
public sealed record PlaySessionGameDto(GameDto Game, long Seconds, int Sessions);
public sealed record LongestPlaySessionDto(int GameId, string GameName, DateTime StartUtc, long Seconds);
public sealed record CollectionPlaySessionsDto(long TotalSeconds, int PlayedDays, int SessionCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] LongestPlaySessionDto? Longest,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? FirstMonth,
    List<PlaySessionDayDto> Days, List<PlaySessionGameDto> Games);
