using System.Net;
using System.Net.Http.Json;
using GamesDatabase.Api.Application.Services.Steam;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class SteamStoreSearchTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class Clients(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    [Fact]
    public async Task Store_search_accepts_steam_metascores_as_string_or_number()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/api/storesearch/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        total = 4,
                        items = new object[]
                        {
                            new { type = "app", name = "String score", id = 100, metascore = "82", tiny_image = "https://cdn.test/100.jpg" },
                            new { type = "app", name = "Numeric score", id = 101, metascore = 87, tiny_image = "https://cdn.test/101.jpg",
                                price = new { final_formatted = "4,99€", discount_percent = 50, initial_formatted = "9,99€" } },
                            new { type = "app", name = "Zero score", id = 102, metascore = 0, tiny_image = "https://cdn.test/102.jpg" },
                            new { type = "app", name = "Empty score", id = 103, metascore = "", tiny_image = "https://cdn.test/103.jpg" }
                        }
                    })
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));
        var store = new SteamStoreService(
            new Clients(http),
            Options.Create(new SteamSettings()),
            scope.ServiceProvider.GetRequiredService<GamesDbContext>(),
            NullLogger<SteamStoreService>.Instance);

        var results = await store.SearchStoreAsync("Monster Hunter Stories");

        Assert.Equal([100, 101, 102, 103], results.Select(item => item.AppId));
        Assert.Equal([82, 87, null, null], results.Select(item => item.Metascore));
        Assert.Equal("4,99€", results[1].Price);
        Assert.Equal(50, results[1].DiscountPercent);
        Assert.Equal("9,99€", results[1].OriginalPrice);
        Assert.Equal("https://cdn.test/101.jpg", results[1].LogoUrl);
    }
}
