using System.Collections.Concurrent;
using GamesDatabase.Api.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace GamesDatabase.Api.Middleware;

public class ErrorHandlingMiddleware
{
    private const string RequestIdHeader = "X-Request-Id";
    private readonly ConcurrentDictionary<(string Route, string Outcome), DiagnosticLogThrottle> _requestLogs = new();
    private readonly RequestDelegate _next;
    private readonly ILogger<ErrorHandlingMiddleware> _logger;

    public ErrorHandlingMiddleware(RequestDelegate next, ILogger<ErrorHandlingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var forwarded = context.Request.Headers[RequestIdHeader];
        var requestId = forwarded.Count == 1 && forwarded[0] is { Length: 32 } id && id.All(Uri.IsHexDigit)
            ? id : ActivityTraceId.CreateRandom().ToHexString();
        context.TraceIdentifier = requestId;
        context.Response.Headers[RequestIdHeader] = requestId;
        var started = Stopwatch.GetTimestamp();
        Exception? failure = null;
        try
        {
            await _next(context);
        }
        catch (OperationCanceledException ex) when (context.RequestAborted.IsCancellationRequested)
        {
            failure = ex;
            // A superseded search or closed tab no longer needs a response.
            if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
        }
        catch (Exception ex)
        {
            failure = ex;
            if (context.Response.HasStarted || context.RequestAborted.IsCancellationRequested)
            {
                context.Abort();
                return;
            }
            await HandleExceptionAsync(context, ex);
        }
        finally
        {
            LogAnomaly(context, started, failure);
        }
    }

    private void LogAnomaly(HttpContext context, long started, Exception? failure)
    {
        var duration = Stopwatch.GetElapsedTime(started);
        var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "(unmatched)";
        var isLibrary = HttpMethods.IsGet(context.Request.Method) && route.Equals("api/games", StringComparison.OrdinalIgnoreCase);
        var aborted = context.RequestAborted.IsCancellationRequested;
        var cancelled = aborted && (failure is null || failure is OperationCanceledException);
        var status = cancelled ? StatusCodes.Status499ClientClosedRequest : context.Response.StatusCode;
        var failed = failure is not null && !cancelled || status >= 500;
        var slow = duration >= TimeSpan.FromSeconds(2);
        if (!failed && !slow && !(isLibrary && aborted)) return;

        var outcome = failed ? status == StatusCodes.Status503ServiceUnavailable ? "unavailable" : "failed" : aborted ? "cancelled" : "slow";
        // Route templates are finite; raw URLs or client-supplied values never become keys.
        if (!_requestLogs.GetOrAdd((route, outcome), static _ => new()).TryLog(out var suppressed)) return;
        var sqlite = failure as SqliteException ?? failure?.InnerException as SqliteException;
        var activity = Activity.Current;
        _logger.Log(failed && status != StatusCodes.Status503ServiceUnavailable ? LogLevel.Error : aborted ? LogLevel.Information : LogLevel.Warning,
            "HTTP {Outcome} on {Route}: {StatusCode} in {DurationMs} ms; request {RequestId}, library read {LibraryQuery}, stage {LibraryStage}, page size {PageSize}, count {CountMs} ms, page {PageMs} ms, error {FailureType}, SQLite code {SqliteErrorCode}, suppressed {SuppressedCount}",
            outcome, route, status, (long)duration.TotalMilliseconds, context.TraceIdentifier,
            activity?.GetTagItem("gdb.library.query"), activity?.GetTagItem("gdb.library.stage"), activity?.GetTagItem("gdb.library.page_size"), activity?.GetTagItem("gdb.library.count_ms"),
            activity?.GetTagItem("gdb.library.page_ms"), failure?.GetType().Name, sqlite?.SqliteErrorCode, suppressed);
    }

    private static async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        context.Response.ContentType = "application/json";

        var response = new ErrorResponse();

