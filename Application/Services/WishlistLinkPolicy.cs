using System.Text.RegularExpressions;
using GamesDatabase.Api.Contracts.Steam;
using GamesDatabase.Sources;

namespace GamesDatabase.Api.Application.Services;

/// <summary>Single rule for links returned by modules and restored from imports: https by default, other schemes only when enabled.</summary>
public sealed class WishlistLinkPolicy
{
    public const string HttpsScheme = "https";
    public const string ConfigurationKey = "Wishlist:Links:AllowedSchemes";
    private static readonly Regex IdPattern = new("^[a-z][a-z0-9-]{0,30}$", RegexOptions.CultureInvariant);
    private static readonly Regex SchemePattern = new("^[a-z][a-z0-9+.-]{1,23}$", RegexOptions.CultureInvariant);
    private static readonly Regex OpaquePattern = new("^([a-z][a-z0-9+.-]{1,23}):([A-Za-z0-9\\-._~:/?#\\[\\]@!$&()*+,;=%]+)$", RegexOptions.CultureInvariant);
    // Schemes that are forbidden even when listed in configuration.
    private static readonly HashSet<string> ForbiddenSchemes = new(StringComparer.Ordinal)
    {
        "http", "https", "file", "javascript", "data", "vbscript", "blob", "about", "content", "mailto",
        "tel", "ftp", "ftps", "ws", "wss", "view-source", "jar", "chrome", "resource", "ms-msdt",
        "search-ms", "shell", "ldap", "ldaps", "smb", "tftp", "gopher", "irc"
    };
    private readonly HashSet<string> configured = new(StringComparer.Ordinal);

    public WishlistLinkPolicy(IConfiguration configuration)
    {
        var section = configuration.GetSection(ConfigurationKey);
        var values = section.GetChildren().Select(child => child.Value).Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
        if (!string.IsNullOrWhiteSpace(section.Value))
            values.AddRange(section.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        foreach (var value in values)
        {
            var scheme = value!.Trim().ToLowerInvariant();
            if (scheme == HttpsScheme || !SchemePattern.IsMatch(scheme) || ForbiddenSchemes.Contains(scheme)) continue;
            configured.Add(scheme);
        }
    }

    public IReadOnlyList<string> AllowedSchemes => new[] { HttpsScheme }
        .Concat(configured.Order(StringComparer.Ordinal))
        .ToArray();

    public bool IsAllowedScheme(string? scheme) => scheme is not null &&
        (scheme == HttpsScheme || configured.Contains(scheme) && !ForbiddenSchemes.Contains(scheme));

    public static bool ValidHttps(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 2048 || value.Any(ch => ch <= 0x20 || ch == 0x7f)) return false;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Host.Length > 0;
    }

    private static bool TryOpaque(string? value, out string scheme)
    {
        scheme = string.Empty;
        if (string.IsNullOrEmpty(value) || value.Length > 2048 || value.Any(ch => ch <= 0x20 || ch == 0x7f)) return false;
        var match = OpaquePattern.Match(value);
        if (!match.Success) return false;
        scheme = match.Groups[1].Value;
        return true;
    }

    public bool ValidHref(string? value) =>
        ValidHttps(value) || TryOpaque(value, out var scheme) && !ForbiddenSchemes.Contains(scheme) && configured.Contains(scheme);

    /// <summary>For module results: a safe opaque link is valid even when its scheme is disabled, so it can be hidden instead of rejecting the module.</summary>
    public bool ValidModuleHref(string? value) =>
        ValidHttps(value) || TryOpaque(value, out var scheme) && !ForbiddenSchemes.Contains(scheme);

    public bool ValidModuleLink(WishlistSourceLink? link) => link is not null &&
        IdPattern.IsMatch(link.Id ?? string.Empty) &&
        ValidLabel(link.LabelEs) && ValidLabel(link.LabelEn) && ValidModuleHref(link.Href);

    public bool Valid(WishlistSourceLink? link) => link is not null &&
        IdPattern.IsMatch(link.Id ?? string.Empty) &&
        ValidLabel(link.LabelEs) && ValidLabel(link.LabelEn) && ValidHref(link.Href);

    public bool Valid(SteamWishlistSourceLink? link) => link is not null &&
        IdPattern.IsMatch(link.Id ?? string.Empty) &&
        ValidLabel(link.LabelEs) && ValidLabel(link.LabelEn) && ValidHref(link.Href);

    public bool ValidModuleLinks(IReadOnlyList<WishlistSourceLink>? links) => links is null ||
        links.Count <= 20 && links.All(ValidModuleLink) &&
        links.Select(link => link.Id).Distinct(StringComparer.Ordinal).Count() == links.Count;

    public WishlistSourceLink[]? FilterModuleLinks(IReadOnlyList<WishlistSourceLink>? links)
    {
        if (links is null) return null;
        var result = links
            .Where(link => ValidHref(link.Href))
            .Select(link => new WishlistSourceLink(link.Id, link.LabelEs.Trim(), link.LabelEn.Trim(), link.Href))
            .ToArray();
        return result.Length == 0 ? null : result;
    }

    public SteamWishlistSourceLink[]? Sanitize(IReadOnlyList<SteamWishlistSourceLink>? links)
    {
        if (links is null || links.Count > 20) return null;
        var result = new List<SteamWishlistSourceLink>();
        foreach (var link in links.Take(20))
        {
            if (!Valid(link) || result.Any(existing => existing.Id == link.Id)) continue;
            result.Add(new() { Id = link.Id, LabelEs = link.LabelEs.Trim(), LabelEn = link.LabelEn.Trim(), Href = link.Href });
        }
        return result.Count == 0 ? null : result.ToArray();
    }

    /// <summary>Imports may only restore https links; other links belong to server-side modules.</summary>
    public SteamWishlistSourceLink[]? SanitizeImported(IReadOnlyList<SteamWishlistSourceLink>? links)
    {
        if (links is null) return null;
        var result = new List<SteamWishlistSourceLink>();
        foreach (var link in links.Take(20))
        {
            if (link is null) continue;
            var id = link.Id ?? string.Empty;
            var labelEs = link.LabelEs?.Trim() ?? string.Empty;
            var labelEn = link.LabelEn?.Trim() ?? string.Empty;
            var href = link.Href ?? string.Empty;
            if (!IdPattern.IsMatch(id) || !ValidLabel(labelEs) || !ValidLabel(labelEn) ||
                !ValidHttps(href) || result.Any(existing => existing.Id == id)) continue;
            result.Add(new() { Id = id, LabelEs = labelEs, LabelEn = labelEn, Href = href });
        }
        return result.Count == 0 ? null : result.ToArray();
    }

    private static bool ValidLabel(string? value) => !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= 80;
}
