using System.Net;
using GamesDatabase.Api.Application.Services;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class SteamWishlistReaderTests
{
    [Fact]
    public async Task Current_wishlist_api_is_used_on_legacy_redirect_and_resolves_ordered_names()
    {
        using var client = Client((request, _) => Task.FromResult(request.RequestUri!.Host == "store.steampowered.com"
            ? new HttpResponseMessage(HttpStatusCode.Found)
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri.AbsolutePath.Contains("GetWishlist")
                    ? """{"response":{"items":[{"appid":400,"priority":1},{"appid":620}]}}"""
                    : """{"response":{"store_items":[{"appid":400,"name":"Portal"},{"appid":620,"name":"Portal 2"}]}}""")
            }));

        var result = await new SteamWishlistReader(client).ReadAsync("76561198000000001");
        Assert.True(result.Complete);
        Assert.Collection(result.Items.OrderBy(item => item.Position),
            item => Assert.Equal(620, item.AppId), item => Assert.Equal(400, item.AppId));
    }

    [Fact]
    public async Task Missing_name_keeps_the_read_complete_and_art_comes_from_the_address_Steam_gives()
    {
        using var client = Client((request, _) => Task.FromResult(request.RequestUri!.Host == "store.steampowered.com"
            ? new HttpResponseMessage(HttpStatusCode.Found)
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri.AbsolutePath.Contains("GetWishlist")
                    ? """{"response":{"items":[{"appid":3717330,"priority":1},{"appid":999}]}}"""
                    : """{"response":{"store_items":[{"appid":3717330,"name":"Yakuza Kiwami","assets":{"asset_url_format":"steam/apps/3717330/${FILENAME}?t=17","header":"07bf/header.jpg"}},{"appid":999,"success":2}]}}""")
            }));

        var result = await new SteamWishlistReader(client).ReadAsync("76561198000000001");
        Assert.True(result.Complete);
        var items = result.Items.ToDictionary(item => item.AppId);
        Assert.Equal("https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/3717330/07bf/header.jpg?t=17", items[3717330].HeaderImageUrl);
        Assert.Equal("", items[999].Name);
        Assert.Equal("", items[999].HeaderImageUrl);
    }

    [Fact]
    public async Task Failed_details_keep_the_list_complete_and_leave_the_art_to_be_asked_again()
    {
        using var client = Client((request, _) => Task.FromResult(request.RequestUri!.Host == "store.steampowered.com"
            ? new HttpResponseMessage(HttpStatusCode.Found)
            : request.RequestUri.AbsolutePath.Contains("GetWishlist")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"response":{"items":[{"appid":620}]}}""") }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));

        var result = await new SteamWishlistReader(client).ReadAsync("76561198000000001");
        Assert.True(result.Complete);
        Assert.Null(Assert.Single(result.Items).HeaderImageUrl);
    }

    [Fact]
    public async Task Read_is_complete_only_after_a_successful_empty_terminal_page()
    {
        var client = Client((request, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.Query.EndsWith("p=0")
                ? """{"620":{"name":"Portal 2"},"400":{"name":"Portal"}}"""
                : "{}")
        }));

        var result = await new SteamWishlistReader(client).ReadAsync("76561198000000001");

        Assert.True(result.Complete);
        Assert.Equal("complete", result.Status);
        Assert.Equal(2, result.PagesRead);
        Assert.Collection(result.Items,
            item => { Assert.Equal(620, item.AppId); Assert.Equal(0, item.Position); },
            item => { Assert.Equal(400, item.AppId); Assert.Equal(1, item.Position); });
    }

    [Fact]
    public async Task Failed_later_page_returns_partial_items_and_never_complete()
    {
        var client = Client((request, _) => Task.FromResult(request.RequestUri!.Query.EndsWith("p=0")
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"620":{"name":"Portal 2"}}""") }
            : new HttpResponseMessage(HttpStatusCode.Forbidden)));

        var result = await new SteamWishlistReader(client).ReadAsync("76561198000000001");

        Assert.False(result.Complete);
        Assert.Equal("blocked", result.Status);
        Assert.Single(result.Items);
        Assert.Equal(1, result.PagesRead);
    }

    [Fact]
    public async Task Empty_first_page_is_unknown_and_does_not_confirm_an_empty_wishlist()
    {
        var empty = await new SteamWishlistReader(Client((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") })))
            .ReadAsync("76561198000000001");
        var failed = await new SteamWishlistReader(Client((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.Forbidden))))
            .ReadAsync("76561198000000001");

        Assert.False(empty.Complete);
        Assert.Equal("unknown", empty.Status);
        Assert.Empty(empty.Items);
        Assert.Equal("blocked", failed.Status);
        Assert.False(failed.Complete);
    }

    [Fact]
    public async Task Network_failure_after_first_page_preserves_partial_items()
    {
        var client = Client((request, _) => request.RequestUri!.Query.EndsWith("p=0")
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"620":{"name":"Portal 2"}}""") })
            : Task.FromException<HttpResponseMessage>(new HttpRequestException("network unavailable")));

        var result = await new SteamWishlistReader(client).ReadAsync("76561198000000001");

        Assert.False(result.Complete);
        Assert.Equal("partial", result.Status);
        Assert.Single(result.Items);
    }

    [Fact]
    public async Task Invalid_account_and_malformed_payload_are_not_complete()
    {
        var invalidAccount = await new SteamWishlistReader(Client((_, _) => throw new InvalidOperationException()))
            .ReadAsync("not-a-steamid");
        var malformed = await new SteamWishlistReader(Client((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"620":{"title":"No name"}}""") })))
            .ReadAsync("76561198000000001");

        Assert.Equal("failed", invalidAccount.Status);
        Assert.Equal("failed", malformed.Status);
        Assert.False(malformed.Complete);
    }

    private static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new StubHandler(send));

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
