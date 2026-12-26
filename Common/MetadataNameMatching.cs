using System.Globalization;
using System.Text;

namespace GamesDatabase.Api.Common;

/// <summary>Metadata identity matching only: cosmetic differences, not sequel/edition guessing.</summary>
public static class MetadataNameMatching
{
    public static string Normalize(string value)
    {
        var result = new StringBuilder();
        foreach (var rune in value.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            if (rune.Value is 0x00AE or 0x2122 or 0x00A9) continue;
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark) continue;
            if (Rune.IsLetterOrDigit(rune)) result.Append(Rune.ToLowerInvariant(rune));
            else if (rune.Value is not (0x0027 or 0x2019 or 0x2018)) result.Append(' ');
        }
        var words = result.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var joined = new List<string>();
        for (var index = 0; index < words.Length; index++)
        {
            // S.T.A.L.K.E.R. is one word. Two letters are not enough evidence of an acronym.
            var end = index;
            while (end < words.Length && words[end].Length == 1 && char.IsLetter(words[end][0])) end++;
            if (end - index < 3) { joined.Add(words[index]); continue; }
            joined.Add(string.Concat(words[index..end]));
            index = end - 1;
        }
        return string.Join(' ', joined);
    }

    public static T? Best<T>(IEnumerable<T> candidates, string name, Func<T, string> title) where T : class
    {
        var list = candidates.ToList();
        var exact = list.Where(candidate => NameSearchMatching.Matches(title(candidate), new() { IncludeTerms = [name], MatchType = "exact" })).ToList();
        if (exact.Count == 1) return exact[0];
        if (exact.Count > 1) return null;
        var normalized = Normalize(name);
        if (normalized.Length == 0) return null;
        var cosmetic = list.Where(candidate => Normalize(title(candidate)) == normalized).ToList();
        return cosmetic.Count == 1 ? cosmetic[0] : null;
    }
}
