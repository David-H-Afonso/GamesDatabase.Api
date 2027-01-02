using System.Security.Cryptography;
using System.Text;
using GamesDatabase.Api.Authentication;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class CompanionAuthorizationPolicyTests
{
    private const string Verifier = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~";
    private const string Redirect = "http://127.0.0.1:49152/oauth/callback";
    private static readonly string Challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));

    [Theory]
    [InlineData("http://127.0.0.1:1/oauth/callback", true)]
    [InlineData("http://127.0.0.1:65535/oauth/callback", true)]
    [InlineData("http://127.0.0.1:0/oauth/callback", false)]
    [InlineData("http://127.0.0.1:65536/oauth/callback", false)]
    [InlineData("http://127.0.0.1:049152/oauth/callback", false)]
    [InlineData("http://localhost:49152/oauth/callback", false)]
    [InlineData("http://127.0.0.2:49152/oauth/callback", false)]
    [InlineData("https://127.0.0.1:49152/oauth/callback", false)]
    [InlineData("http://127.0.0.1:49152/oauth/callback/", false)]
    [InlineData("http://127.0.0.1:49152/oauth/callback?x=1", false)]
    [InlineData("http://127.0.0.1:49152/oauth/callback#x", false)]
    [InlineData("http://user@127.0.0.1:49152/oauth/callback", false)]
    [InlineData("http://127.0.0.1:49152/oauth/callback\n", false)]
    public void Only_the_fixed_ipv4_loopback_callback_is_accepted(string redirect, bool expected) =>
        Assert.Equal(expected, CompanionAuthorizationPolicy.IsValidRedirect(redirect));

    [Fact]
    public void Request_requires_companion_client_session_scope_state_and_s256()
    {
        Assert.True(Valid("gdb-companion", "state", Challenge, "S256", "sessions.write"));
        Assert.False(Valid("household", "state", Challenge, "S256", "sessions.write"));
        Assert.False(Valid("gdb-companion", "", Challenge, "S256", "sessions.write"));
        Assert.False(Valid("gdb-companion", new string('s', 513), Challenge, "S256", "sessions.write"));
        Assert.False(Valid("gdb-companion", "state", Challenge, "plain", "sessions.write"));
        Assert.False(Valid("gdb-companion", "state", "bad", "S256", "sessions.write"));
        Assert.False(Valid("gdb-companion", "state", Challenge, "S256", "games.read"));
        Assert.False(Valid("gdb-companion", "state", Challenge, "S256", "sessions.write games.read"));
    }

    [Fact]
    public void Scopes_have_a_canonical_order()
    {
        Assert.Equal("sessions.write sessions.read catalog.match.read games.create",
            CompanionAuthorizationPolicy.NormalizeScopes("games.create catalog.match.read sessions.read sessions.write"));
    }

    [Fact]
    public void Exchange_binds_the_exact_redirect_and_pkce_verifier()
    {
        Assert.True(CompanionAuthorizationPolicy.IsValidExchange(Redirect, Redirect, Challenge, Verifier));
        Assert.False(CompanionAuthorizationPolicy.IsValidExchange(Redirect, "http://127.0.0.1:49153/oauth/callback", Challenge, Verifier));
        Assert.False(CompanionAuthorizationPolicy.IsValidExchange(Redirect, Redirect, Challenge, new string('x', 43)));
        Assert.False(CompanionAuthorizationPolicy.IsValidExchange(Redirect, Redirect, Challenge, "short"));
        Assert.False(CompanionAuthorizationPolicy.IsValidExchange("https://example.invalid", "https://example.invalid", Challenge, Verifier));
    }

    private static bool Valid(string client, string state, string challenge, string method, string scope) =>
        CompanionAuthorizationPolicy.IsValidRequest(client, Redirect, state, challenge, method, scope);
}
