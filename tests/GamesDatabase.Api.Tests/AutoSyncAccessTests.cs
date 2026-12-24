using System.Net;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace GamesDatabase.Api.Tests;

/// <summary>Only the paths that are refused: an accepted call would start a real network copy.</summary>
public sealed class AutoSyncAccessTests : IDisposable
{
    private readonly GamesDatabaseApiFactory factory = new();

    public void Dispose() => factory.Dispose();

    private async Task<(int Status, string Body)> CallAsync(string? remote, string? headerKey = null, string query = "", string? forwarded = null)
    {
        await factory.EnsureSeededAsync();
        var token = await factory.CreateWebTokenAsync("HouseholdUserA");
        var response = await factory.Server.SendAsync(context =>
        {
            context.Request.Method = "POST";
            context.Request.Scheme = "http";
            context.Request.Host = new("localhost");
            context.Request.Path = "/api/export/auto-sync";
            context.Request.QueryString = new(query);
            context.Request.Headers.Authorization = $"Bearer {token}";
            context.Connection.RemoteIpAddress = remote is null ? null : IPAddress.Parse(remote);
            if (headerKey is not null) context.Request.Headers["X-Api-Key"] = headerKey;
            if (forwarded is not null) context.Request.Headers["X-Forwarded-For"] = forwarded;
        });
        using var reader = new StreamReader(response.Response.Body);
        return (response.Response.StatusCode, await reader.ReadToEndAsync());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("8.8.8.8", null)]
    [InlineData("172.17.0.1", "203.0.114.9")]
    [InlineData("172.17.0.1", "192.168.0.5, 8.8.8.8")]
    [InlineData("172.17.0.1", "unknown")]
    public async Task A_caller_outside_the_private_network_is_refused_even_with_a_local_Host(string? remote, string? forwarded) =>
        Assert.Equal(403, (await CallAsync(remote, "any", forwarded: forwarded)).Status);

    [Theory]
    [InlineData("127.0.0.1", null)]
    [InlineData("::ffff:192.168.0.20", null)]
    [InlineData("172.17.0.1", "192.168.0.20")]
    public async Task A_private_caller_still_needs_the_key(string remote, string? forwarded)
    {
        var (status, _) = await CallAsync(remote, "wrong", forwarded: forwarded);

        Assert.Equal(401, status);
    }

    [Fact]
    public async Task The_key_is_required_in_the_header_or_the_address()
    {
        Assert.Equal(401, (await CallAsync("127.0.0.1")).Status);
        Assert.Equal(401, (await CallAsync("127.0.0.1", query: "?apiKey=wrong")).Status);
    }
}
