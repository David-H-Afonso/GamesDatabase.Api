using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static GamesDatabase.Api.Tests.NetworkShareFixture;

namespace GamesDatabase.Api.Tests;

public sealed class NetworkSyncJobTests : IDisposable
{
    private const string Jobs = "/api/export/network-jobs";
    private readonly NetworkShareFixture share = new();
    public void Dispose() => share.Dispose();

    [Fact]
    public async Task A_slow_first_run_reports_progress_accepts_one_job_and_does_not_block_everyday_writes()
    {
        var host = share.Start();
        var owner = await SeedAsync(host, "Slow");
        share.Hold();

        var started = await StartAsync(owner);
        Assert.Equal(HttpStatusCode.Accepted, started.Status);
        await share.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var running = (await CurrentAsync(owner))!;
        Assert.Equal(("running", 3, 0), (running.State, running.TotalGames, running.ProcessedGames));

        var doubled = await StartAsync(owner);
        Assert.Equal(started.Job.Id, doubled.Job.Id);
        var synchronous = await owner.Client.PostAsJsonAsync("/api/export/sync-to-network", new { fullExport = false });
        Assert.Equal(HttpStatusCode.Conflict, synchronous.StatusCode);
        var created = await owner.Client.PostAsJsonAsync("/api/games", new { creationRequestId = Guid.NewGuid(), name = "Added during the backup", statusId = owner.StatusId });
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        Assert.True((await owner.Client.PatchAsJsonAsync($"/api/games/{id}/status", new { statusId = owner.StatusId })).IsSuccessStatusCode);

        share.Release();
        var done = await FinishedAsync(owner, started.Job.Id);
        Assert.Equal(("completed", 3, 3, (string?)null), (done.State, done.TotalGames, done.ProcessedGames, done.Error));
        Assert.Equal(3, done.Result!.Stats.GamesSynced);
        Assert.Equal(DateTimeKind.Utc, done.FinishedAt!.Value.Kind);
        Assert.Single(Directory.GetFiles(Path.Combine(share.Root, owner.Id.ToString(), "Backups"), "*.csv"));
    }

    [Fact]
    public async Task A_second_run_over_a_warm_share_downloads_nothing()
    {
        var host = share.Start();
        var owner = await SeedAsync(host, "Warm");
        await FinishedAsync(owner, (await StartAsync(owner)).Job.Id);
        var requests = share.MediaRequests;

        var second = await FinishedAsync(owner, (await StartAsync(owner, full: false)).Job.Id);

        Assert.Equal(("completed", 3, 0), (second.State, second.Result!.Stats.GamesSkipped, second.Result.Stats.ImagesSynced));
        Assert.Equal(requests, share.MediaRequests);
    }

    [Fact]
    public async Task Cancelling_stops_the_run_leaves_only_whole_files_and_allows_another()
    {
        var host = share.Start();
        var owner = await SeedAsync(host, "Cancel");
        share.Hold();
        var job = (await StartAsync(owner)).Job;
        await share.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        (await owner.Client.PostAsync($"{Jobs}/{job.Id}/cancel", null)).EnsureSuccessStatusCode();
        var cancelled = await FinishedAsync(owner, job.Id);

        Assert.Equal("cancelled", cancelled.State);
        Assert.Equal(1, share.MediaRequests);
        Assert.Empty(Directory.GetFiles(share.Root, "*.tmp", SearchOption.AllDirectories));
        share.Release();
        Assert.Equal("completed", (await FinishedAsync(owner, (await StartAsync(owner)).Job.Id)).State);
    }

