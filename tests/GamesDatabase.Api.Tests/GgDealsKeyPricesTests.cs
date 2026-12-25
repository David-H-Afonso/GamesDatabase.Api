using System.Net;
using GamesDatabase.Api.Application.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class GgDealsKeyPricesTests
{
    private const string Key = "test-only-key";

    internal sealed class Site(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Requests { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add(request.RequestUri!.ToString());
            return Task.FromResult(answer(request));
        }
    }

    private sealed class Lines : ILogger<GgDealsKeyPrices>
    {
        public List<string> Written { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) =>
            Written.Add(format(state, error) + error);
    }

    internal static GgDealsKeyPrices Reader(Site site, ILogger<GgDealsKeyPrices> log, string? key = Key) =>
        new(new ConfigurationBuilder().AddInMemoryCollection([new("GGDEALS_API_KEY", key)]).Build(), site, TimeProvider.System, log);

    internal static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Fact]
    public async Task Reads_prices_by_app_id_and_marks_unknown_games_as_looked_up()
    {
        var site = new Site(_ => Json("""
            {"success":true,"data":{
              "620":{"title":"A","url":"https://gg.deals/game/a/","prices":{"currentRetail":"5.99","currentKeyshops":"8.06","historicalRetail":"3.99","historicalKeyshops":null,"currency":"EUR"}},
              "730":null,
              "400":{"title":"B","url":"https://elsewhere.example/","prices":{"currentKeyshops":"1.00","currency":"EUR"}}}}
            """));
        var found = (await Reader(site, new Lines()).ReadAsync([620, 730, 400, 410], "ES", default))!;
        Assert.Contains("ids=620,730,400,410", Assert.Single(site.Requests));
        Assert.Contains("region=es", site.Requests[0]);
        Assert.Equal((806, 599, 399, null, "EUR"), (found[620].KeyshopMinor, found[620].StoreMinor, found[620].LowestStoreMinor, found[620].LowestKeyshopMinor, found[620].Currency));
        Assert.All(new[] { 730, 400, 410 }, id => Assert.Null(found[id].KeyshopMinor));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{}")]
    [InlineData(HttpStatusCode.TooManyRequests, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    public async Task A_failed_read_is_not_an_absence_and_never_logs_the_key(HttpStatusCode status, string body)
    {
        var log = new Lines();
        Assert.Null(await Reader(new Site(_ => new(status) { Content = new StringContent(body) }), log).ReadAsync([620], "ES", default));
        Assert.Null(await Reader(new Site(request => throw new HttpRequestException(request.RequestUri!.ToString())), log).ReadAsync([620], "ES", default));
        Assert.Equal(2, log.Written.Count);
        Assert.DoesNotContain(log.Written, line => line.Contains(Key));
    }

    [Theory]
    [InlineData(null, "ES", false)]
    [InlineData(" ", "ES", false)]
    [InlineData(Key, "JP", false)]
    [InlineData(Key, "ES", true)]
    public void Needs_a_key_and_a_known_market(string? key, string country, bool expected) =>
        Assert.Equal(expected, Reader(new Site(_ => Json("{}")), new Lines(), key).Supports(country));
}
