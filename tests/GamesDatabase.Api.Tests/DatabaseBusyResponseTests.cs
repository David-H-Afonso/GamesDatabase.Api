using System.Text.Json;
using GamesDatabase.Api.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class DatabaseBusyResponseTests
{
    [Theory]
    [InlineData(5, false)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    [InlineData(6, true)]
    public async Task Busy_locks_are_retryable_503_not_invalid_data_400_and_never_expose_internal_details(int code, bool wrapped)
    {
        var databaseError = new SqliteException("PRIVATE_FIXTURE_DB_PATH_AND_SQL", code);
        Exception error = wrapped ? new DbUpdateException("PRIVATE_FIXTURE_ENTITY_DETAIL", databaseError) : databaseError;
        var middleware = new ErrorHandlingMiddleware(_ => throw error, NullLogger<ErrorHandlingMiddleware>.Instance);
        var context = new DefaultHttpContext(); context.Response.Body = new MemoryStream(); await middleware.InvokeAsync(context);
        Assert.Equal(503, context.Response.StatusCode); Assert.Equal("1", context.Response.Headers.RetryAfter.ToString());
        context.Response.Body.Position = 0; var text = await new StreamReader(context.Response.Body).ReadToEndAsync(); using var json = JsonDocument.Parse(text); Assert.Equal("databaseBusy", json.RootElement.GetProperty("code").GetString()); Assert.DoesNotContain("PRIVATE_FIXTURE", text);
    }

    [Fact]
    public async Task Request_diagnostics_log_a_route_template_and_throttle_repeated_failures()
    {
        var logger = new RecordingLogger();
        var middleware = new ErrorHandlingMiddleware(_ => throw new InvalidOperationException("private error fixture"), logger);
        string? requestId = null;
        for (var index = 0; index < 3; index++)
        {
            var context = new DefaultHttpContext();
            context.Request.Path = "/game-images/private-artwork-fixture.png";
            context.Request.QueryString = new QueryString("?search=private-search-fixture");
            context.Request.Headers["X-Request-Id"] = "private header fixture";
            context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("game-images/{**imagePath}"), 0,
                EndpointMetadataCollection.Empty, "Image fixture"));
            using var responseBody = new MemoryStream();
            context.Response.Body = responseBody;
            await middleware.InvokeAsync(context);
            var header = context.Response.Headers["X-Request-Id"].ToString();
            Assert.Matches("^[0-9a-f]{32}$", header);
            Assert.Equal(500, context.Response.StatusCode);
            requestId ??= header;
        }

        var record = Assert.Single(logger.Records);
        Assert.Contains("game-images/{**imagePath}", record);
        Assert.Contains(requestId!, record);
        Assert.Contains("InvalidOperationException", record);
        Assert.DoesNotContain("private", record);
    }

    private sealed class RecordingLogger : ILogger<ErrorHandlingMiddleware>
    {
        public List<string> Records { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Records.Add(formatter(state, exception));
    }
}
