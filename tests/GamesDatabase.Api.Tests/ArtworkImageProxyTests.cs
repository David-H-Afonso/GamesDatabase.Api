using System.Net;
using System.Net.Http.Headers;
using GamesDatabase.Api.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class ArtworkImageProxyTests
{
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return send(request, cancellationToken);
        }
    }

    private sealed class Clients(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) { Assert.Equal("game-artwork-proxy", name); return client; }
    }

    private static ArtworkImageProxyController Controller(HttpMessageHandler handler) => new(new Clients(new HttpClient(handler)), NullLogger<ArtworkImageProxyController>.Instance)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
    };

    private static HttpResponseMessage Image(byte[] bytes, string mediaType = "image/png") =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue(mediaType) } } };

    private static HttpResponseMessage StreamedImage(byte[] bytes)
    {
        var content = new StreamContent(new MemoryStream(bytes));
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        content.Headers.ContentLength = null;
        return new(HttpStatusCode.OK) { Content = content };
    }

    [Fact]
    public async Task Proxy_serves_validated_artwork_from_server_side_without_credentials_or_cookies()
    {
        var payload = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 };
        HttpRequestMessage? captured = null;
        var controller = Controller(new Handler((request, _) =>
        {
            captured = request;
            return Task.FromResult(Image(payload));
        }));

        var response = await controller.Get("https://cdn2.steamgriddb.com/icon/aaaaaaaa.png", default);

        var file = Assert.IsType<FileContentResult>(response);
        Assert.Equal(payload, file.FileContents);
        Assert.Equal("image/png", file.ContentType);
        Assert.Equal("public, max-age=86400", controller.Response.Headers.CacheControl.ToString());
        Assert.Equal("nosniff", controller.Response.Headers.XContentTypeOptions.ToString());
        Assert.NotNull(captured);
        Assert.Equal("https://cdn2.steamgriddb.com/icon/aaaaaaaa.png", captured!.RequestUri!.AbsoluteUri);
        Assert.Null(captured.Headers.Authorization);
        Assert.False(captured.Headers.Contains("Cookie"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://cdn2.steamgriddb.com/icon/aaaaaaaa.png")]
    [InlineData("https://cdn2.steamgriddb.com/icon/../../private.png")]
    [InlineData("https://cdn2.steamgriddb.com/icon/aaaaaaaa.png?token=1")]
    [InlineData("https://example.com/image.png")]
    [InlineData("https://gamesdb.launchbox-app.com/games/details/10")]
    public async Task Proxy_rejects_urls_outside_the_public_artwork_allowlist_without_upstream_requests(string? url)
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("Invalid URL must not be fetched."));

        var response = await Controller(handler).Get(url, default);

        Assert.IsType<BadRequestResult>(response);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Proxy_accepts_r2_launchbox_images_and_icon_media_types()
    {
        const string launchBox = "https://gamesdb-images.launchbox.gg/r2_33333333-3333-4333-8333-333333333333.png";
        var controller = Controller(new Handler((request, _) => Task.FromResult(Image([1, 2, 3], "image/vnd.microsoft.icon"))));

        var response = await controller.Get(launchBox, default);

        var file = Assert.IsType<FileContentResult>(response);
        Assert.Equal("image/vnd.microsoft.icon", file.ContentType);
    }

    [Fact]
    public async Task Proxy_maps_missing_unsupported_changed_and_oversized_upstream_responses_to_failures()
    {
        Assert.IsType<NotFoundResult>(await Controller(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))).Get("https://cdn2.steamgriddb.com/icon/aaaaaaaa.png", default));

        Assert.IsType<StatusCodeResult>(await Controller(new Handler((_, _) => Task.FromResult(Image("<html></html>"u8.ToArray(), "text/html")))).Get("https://cdn2.steamgriddb.com/icon/aaaaaaaa.png", default));

        Assert.IsType<StatusCodeResult>(await Controller(new Handler((_, _) =>
        {
            var moved = Image([1]);
            moved.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://cdn2.steamgriddb.com/icon/bbbbbbbb.png");
            return Task.FromResult(moved);
        })).Get("https://cdn2.steamgriddb.com/icon/aaaaaaaa.png", default));

        Assert.IsType<StatusCodeResult>(await Controller(new Handler((_, _) =>
        {
            var oversized = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) { Headers = { ContentType = new MediaTypeHeaderValue("image/png"), ContentLength = 8_000_001 } } };
            return Task.FromResult(oversized);
        })).Get("https://cdn2.steamgriddb.com/icon/aaaaaaaa.png", default));
    }

    [Fact]
    public async Task Proxy_rejects_streams_that_exceed_the_budget_and_maps_upstream_errors()
    {
        var oversized = await Controller(new Handler((_, _) => Task.FromResult(StreamedImage(new byte[8_000_001])))).Get("https://cdn2.steamgriddb.com/icon/aaaaaaaa.png", default);
        Assert.Equal(StatusCodes.Status502BadGateway, Assert.IsType<StatusCodeResult>(oversized).StatusCode);

        var failed = await Controller(new Handler((_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("blocked")))).Get("https://cdn2.steamgriddb.com/icon/aaaaaaaa.png", default);
        var timeout = await Controller(new Handler((_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout")))).Get("https://cdn2.steamgriddb.com/icon/aaaaaaaa.png", default);
        var brokenStream = await Controller(new Handler((_, _) => Task.FromException<HttpResponseMessage>(new IOException("reset")))).Get("https://cdn2.steamgriddb.com/icon/aaaaaaaa.png", default);
        var empty = await Controller(new Handler((_, _) => Task.FromResult(Image([])))).Get("https://cdn2.steamgriddb.com/icon/aaaaaaaa.png", default);
        Assert.Equal(StatusCodes.Status502BadGateway, Assert.IsType<StatusCodeResult>(failed).StatusCode);
        Assert.Equal(StatusCodes.Status502BadGateway, Assert.IsType<StatusCodeResult>(timeout).StatusCode);
        Assert.Equal(StatusCodes.Status502BadGateway, Assert.IsType<StatusCodeResult>(brokenStream).StatusCode);
        Assert.Equal(StatusCodes.Status502BadGateway, Assert.IsType<StatusCodeResult>(empty).StatusCode);
    }
}