    [Fact]
    public async Task Losing_the_share_fails_without_paths_in_the_answer_and_a_new_run_recovers()
    {
        var host = share.Start();
        var owner = await SeedAsync(host, "Lost");
        share.Hold();
        var job = (await StartAsync(owner)).Job;
        await share.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // A file where the share was: every further write fails, as with a dropped mount.
        Directory.Delete(share.Root, true);
        await File.WriteAllTextAsync(share.Root, "gone");
        share.Release();

        var failed = await FinishedAsync(owner, job.Id);
        var body = await owner.Client.GetStringAsync($"{Jobs}/{job.Id}");

        Assert.Equal(("failed", "networkSyncFailed"), (failed.State, failed.Error));
        Assert.DoesNotContain("gdb-share", body);
        File.Delete(share.Root);
        Directory.CreateDirectory(share.Root);
        Assert.Equal("completed", (await FinishedAsync(owner, (await StartAsync(owner)).Job.Id)).State);
    }

    [Fact]
    public async Task A_restart_reports_the_job_as_interrupted_and_does_not_run_it_again()
    {
        var first = share.Start();
        var owner = await SeedAsync(first, "Restart");
        share.Hold();
        var job = (await StartAsync(owner)).Job;
        await share.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        first.Dispose();
        var requests = share.MediaRequests;

        var second = share.Start();
        var client = second.CreateClient();
        using (var scope = second.Services.CreateScope())
            Authorize(second, client, await scope.ServiceProvider.GetRequiredService<GamesDbContext>().Users.AsNoTracking().SingleAsync(user => user.Id == owner.Id));
        var after = (await CurrentAsync(owner with { Client = client }))!;
        await Task.Delay(500);

        Assert.Equal((job.Id, "interrupted"), (after.Id, after.State));
        Assert.Equal(requests, share.MediaRequests);
    }

    [Fact]
    public async Task A_job_left_active_by_a_crash_is_interrupted_and_does_not_block_the_account()
    {
        var host = share.Start();
        var owner = await SeedAsync(host, "Crash");
        var stale = new NetworkSyncJob { UserId = owner.Id, ActiveUserId = owner.Id, State = "running" };
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            db.NetworkSyncJobs.Add(stale);
            await db.SaveChangesAsync();
        }

        var next = await StartAsync(owner);

        Assert.NotEqual(stale.Id, next.Job.Id);
        Assert.Equal("completed", (await FinishedAsync(owner, next.Job.Id)).State);
        using var check = host.Services.CreateScope();
        Assert.Equal("interrupted", (await check.ServiceProvider.GetRequiredService<GamesDbContext>().NetworkSyncJobs.AsNoTracking().SingleAsync(item => item.Id == stale.Id)).State);
    }

    [Fact]
    public async Task Jobs_belong_to_their_account_and_need_a_session()
    {
        var host = share.Start();
        var owner = await SeedAsync(host, "Mine");
        var other = await SeedAsync(host, "Theirs");
        share.Hold();
        var job = (await StartAsync(owner)).Job;
        await share.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(await CurrentAsync(other));
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"{Jobs}/{job.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.PostAsync($"{Jobs}/{job.Id}/cancel", null)).StatusCode);
        Assert.Equal("running", (await CurrentAsync(owner))!.State);
        var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"{Jobs}/current")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(Jobs, new { fullExport = true })).StatusCode);
        share.Release();
        Assert.Equal("completed", (await FinishedAsync(owner, job.Id)).State);
    }

    private static async Task<(HttpStatusCode Status, NetworkSyncJobDto Job)> StartAsync(Owner owner, bool full = true)
    {
        var response = await owner.Client.PostAsJsonAsync(Jobs, new { fullExport = full });
        response.EnsureSuccessStatusCode();
        return (response.StatusCode, (await response.Content.ReadFromJsonAsync<NetworkSyncCurrentJobResponse>())!.Job!);
    }

    private static async Task<NetworkSyncJobDto?> CurrentAsync(Owner owner) =>
        (await owner.Client.GetFromJsonAsync<NetworkSyncCurrentJobResponse>($"{Jobs}/current"))!.Job;

    private static async Task<NetworkSyncJobDto> FinishedAsync(Owner owner, Guid id)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            var job = (await owner.Client.GetFromJsonAsync<NetworkSyncCurrentJobResponse>($"{Jobs}/{id}", limit.Token))!.Job!;
            if (job.State is not ("queued" or "running")) return job;
            await Task.Delay(50, limit.Token);
        }
    }
}