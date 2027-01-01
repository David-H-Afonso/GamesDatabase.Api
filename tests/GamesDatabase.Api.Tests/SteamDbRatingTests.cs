using System.Net;
using GamesDatabase.Api.Application.Services.Steam;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Contracts.Steam;
using GamesDatabase.Api.Infrastructure.Persistence;
using GamesDatabase.Api.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class SteamDbRatingTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public Uri? Address { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) { Address = request.RequestUri; return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) }); }
    }
    private sealed class Clients(HttpClient client) : IHttpClientFactory { public HttpClient CreateClient(string name) => client; }

    private async Task<SteamReviewSummaryDto?> Read(Handler handler)
    {
        await using var scope = factory.Services.CreateAsyncScope(); using var http = new HttpClient(handler);
        return await new SteamStoreService(new Clients(http), Options.Create(new SteamSettings()), scope.ServiceProvider.GetRequiredService<GamesDbContext>(), NullLogger<SteamStoreService>.Instance).GetReviewSummaryAsync(5711280);
    }

    [Theory]
    [InlineData(20, 90, 74)]
    [InlineData(255014, 98, 97)]
    [InlineData(10, 0, 24)]
    [InlineData(9, 100, null)]
    [InlineData(0, 0, null)]
    public void Rating_follows_the_published_formula_and_needs_ten_reviews(int reviews, int positive, int? expected) =>
        Assert.Equal(expected, new SteamReviewSummaryDto { ReviewCount = reviews, PercentPositive = positive }.SteamDbRating);

    [Fact]
    public async Task Review_figures_come_from_Steam()
    {
        var handler = new Handler(HttpStatusCode.OK, """{"response":{"store_items":[{"appid":5711280,"reviews":{"summary_filtered":{"review_count":20,"percent_positive":90}}}]}}""");
        Assert.Equal(74, (await Read(handler))!.SteamDbRating); Assert.Equal("api.steampowered.com", handler.Address!.Host);
    }

    [Theory]
    [InlineData("""{"response":{}}""")]
    [InlineData("""{"response":{"store_items":[{"appid":5711280}]}}""")]
    public async Task A_game_without_reviews_has_no_rating(string body) => Assert.Null(await Read(new(HttpStatusCode.OK, body)));

    [Fact]
    public async Task A_failure_of_Steam_is_not_reported_as_a_game_without_reviews() =>
        await Assert.ThrowsAsync<HttpRequestException>(() => Read(new(HttpStatusCode.BadGateway, "")));
}
