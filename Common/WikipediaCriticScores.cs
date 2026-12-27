using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GamesDatabase.Api.Common;

/// <summary>
/// Reads the Metacritic score of each platform from the reviews table of a Wikipedia article.
/// A score whose platform or edition is not stated plainly is left out: a missing score is better than another platform's.
/// </summary>
public static partial class WikipediaCriticScores
{
    public sealed record Score(int Value, string? Url);

    [GeneratedRegex(@"\{\{\s*(?:video[ _]game[ _](?:multiple[ _]|series[ _])?reviews|vgr|vg[ _]reviews)\s*(?=[|\n<])", RegexOptions.IgnoreCase)]
    private static partial Regex Table();
    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex Comment();
    [GeneratedRegex(@"<ref\b(?<attributes>[^>]*?)(?:/>|>(?<body>.*?)</ref\s*>)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Reference();
    [GeneratedRegex(@"name\s*=\s*(?:""(?<name>[^""]+)""|'(?<name>[^']+)'|(?<name>[^\s/>]+))", RegexOptions.IgnoreCase)]
    private static partial Regex ReferenceName();
    [GeneratedRegex(@"\{\{\s*(?:r|sfn|rp)\s*\|\s*(?<name>[^|{}]+)[^{}]*\}\}", RegexOptions.IgnoreCase)]
    private static partial Regex ShortReference();
    [GeneratedRegex(@"\{\{\s*(?:abbr|nowrap|small|tooltip)\s*\|(?<text>[^|{}]*)[^{}]*\}\}", RegexOptions.IgnoreCase)]
    private static partial Regex TextTemplate();
    [GeneratedRegex(@"\{\{[^{}]*\}\}")]
    private static partial Regex OtherTemplate();
    [GeneratedRegex(@"<br\s*/?\s*>|\n", RegexOptions.IgnoreCase)]
    private static partial Regex Line();
    [GeneratedRegex(@"</?(?:small|span|abbr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex Tag();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
    [GeneratedRegex(@"^(?:\(?(?<label>[^()\d][^():]*?|3DS|360)\)?\s*:?\s*)?(?<score>\d{1,3})\s*/\s*100(?:\s*\((?<label>[^()]+)\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex Entry();
    [GeneratedRegex(@"https?://(?:www\.)?metacritic\.com/game/(?<path>[a-z0-9!+_/-]+?)/?(?:\?platform=(?<platform>[a-z0-9-]+))?(?=[\s|}\]<?#]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Link();

    [GeneratedRegex(@"^\s*\|\s*platforms?\s*=.*?(?=^\s*\|\s*[a-z_ ]+=|^\s*\}\})", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex InfoboxPlatforms();
    [GeneratedRegex(@"PlayStation|PS\d|Xbox|Switch|Nintendo|Wii|iOS|iPad|Android|Stadia|Quest|DS\b|Vita|Dreamcast|Amiga|Arcade", RegexOptions.IgnoreCase)]
    private static partial Regex OtherPlatform();

    private static readonly Dictionary<string, string> Abbreviations = Names(
        ("PC", ["PC", "Win", "Windows"]),
        ("Switch", ["NS", "Switch", "Nintendo Switch"]),
        ("Switch 2", ["NS2", "Switch 2", "Nintendo Switch 2"]),
        ("PS5", ["PS5", "PlayStation 5"]),
        ("PS4", ["PS4", "PlayStation 4"]),
        ("PS3", ["PS3", "PlayStation 3"]),
        ("PlayStation 2", ["PS2"]),
        ("PSP", ["PSP"]),
        ("PlayStation Vita", ["VITA", "PSVITA", "PSV", "PS Vita"]),
        ("Xbox Series", ["XSXS", "XSX", "XBSX", "XBXS", "Xbox Series X", "Xbox Series X/S", "Xbox Series X|S", "Xbox Series"]),
        ("Xbox One", ["XONE", "XBO", "XB1", "Xbox One"]),
        ("Xbox 360", ["X360", "360", "Xbox 360"]),
        ("3DS", ["3DS", "Nintendo 3DS"]),
        ("Nintendo DS", ["DS", "NDS", "Nintendo DS"]),
        ("Wii U", ["WIIU", "Wii U"]),
        ("Wii", ["Wii"]),
        ("iOS", ["iOS"]));
    // Metacritic's own platform names, as they appear in the linked address.
    private static readonly Dictionary<string, string> LinkPlatforms = Names(
        ("PC", ["pc"]),
        ("Switch", ["nintendo-switch", "switch"]),
        ("Switch 2", ["nintendo-switch-2"]),
        ("PS5", ["playstation-5"]),
        ("PS4", ["playstation-4"]),
        ("PS3", ["playstation-3"]),
        ("PlayStation 2", ["playstation-2"]),
        ("Xbox Series", ["xbox-series-x"]),
        ("Xbox One", ["xbox-one"]),
        ("Xbox 360", ["xbox-360"]),
        ("Wii U", ["wii-u"]),
        ("Wii", ["wii"]),
        ("3DS", ["3ds"]),
        ("Nintendo DS", ["ds"]),
        ("PSP", ["psp"]),
        ("PlayStation Vita", ["playstation-vita"]),
        ("iOS", ["ios", "ios-iphoneipad"]));

    private static Dictionary<string, string> Names(params (string Platform, string[] Written)[] platforms) =>
        platforms.SelectMany(item => item.Written.Select(name => (name, item.Platform))).ToDictionary(item => item.name, item => item.Platform, StringComparer.OrdinalIgnoreCase);

    /// <summary>Scores by <see cref="MetadataEditionMatching.Platform"/> key. Empty when the article has none that can be trusted.</summary>
    public static Dictionary<string, Score> Read(string wikitext)
    {
        var scores = new Dictionary<string, Score>(StringComparer.Ordinal);
        var disputed = new HashSet<string>(StringComparer.Ordinal);
        var text = Comment().Replace(wikitext, "");
        var tables = Table().Matches(text);
        // The first table is the game itself; later ones are its expansions or remasters.
        if (tables.Count == 0) return scores;
        var body = TableBody(text, tables[0].Index, tables[0].Index + tables[0].Length);
        var named = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match reference in Reference().Matches(text))
            if (reference.Groups["body"] is { Success: true } content && ReferenceName().Match(reference.Groups["attributes"].Value) is { Success: true } name) named.TryAdd(name.Groups["name"].Value.Trim(), content.Value);
        var onlyOnPc = OnlyOnPc(text);
        foreach (var (key, value) in Parameters(body))
        {
            var suffix = key.StartsWith("MC_", StringComparison.OrdinalIgnoreCase) ? key[3..] : key.Equals("MC", StringComparison.OrdinalIgnoreCase) ? "" : null;
            if (suffix is null) continue;
            var references = new List<string>();
            // References keep their place, as they can contain line breaks of their own.
            var plain = Reference().Replace(value, match =>
            {
                references.Add(match.Groups["body"].Success ? match.Groups["body"].Value : ReferenceName().Match(match.Groups["attributes"].Value) is { Success: true } name ? named.GetValueOrDefault(name.Groups["name"].Value.Trim(), "") : "");
                return $"\u0001{references.Count - 1}\u0002";
            });
            plain = ShortReference().Replace(plain, match => { references.Add(named.GetValueOrDefault(match.Groups["name"].Value.Trim(), "")); return $"\u0001{references.Count - 1}\u0002"; });
            foreach (var line in Line().Split(plain))
            {
                var links = Regex.Matches(line, "\u0001(\\d+)\u0002").Select(match => references[int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)]).SelectMany(content => Link().Matches(content)).ToList();
                var entry = Entry().Match(Clean(Regex.Replace(line, "\u0001\\d+\u0002", "")));
                if (!entry.Success || !int.TryParse(entry.Groups["score"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var score) || score > 100) continue;
                var label = suffix.Length > 0 ? suffix : entry.Groups["label"].Success ? entry.Groups["label"].Value.Trim() : null;
                var linked = links.Select(LinkPlatform).OfType<string>().Distinct().ToList();
                var platforms = label is not null
                    ? label.Split([',', '&'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(part => Abbreviations.GetValueOrDefault(part)).ToList()
                    : linked.Count == 1 ? [linked[0]] : linked.Count == 0 && onlyOnPc ? ["PC"] : [];
                // One unknown word can be an edition or an expansion, so the whole line is left out.
                if (platforms.Count == 0 || platforms.Any(platform => platform is null)) continue;
                foreach (var platform in platforms.Select(platform => MetadataEditionMatching.Platform(platform!)))
                {
                    if (scores.TryGetValue(platform, out var known) && known.Value != score) { disputed.Add(platform); continue; }
                    scores.TryAdd(platform, new(score, Address(links, platform)));
                }
            }
        }
        foreach (var platform in disputed) scores.Remove(platform);
        return scores;
    }

    /// <summary>A score without a platform is only clear when the game never left the computer.</summary>
    private static bool OnlyOnPc(string text)
    {
        var platforms = InfoboxPlatforms().Matches(text);
        return platforms.Count == 1 && platforms[0].Value.Contains("Windows", StringComparison.OrdinalIgnoreCase) && !OtherPlatform().IsMatch(platforms[0].Value);
    }

    private static string Clean(string line)
    {
        for (var depth = 0; depth < 4 && line.Contains("{{", StringComparison.Ordinal); depth++) line = OtherTemplate().Replace(TextTemplate().Replace(line, "${text}"), "");
        return Whitespace().Replace(Tag().Replace(line, "").Replace("'''", "").Replace("''", "").Replace("&nbsp;", " "), " ").Trim(' ', '*', ',', ';');
    }

    private static string? LinkPlatform(Match link)
    {
        if (link.Groups["platform"].Success) return LinkPlatforms.GetValueOrDefault(link.Groups["platform"].Value);
        var first = link.Groups["path"].Value.Split('/');
        return first.Length > 1 ? LinkPlatforms.GetValueOrDefault(first[0]) : null;
    }

    private static string? Address(List<Match> links, string platform)
    {
        foreach (var link in links)
        {
            if (!link.Groups["platform"].Success || LinkPlatform(link) is not { } linked || MetadataEditionMatching.Platform(linked) != platform) continue;
            var slug = link.Groups["path"].Value.Split('/')[0].ToLowerInvariant();
            if (Regex.IsMatch(slug, "^[a-z0-9]+(?:-[a-z0-9]+)*$")) return $"https://www.metacritic.com/game/{slug}/critic-reviews/?platform={link.Groups["platform"].Value.ToLowerInvariant()}";
        }
        return null;
    }

    private static string TableBody(string text, int start, int content)
    {
        var depth = 0;
        for (var index = start; index < text.Length - 1; index++)
        {
            if (text[index] == '{' && text[index + 1] == '{') { depth++; index++; }
            else if (text[index] == '}' && text[index + 1] == '}') { if (--depth == 0) return text[content..index]; index++; }
        }
        // An unbalanced brace somewhere in the table must not hide its scores: read up to the next section.
        var section = text.IndexOf("\n==", content, StringComparison.Ordinal);
        return section > 0 ? text[content..section] : text[content..];
    }

    private static IEnumerable<(string Key, string Value)> Parameters(string body)
    {
        var depth = 0; var part = new StringBuilder(); var parts = new List<string>();
        for (var index = 0; index < body.Length; index++)
        {
            var pair = index + 1 < body.Length ? body.AsSpan(index, 2) : default;
            if (pair is "{{" or "[[" or "}}" or "]]") { depth += pair[0] is '{' or '[' ? 1 : -1; part.Append(pair); index++; }
            else if (body[index] == '|' && depth == 0) { parts.Add(part.ToString()); part.Clear(); }
            else part.Append(body[index]);
        }
        parts.Add(part.ToString());
        return parts.Select(value => value.Split('=', 2)).Where(value => value.Length == 2).Select(value => (value[0].Trim(), value[1].Trim()));
    }
}
