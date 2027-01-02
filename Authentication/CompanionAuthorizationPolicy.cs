using System.Text.RegularExpressions;
using GamesDatabase.Api.Application.Services;

namespace GamesDatabase.Api.Authentication;

// This policy is not an authorization endpoint. A caller must still authenticate the
// user, obtain consent, persist a single-use code and enforce the resulting grant.
public static partial class CompanionAuthorizationPolicy
{
    public const string ClientId = "gdb-companion";
    public const string SessionScope = "sessions.write";
    public const string SessionReadScope = "sessions.read";
    public const string CatalogReadScope = "catalog.match.read";
    public const string GamesCreateScope = "games.create";
    public const string CallbackPath = "/oauth/callback";

    public static bool IsValidRequest(
        string? clientId, string? redirectUri, string? state,
        string? codeChallenge, string? codeChallengeMethod, string? scope)
    {
        return string.Equals(clientId, ClientId, StringComparison.Ordinal)
            && IsValidRedirect(redirectUri)
            && !string.IsNullOrWhiteSpace(state) && state.Length <= 512
            && string.Equals(codeChallengeMethod, "S256", StringComparison.Ordinal)
            && codeChallenge is not null && ChallengePattern().IsMatch(codeChallenge)
            && NormalizeScopes(scope) is not null;
    }

    public static string? NormalizeScopes(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope) || scope.Length > 128) return null;
        var values = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var allowed = new[] { SessionScope, SessionReadScope, CatalogReadScope, GamesCreateScope };
        if (values.Length == 0 || values.Distinct(StringComparer.Ordinal).Count() != values.Length
            || values.Any(value => !allowed.Contains(value, StringComparer.Ordinal))) return null;
        return string.Join(' ', allowed.Where(value => values.Contains(value, StringComparer.Ordinal)));
    }

    public static bool IsValidRedirect(string? redirectUri)
    {
        if (redirectUri is null || redirectUri.Length > 128)
            return false;

        var match = RedirectPattern().Match(redirectUri);
        return match.Success
            && int.TryParse(match.Groups[1].Value, out var port)
            && port is > 0 and <= 65535;
    }

    public static bool IsValidExchange(
        string? authorizedRedirect, string? exchangeRedirect,
        string? challenge, string? verifier)
    {
        return IsValidRedirect(authorizedRedirect)
            && string.Equals(authorizedRedirect, exchangeRedirect, StringComparison.Ordinal)
            && challenge is not null && ChallengePattern().IsMatch(challenge)
            && verifier is not null && VerifierPattern().IsMatch(verifier)
            && HouseholdIntegrationService.VerifyPkce(verifier, challenge);
    }

    [GeneratedRegex(@"\Ahttp://127\.0\.0\.1:([1-9][0-9]{0,4})/oauth/callback\z", RegexOptions.CultureInvariant)]
    private static partial Regex RedirectPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChallengePattern();

    [GeneratedRegex(@"\A[A-Za-z0-9._~-]{43,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VerifierPattern();
}
