namespace GamesDatabase.Api.Contracts;

// Everything is mandatory except name. An explicit null end means open; an explicit null game, not linked.
public sealed record CompanionSessionBatchRequest(Guid CatalogId, List<CompanionSessionInput?>? Sessions);
public sealed record CompanionSessionInput(
    Guid SessionId, string? Source, string? SourceGameId,
    string? StartUtc, string? EndUtc, long DurationSeconds, int? GameId, string? Name = null);
public sealed record CompanionSessionBatchResponse(int Added, int Completed, int Unchanged, int Updated = 0);