        switch (exception)
        {
            case DbUpdateException dbEx when dbEx.InnerException is SqliteException sqliteEx:
                response = HandleSqliteException(sqliteEx);
                break;

            case SqliteException sqliteEx:
                response = HandleSqliteException(sqliteEx);
                break;

            case DbUpdateException dbEx:
                response = new ErrorResponse
                {
                    StatusCode = (int)HttpStatusCode.BadRequest,
                    Message = "Error saving data",
                    Details = "Please verify the data is valid and no duplicates exist"
                };
                break;

            case ArgumentException argEx:
                response = new ErrorResponse
                {
                    StatusCode = (int)HttpStatusCode.BadRequest,
                    Message = "Invalid data",
                    Details = argEx.Message
                };
                break;

            case UnauthorizedAccessException:
                response = new ErrorResponse
                {
                    StatusCode = (int)HttpStatusCode.Unauthorized,
                    Message = "Unauthorized",
                    Details = "You do not have permission to perform this action"
                };
                break;

            case KeyNotFoundException:
                response = new ErrorResponse
                {
                    StatusCode = (int)HttpStatusCode.NotFound,
                    Message = "Resource not found",
                    Details = "The requested item does not exist"
                };
                break;

            default:
                response = new ErrorResponse
                {
                    StatusCode = (int)HttpStatusCode.InternalServerError,
                    Message = "Internal server error",
                    Details = "An unexpected error occurred. Please try again"
                };
                break;
        }

        context.Response.StatusCode = response.StatusCode;
        if (response.Code == "databaseBusy") context.Response.Headers.RetryAfter = "1";

        var jsonResponse = JsonSerializer.Serialize(response, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        await context.Response.WriteAsync(jsonResponse);
    }

    private static ErrorResponse HandleSqliteException(SqliteException sqliteEx)
    {
        return sqliteEx.SqliteErrorCode switch
        {
            5 or 6 => new ErrorResponse
            {
                StatusCode = (int)HttpStatusCode.ServiceUnavailable,
                Code = "databaseBusy",
                Message = "Database is busy",
                Details = "Another operation is writing data. Your request was not completed; try again shortly."
            },
            19 when sqliteEx.Message.Contains("UNIQUE constraint failed") => HandleUniqueConstraintError(sqliteEx.Message),
            19 when sqliteEx.Message.Contains("FOREIGN KEY constraint failed") => new ErrorResponse
            {
                StatusCode = (int)HttpStatusCode.BadRequest,
                Message = "Foreign key reference error",
                Details = $"Invalid foreign key value. Verify that StatusId, PlatformId, PlayWithId, and PlayedStatusId have valid values. Original error: {sqliteEx.Message}"
            },
            19 when sqliteEx.Message.Contains("NOT NULL constraint failed") => new ErrorResponse
            {
                StatusCode = (int)HttpStatusCode.BadRequest,
                Message = "Required field missing",
                Details = "Required data is missing to complete the operation"
            },
            _ => new ErrorResponse
            {
                StatusCode = (int)HttpStatusCode.BadRequest,
                Message = "Database error",
                Details = "Could not complete the operation. Please verify the data and try again"
            }
        };
    }

    private static ErrorResponse HandleUniqueConstraintError(string sqliteMessage)
    {
        var field = ExtractFieldFromUniqueConstraintMessage(sqliteMessage);
        var friendlyFieldName = GetFriendlyFieldName(field);

        return new ErrorResponse
        {
            StatusCode = (int)HttpStatusCode.Conflict,
            Message = $"An item with this {friendlyFieldName} already exists",
            Details = $"The {friendlyFieldName} must be unique. Please use a different {friendlyFieldName}."
        };
    }

    private static string ExtractFieldFromUniqueConstraintMessage(string message)
    {
        // Extract field name from "UNIQUE constraint failed: table.field"
        var parts = message.Split(':');
        if (parts.Length > 1)
        {
            var tableDotField = parts[1].Trim();
            var fieldParts = tableDotField.Split('.');
            if (fieldParts.Length > 1)
            {
                return fieldParts[1];
            }
        }
        return "field";
    }

    private static string GetFriendlyFieldName(string field)
    {
        return field.ToLower() switch
        {
            "name" => "name",
            "email" => "email",
            "username" => "username",
            "code" => "code",
            _ => "value"
        };
    }
}

public class ErrorResponse
{
    public int StatusCode { get; set; }
    public string? Code { get; set; }
    public string Message { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}
