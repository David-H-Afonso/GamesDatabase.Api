using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace GamesDatabase.Api.Tests;

/// <summary>A real host with a synthetic share and a media server that the test can hold.</summary>
public sealed class NetworkShareFixture : IDisposable
{
    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }

    private readonly List<WebApplicationFactory<Program>> hosts = [];
    public GamesDatabaseApiFactory Factory { get; } = new();
    public string Root { get; } = Directory.CreateTempSubdirectory("gdb-share-").FullName;
    public TaskCompletionSource Entered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? hold;
    public int MediaRequests { get; private set; }

    public void Hold()
    {
        Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    public void Release() => hold?.TrySetResult();

    public WebApplicationFactory<Program> Start()
    {
        var host = Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NetworkSync:Enabled"] = "true",
                ["NetworkSync:NetworkPath"] = Root
            }));
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<NetworkSyncOptions>(options => { options.Enabled = true; options.NetworkPath = Root; });
                services.AddHttpClient(ExportMediaHttpClient.Name).ConfigurePrimaryHttpMessageHandler(() => new Transport(async (_, token) =>
                {
                    MediaRequests++;
                    Entered.TrySetResult();
                    if (hold is not null) await hold.Task.WaitAsync(token);
                    using var bitmap = new SKBitmap(8, 8);
                    using var image = SKImage.FromBitmap(bitmap);
                    using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } } };
                }));
            });
        });
        hosts.Add(host);
        return host;
    }

    public sealed record Owner(HttpClient Client, int Id, int StatusId, string Name);

    public static async Task<Owner> SeedAsync(WebApplicationFactory<Program> host, string label, int games = 3)
    {
        var client = host.CreateClient();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        await db.Database.EnsureCreatedAsync();
        var user = new User { Username = label, Role = UserRole.Standard };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var status = new GameStatus { UserId = user.Id, Name = label + " status" };
        db.GameStatuses.Add(status);
        await db.SaveChangesAsync();
        db.Games.AddRange(Enumerable.Range(1, games).Select(i => new Game { UserId = user.Id, StatusId = status.Id, Name = $"{label} game {i}", Logo = $"https://images.backup-fixture.invalid/{label}/{i}.png" }));
        await db.SaveChangesAsync();
        Authorize(host, client, user);
        return new(client, user.Id, status.Id, label);
    }

    public static void Authorize(WebApplicationFactory<Program> host, HttpClient client, User user)
    {
        using var scope = host.Services.CreateScope();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scope.ServiceProvider.GetRequiredService<IAuthService>().GenerateToken(user));
    }

    public string GamePath(Owner owner) => Directory.GetDirectories(Path.Combine(Root, owner.Id.ToString(), "Games")).Order(StringComparer.Ordinal).First();

    public void Dispose()
    {
        Release();
        foreach (var host in hosts) host.Dispose();
        Factory.Dispose();
        if (Directory.Exists(Root)) Directory.Delete(Root, true);
        else if (File.Exists(Root)) File.Delete(Root);
    }
}
