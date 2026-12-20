namespace GamesDatabase.Api.Application.Services.Steam;

public sealed class SteamStoreTransientException(int? retryAfterSeconds, int statusCode) : Exception
{
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
    public int StatusCode { get; } = statusCode;
}
