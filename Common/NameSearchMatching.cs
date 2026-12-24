using System.Globalization;
using System.Text;
using System.Text.Json;
using GamesDatabase.Api.Contracts;
using Microsoft.Data.Sqlite;

namespace GamesDatabase.Api.Common;

/// <summary>Literal Unicode search shared by the SQL query paths and rule previews.</summary>
public static class NameSearchMatching
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string? Validate(NameSearchDto? search)
    {
        if (search is null) return null;
        if (search.Version != 1 || search.MatchMode is not ("any" or "all") || search.MatchType is not ("contains" or "exact")) return "Unsupported name-search contract.";
        if (search.IncludeTerms is null || search.ExcludeTerms is null || search.IncludeTerms.Count > 20 || search.ExcludeTerms.Count > 20) return "Use at most 20 included and 20 excluded terms.";
        if (search.IncludeTerms.Concat(search.ExcludeTerms).Any(term => term is null || term.Length > 250)) return "Search phrases must contain at most 250 characters.";
        return null;
    }

    public static NameSearchDto Read(string json)
    {
        if (json.Length > 16_000) throw new ArgumentException("Name-search configuration is too large.");
        var value = JsonSerializer.Deserialize<NameSearchDto>(json, JsonOptions) ?? throw new ArgumentException("Name search cannot be null.");
        var error = Validate(value);
        if (error is not null) throw new ArgumentException(error);
        return value;
    }

    public static string Serialize(NameSearchDto search) => JsonSerializer.Serialize(search, JsonOptions);

    public static string Normalize(string? value, bool caseSensitive = false, bool accentSensitive = false)
    {
        var normalized = (value ?? string.Empty).Normalize(NormalizationForm.FormC);
        if (!accentSensitive)
        {
            var builder = new StringBuilder();
            foreach (var rune in normalized.Normalize(NormalizationForm.FormD).EnumerateRunes())
            {
                var category = Rune.GetUnicodeCategory(rune);
                if (category is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)) builder.Append(rune);
            }
            normalized = builder.ToString();
        }
        return caseSensitive ? normalized : normalized.Replace("\u0130", "i\u0307", StringComparison.Ordinal).ToLowerInvariant();
    }

    /// <summary>
    /// For what a person types to find a game: "dragons dogma" finds "Dragon's Dogma" and "stalker"
    /// finds "S.T.A.L.K.E.R.". Saved rules and provider matching stay literal.
    /// </summary>
    public static string FoldPunctuation(string normalized)
    {
        // Most titles are words and single spaces: nothing to fold and nothing to allocate.
        if (IsPlain(normalized)) return normalized;
        var builder = new StringBuilder(normalized.Length);
        var word = 0;
        void Separate()
        {
            if (builder.Length > 0 && builder[^1] != ' ') builder.Append(' ');
            word = 0;
        }
        foreach (var rune in normalized.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune) || rune.Value is '+' or '#' or '&' || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
            {
                builder.Append(rune.ToString());
                word++;
            }
            // Apostrophes and quotes (U+2018-201F, primes, guillemets) sit inside or around a word.
            else if (rune.Value is 0x22 or 0x27 or 0x60 or 0xB4 or 0x2BC or (>= 0x2018 and <= 0x201F) or 0x2032 or 0xAB or 0xBB) continue;
            // So does the dot of an acronym.
            else if (rune.Value == '.' && word == 1 && char.IsLetter(builder[^1])) word = 0;
            // The middle dot separates title, comment and developer: a phrase never spans two fields.
            else if (rune.Value == 0xB7)
            {
                Separate();
                builder.Append("\u00B7 ");
            }
            else Separate();
        }
        return builder.ToString().Trim();
    }

    private static bool IsPlain(string text)
    {
        var space = true;
        foreach (var character in text)
        {
            if (char.IsLetterOrDigit(character)) space = false;
            else if (character == ' ' && !space) space = true;
            else return false;
        }
        return !space || text.Length == 0;
    }

    public static bool Matches(string? value, NameSearchDto search, bool ignorePunctuation = false)
    {
        string? folded = null;
        var normalized = Normalize(value, search.CaseSensitive, search.AccentSensitive);
        bool Hit(string term)
        {
            var phrase = Normalize(term.Trim(), search.CaseSensitive, search.AccentSensitive);
            bool Same(string text, string part) => search.MatchType == "exact" ? text == part : text.Contains(part, StringComparison.Ordinal);
            if (Same(normalized, phrase)) return true;
            if (!ignorePunctuation) return false;
            var loose = FoldPunctuation(phrase);
            return loose.Length > 0 && Same(folded ??= FoldPunctuation(normalized), loose);
        }
        var included = search.IncludeTerms.Where(term => !string.IsNullOrWhiteSpace(term)).Distinct(StringComparer.Ordinal).ToList();
        if (search.ExcludeTerms.Where(term => !string.IsNullOrWhiteSpace(term)).Any(Hit)) return false;
        return included.Count == 0 || (search.MatchMode == "all" ? included.All(Hit) : included.Any(Hit));
    }

    // Translated by EF; never evaluated as client-side filtering of whole collections.
    public static bool SqlMatch(string? value, string json) => Matches(value, Read(json));
    public static bool SqlSearch(string? value, string json) => Matches(value, Read(json), ignorePunctuation: true);

    public static void Register(SqliteConnection connection)
    {
        var parsed = new Dictionary<string, NameSearchDto>(StringComparer.Ordinal);
        NameSearchDto Parsed(string json)
        {
            if (parsed.TryGetValue(json, out var search)) return search;
            if (parsed.Count >= 32) parsed.Clear();
            return parsed[json] = Read(json);
        }
        connection.CreateFunction<string?, string, bool>("gdb_name_match", (value, json) => Matches(value, Parsed(json)), isDeterministic: true);
        connection.CreateFunction<string?, string, bool>("gdb_name_search", (value, json) => Matches(value, Parsed(json), ignorePunctuation: true), isDeterministic: true);
    }
}
