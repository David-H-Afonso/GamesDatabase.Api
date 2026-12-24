using System.Data.Common;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SQLitePCL;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class LibraryReadTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private const int GameCount = 1200;

    [Fact]
    public async Task Closing_a_search_interrupts_running_SQL_and_the_next_search_still_works()
    {
        using var probe = new SearchProbe();
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<GamesDbContext>(options => options.AddInterceptors(probe))));
        using var client = host.CreateClient();
        await SeedLibraryAsync(host.Services, client);

        using var cancellation = new CancellationTokenSource();
        var firstSearch = client.GetAsync("/api/games?search=Slow%20fixture", cancellation.Token);
        try
        {
            await probe.StatementStarted.Task.WaitAsync(Limit);
            cancellation.Cancel();
            await probe.RequestCancelled.Task.WaitAsync(Limit);
        }
        finally
        {
            probe.ResumeStatement.Set();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstSearch);
        await probe.StatementInterrupted.Task.WaitAsync(Limit);
        Assert.InRange(probe.RowsVisited, 1, GameCount - 1);

        var fresh = await client.GetFromJsonAsync<PagedResult<GameDto>>("/api/games?search=Fresh%20fixture");
        Assert.Equal("Fresh fixture", Assert.Single(fresh!.Data).Name);
    }

    [Fact]
    public async Task Library_bounds_page_materialization_and_returns_correlatable_responses()
    {
        using var client = factory.CreateClient();
        await SeedLibraryAsync(factory.Services, client);
        const string requestId = "bf499502b8d4426b800a244e33cce64d";
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/games?pageSize=2147483647");
        request.Headers.Add("X-Request-Id", requestId);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        Assert.Equal(requestId, Assert.Single(response.Headers.GetValues("X-Request-Id")));
        var page = (await response.Content.ReadFromJsonAsync<PagedResult<GameDto>>())!;
        Assert.Equal(200, page.PageSize);
        Assert.Equal(200, page.Data.Count());
        Assert.Equal(GameCount + 2, page.TotalCount);
        Assert.True(page.HasNextPage);
    }

    private async Task SeedLibraryAsync(IServiceProvider services, HttpClient client)
    {
        var credential = await factory.CreateWebTokenAsync("HouseholdUserA");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var seed = await db.Games.SingleAsync(game => game.Id == factory.UserAGameId);
        if (await db.Games.AnyAsync(game => game.UserId == seed.UserId && game.Name == "Fresh fixture")) return;
        db.Games.AddRange(Enumerable.Range(1, GameCount).Select(index => new Game
        {
            UserId = seed.UserId,
            StatusId = seed.StatusId,
            Name = $"Slow fixture {index}"
        }));
        db.Games.Add(new Game { UserId = seed.UserId, StatusId = seed.StatusId, Name = "Fresh fixture" });
        await db.SaveChangesAsync();
    }

    private sealed class SearchProbe : DbCommandInterceptor, IDisposable
    {
        private int armed;
        private CancellationTokenRegistration registration;
        public int RowsVisited;
        public ManualResetEventSlim ResumeStatement { get; } = new();
        public TaskCompletionSource StatementStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RequestCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StatementInterrupted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("gdb_name_search", StringComparison.Ordinal) && Interlocked.Exchange(ref armed, 1) == 0)
            {
                registration = cancellationToken.Register(() => RequestCancelled.TrySetResult());
                ((SqliteConnection)command.Connection!).CreateFunction<string?, string, bool>("gdb_name_search", (value, json) =>
                {
                    if (Interlocked.Increment(ref RowsVisited) == 1)
                    {
                        StatementStarted.TrySetResult();
                        if (!ResumeStatement.Wait(Limit)) throw new TimeoutException("The synthetic query was never released.");
                    }
                    return NameSearchMatching.SqlSearch(value, json);
                });
            }
            return ValueTask.FromResult(result);
        }

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Exception is SqliteException { SqliteErrorCode: raw.SQLITE_INTERRUPT }) StatementInterrupted.TrySetResult();
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            registration.Dispose();
            ResumeStatement.Dispose();
        }
    }
}
