using GamesDatabase.Api.Application.Services;
using Microsoft.EntityFrameworkCore;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Infrastructure.Diagnostics;
using GamesDatabase.Api.Infrastructure.Persistence;
using GamesDatabase.Api.Middleware;

var builder = WebApplication.CreateBuilder(args);
var isDesktopMode = string.Equals(Environment.GetEnvironmentVariable("GDB_DESKTOP"), "true", StringComparison.OrdinalIgnoreCase);

builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options =>
{
    options.UseUtcTimestamp = true;
    options.TimestampFormat = "O";
});
builder.Logging.AddDebug();

builder.LoadEnvironmentFile();
builder.ApplyEnvironmentOverrides();

builder.Services.BindConfigurationSections(builder.Configuration);
builder.Services.AddGamesDatabaseServices(builder.Environment, builder.Configuration);
builder.Services.AddGamesDatabaseDataProtection(builder.Configuration, isDesktopMode, builder.Environment);
builder.Services.AddGamesDatabasePersistence(builder.Configuration, builder.Environment);
builder.Services.AddGamesDatabaseCors(builder.Configuration, builder.Environment);
builder.Services.AddGamesDatabaseAuth(builder.Configuration, builder.Environment);
builder.Services.AddGamesDatabaseSwagger();
builder.Services.AddGamesDatabaseRateLimiting();
if (!builder.Environment.IsEnvironment("Testing")) builder.Services.AddHostedService<ProcessMemoryDiagnostics>();

var app = builder.Build();

// Only expose Swagger in development or desktop mode
// In production, Swagger reveals the full API surface to attackers.
if (app.Environment.IsDevelopment() || isDesktopMode)
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "Games Database API v1");
        c.RoutePrefix = "swagger";
    });
}

app.UseMiddleware<ErrorHandlingMiddleware>();

// Ensure database is created and seed default data
var dbHelper = new DatabaseStartupHelper();
using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
    var startupLogger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        // The integration fixture uses an empty isolated database; historical
        // migrations assume the original pre-migration schema already exists.
        if (app.Environment.IsEnvironment("Testing")) context.Database.EnsureCreated();
        else await DatabaseInitialization.InitializeAsync(context);
    }
    catch (Exception ex)
    {
        startupLogger.LogError(ex, "Migration failed. Attempting to continue — the column may already exist.");
    }

    try
    {
        dbHelper.EnsureCompatibilitySchema(context, startupLogger);
    }
    catch (Exception ex)
    {
        startupLogger.LogError(ex, "Schema repair failed - startup will continue, but some features may not work correctly.");
    }

    SqliteJournal.Apply(context, app.Configuration["DatabaseSettings:JournalMode"] ?? "WAL", startupLogger);

    try
    {
        await dbHelper.SeedDefaultDataAsync(context);
        await dbHelper.SeedMissingReplayTypesAsync(context);
        await ViewPlaylistConversion.RunAsync(context, startupLogger);
    }
    catch (Exception ex)
    {
        startupLogger.LogError(ex, "Seeding failed.");
        throw;
    }
}

// NOTE: UseHttpsRedirection is intentionally omitted.
// The container only listens on HTTP (ASPNETCORE_URLS=http://+:8080).
// Enabling it would cause the /health curl check to follow a redirect to an
// HTTPS port that doesn't exist, making the container permanently unhealthy.

// Game images are now served by ImageProxyController at /game-images.
// It resizes + converts to WebP on demand and disk-caches the result,
// so we no longer need the static-file middleware for that path.

if (app.Environment.IsDevelopment() || isDesktopMode)
{
    app.UseCors("AllowAll");
}
else
{
    app.UseCors("AllowSpecificOrigins");
}

// Keep the unfinished Companion surface unavailable before authentication or model binding.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/integrations/companion") &&
        !CompanionFeature.IsEnabled(context.RequestServices.GetRequiredService<IConfiguration>()))
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next();
});

app.UseWhen(context => context.Request.Path.StartsWithSegments("/api/integrations/companion"),
    branch => branch.UseRateLimiter());
app.UseAuthentication();
app.UseUserContext();
app.UseAuthorization();
app.UseWhen(context => !context.Request.Path.StartsWithSegments("/api/integrations/companion"),
    branch => branch.UseRateLimiter());

// Health check endpoint
app.MapGet("/health", () => Results.Ok(new
{
    status = "healthy",
    version = typeof(Program).Assembly.GetName().Version?.ToString(3),
    timestamp = DateTime.UtcNow
})).AllowAnonymous();

app.MapControllers();

if (args is [ImageCopyCommand.Name, var imageBaseUrl, .. var accounts])
{
    Environment.ExitCode = await ImageCopyCommand.RunAsync(app.Services, imageBaseUrl, accounts, Console.Out);
    return;
}

app.Run();

public partial class Program;
