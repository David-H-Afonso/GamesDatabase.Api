using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace GamesDatabase.Api.Application.Services;

public sealed partial class SteamWishlistBrowserPairing(TimeProvider clock)
{
    private const int Capacity = 1024;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private readonly Dictionary<string, PendingPair> pending = new(StringComparer.Ordinal);
    private readonly object gate = new();

    private sealed record PendingPair(int Owner, string Challenge, DateTimeOffset ExpiresAt);

    public string? Start(int owner, string challenge)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            foreach (var key in pending.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
                pending.Remove(key);
            if (pending.Count >= Capacity) return null;

            var code = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            pending.Add(code, new(owner, challenge, now + Lifetime));
            return code;
        }
    }

    public int? Exchange(string code, string verifier)
    {
        lock (gate)
        {
            if (!pending.TryGetValue(code, out var pair)) return null;
            if (pair.ExpiresAt <= clock.GetUtcNow())
            {
                pending.Remove(code);
                return null;
            }
            if (!HouseholdIntegrationService.VerifyPkce(verifier, pair.Challenge)) return null;
            pending.Remove(code);
            return pair.Owner;
        }
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant)]
    internal static partial Regex CodePattern();

    [GeneratedRegex(@"\A[A-Za-z0-9._~-]{43,128}\z", RegexOptions.CultureInvariant)]
    internal static partial Regex VerifierPattern();
}
