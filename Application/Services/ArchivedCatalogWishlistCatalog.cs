using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CsvHelper;
using CsvHelper.Configuration;
using GamesDatabase.Api.Contracts.Steam;

namespace GamesDatabase.Api.Application.Services;

public sealed class ArchivedCatalogWishlistCatalog(IConfiguration configuration, TimeProvider clock,
    ILogger<ArchivedCatalogWishlistCatalog> logger)
{
    private const string DefaultDirectory = @"\\192.168.0.32\4tb\hdd\ArchivedCatalog-ArchiveLink-List\current";
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(36);
    private static readonly Regex ArchiveSuffix = new(
        @"\s*[,–—-]\s*(?:v(?:er(?:sion)?\.?)?\s*(?:patch\s+)?\d|build\s+#?\d|update\s+\d)|\s*,\s*\d+(?:\.\d+)+(?:-rc\d+)?\s*$|\s+v\d+(?:\.\d+)+(?=\s+\+)|\s+\+\s+(?:(?:all|\d+)\s+)?(?:dlcs?(?:/bonuses)?|bonuses|bonus content|bonus soundtrack|crackfix(?:\s+\+\s+savefix)?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex EditionSuffix = new(
        @"\s*(?:[:–—]|\s-\s)\s*(?<edition>(?:royal|complete|(?:digital |super )?deluxe|ultimate|gold|premium|explorer|radnet|supporter(?:['’]s)?|legacy|definitive|enhanced|standard|game of the year)\s+edition)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // What Steam adds to the name of the same game. Definitive, Enhanced and Legendary are often a different one.
    private static readonly Regex SteamEdition = new(
        @"\s*(?:[:–—]|\s-\s)?\s*\b(?:(?:royal|complete|(?:digital |super )?deluxe|ultimate|gold|premium|legacy|standard|game of the year|reloaded)\s+edition|reloaded|the final cut)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // "Shinkansen 0 | 新幹線 0号": the same name again in another script.
    private static readonly Regex TranslatedName = new(@"\s*\|[^|a-zA-Z]*$", RegexOptions.CultureInvariant);
    private static readonly Regex Separator = new(@"\s*:\s+|\s+[–—-]\s+", RegexOptions.CultureInvariant);
    private static readonly Regex Emulated = new(@"\bswitch\b.*\bemulators?\b|\b(?:ryujinx|yuzu)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LatinMarks = new(@"(?<=[a-zA-Z]\p{Mn}*)\p{Mn}", RegexOptions.CultureInvariant);
    private static readonly Regex PartNumber = new(@"(?<= )\d{1,2} (?=\D)", RegexOptions.CultureInvariant);
    private static readonly Regex Words = new(@"[\p{L}\p{N}]+|[+&]", RegexOptions.CultureInvariant);
    private static readonly Regex SlugPattern = new(@"\A(?:[a-z0-9_-]|%[89a-f][0-9a-f])+\z", RegexOptions.CultureInvariant);
    private static readonly Regex ArchiveLinkPattern = new(
        @"\Aarchivelink:\?xt=urn:archiveid:(?<hash>[a-fA-F0-9]{40}|[A-Za-z2-7]{32})(?:&[!-~]*)?\z", RegexOptions.CultureInvariant);
    private readonly string? directory = configuration["Wishlist:ArchivedCatalog:Directory"]
        ?? (OperatingSystem.IsWindows() ? DefaultDirectory : null);
    private readonly bool enabled = configuration.GetValue("Wishlist:ArchivedCatalog:Enabled", true);
    private readonly object cacheLock = new();
    private Task<Index?>? loading;
    private bool readTimedOut;
    private Index? cached;
    private DateTimeOffset checkAfter;

    public bool Enabled => enabled && !string.IsNullOrWhiteSpace(directory);

    private sealed record CatalogVersion(long RunId, DateTimeOffset Generated, DateTimeOffset Started,
        DateTimeOffset Finished, int WithVariant, int WithoutVariant);
    private sealed record Row(string Url, string Variant, string? Edition, SteamWishlistArchiveDetails? Details,
        bool Emulated);
    private sealed record FileStamp(long Length, DateTime WrittenAt);
    private sealed record Index(CatalogVersion Version, FileStamp Csv, Titles Titles);

    private sealed class Titles
    {
        /// <summary>Names that identify a archive on their own.</summary>
        public Dictionary<string, List<Row>> Exact { get; } = new(StringComparer.Ordinal);
        /// <summary>The game inside a archive listed by its edition, used when no archive has that name.</summary>
        public Dictionary<string, List<Row>> Editions { get; } = new(StringComparer.Ordinal);
        /// <summary>What comes before a subtitle: enough to ask, not to decide.</summary>
        public HashSet<string> Leads { get; } = new(StringComparer.Ordinal);
        /// <summary>Collections published as one archive per part.</summary>
        public Dictionary<string, int> Parts { get; } = new(StringComparer.Ordinal);
    }

    public async Task<(SteamWishlistBrowserObservation? Observation, string? Coverage)> FindAsync(
        string title, CancellationToken token, bool exactTitle = false, int? releaseYear = null)
    {
        if (!Enabled) return (null, null);
        Task<Index?> refresh;
        lock (cacheLock)
        {
            if (readTimedOut) return (null, null);
            if (clock.GetUtcNow() < checkAfter) refresh = Task.FromResult(cached);
            else refresh = loading ??= Task.Run(Refresh);
        }

        Index? index;
        try { index = await refresh.WaitAsync(TimeSpan.FromSeconds(8), token); }
        catch (TimeoutException)
        {
            lock (cacheLock)
            {
                if (loading == refresh) readTimedOut = true;
            }
            return (null, null);
        }
        if (index is null || !Fresh(index.Version.Generated)) return (null, null);
        var matches = Matches(index.Titles, title, exactTitle ? null : releaseYear, related: !exactTitle);
        if (matches is null)
            return (null, !exactTitle && MayBeListed(index.Titles, title) ? "catalogNeedsReview" : "catalogNoCandidate");
        if (matches.Count != 1) return (null, "catalogNeedsReview");
        var row = matches[0];
        if (exactTitle && (!index.Titles.Exact.TryGetValue(ExactTitleKey(title), out var exact) ||
            exact.Count != 1 || exact[0] != row)) return (null, "catalogNeedsReview");
        return (new SteamWishlistBrowserObservation
        {
            Status = "ok",
            SourceUrl = row.Url,
            Edition = row.Edition,
            ArchiveDetails = row.Details,
            Variant = row.Variant,
            CheckedAt = index.Version.Generated.UtcDateTime,
            CatalogSource = "archivedcatalogDaily"
        }, null);
    }

    private static List<Row>? Matches(Titles titles, string title, int? releaseYear, bool related)
    {
        var name = TranslatedName.Replace(title, "");
        var key = Normalize(name);
        // "Resident Evil 4 (2023)" is not the 2005 game that shares its name.
        if (releaseYear is { } year && (titles.Exact.GetValueOrDefault($"{key} {year}")
            ?? titles.Editions.GetValueOrDefault($"{key} {year}")) is { } dated) return dated;
        if (titles.Exact.GetValueOrDefault(key) is { } exact) return Native(exact);
        if (!related) return null;
        var baseName = SteamEdition.Replace(name, "");
        var baseKey = Normalize(baseName);
        return Native(titles.Editions.GetValueOrDefault(key)
            ?? (baseKey.Length == 0 ? null : titles.Exact.GetValueOrDefault(baseKey) ?? titles.Editions.GetValueOrDefault(baseKey)));
    }

    /// <summary>The PC version when the console one is also listed with an emulator.</summary>
    private static List<Row>? Native(List<Row>? rows)
    {
        if (rows is not { Count: > 1 }) return rows;
        var native = rows.Where(row => !row.Emulated).ToList();
        return native.Count > 0 ? native : rows;
    }

    /// <summary>A name close enough that saying "no archive" could be wrong.</summary>
    private static bool MayBeListed(Titles titles, string title)
    {
        var name = TranslatedName.Replace(title, "");
        var key = Normalize(name);
        return titles.Leads.Contains(key) || titles.Parts.GetValueOrDefault(key) > 1 ||
            Leads(name).Any(titles.Exact.ContainsKey);
    }

    private static IEnumerable<string> Leads(string title) => Separator.Matches(title)
        .Select(match => Normalize(title[..match.Index])).Where(key => key.Length > 0);

    private Index? Refresh()
    {
        Index? index = null;
        try
        {
            // The small GDB export first; the full catalog covers a script version that does not publish it.
            index = Load("gdb-status.json", "gdb.csv") ?? Load("status.json", "games.csv");
        }
        finally
        {
            lock (cacheLock)
            {
                cached = index;
                checkAfter = clock.GetUtcNow().AddMinutes(index is null ? 1 : 5);
                readTimedOut = false;
                loading = null;
            }
        }
        return index;
    }

    private Index? Load(string statusName, string csvName)
    {
        try
        {
            var status = Path.Combine(directory!, statusName);
            if (statusName == "gdb-status.json" && !File.Exists(status)) return null;
            var csv = Path.Combine(directory!, csvName);
            var version = ReadVersion(status);
            var stamp = Stat(csv);
            return cached?.Version == version && cached.Csv == stamp
                ? cached : ReadIndex(version, stamp, status, csv);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException
            or ArgumentException or NotSupportedException or JsonException or CsvHelperException or OverflowException)
        {
            logger.LogWarning("Local ArchivedCatalog catalog {File} unavailable ({FailureType}); browser fallback remains available",
                csvName, error.GetType().Name);
            return null;
        }
    }

    private bool Fresh(DateTimeOffset generated)
    {
        var age = clock.GetUtcNow() - generated;
        return age >= TimeSpan.FromMinutes(-5) && age <= MaxAge;
    }

    private static FileStamp Stat(string path)
    {
        var file = new FileInfo(path);
        return new(file.Length, file.LastWriteTimeUtc);
    }

    private CatalogVersion ReadVersion(string path)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is <= 0 or > 32_768) throw new InvalidDataException();
        using var document = JsonDocument.Parse(file);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("estado", out var state) ||
            state.ValueKind != JsonValueKind.String || state.GetString() != "ok" ||
            !root.TryGetProperty("variant_lista_disponible", out var variant) || variant.ValueKind != JsonValueKind.True ||
            !root.TryGetProperty("errores", out var errors) || errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() != 0)
            throw new InvalidDataException();
        var generated = Timestamp(root, "generado");
        var started = Timestamp(root, "inicio");
        var finished = Timestamp(root, "fin");
        var count = Integer(root, "juegos_activos");
        var with = Integer(root, "variant_si");
        var without = Integer(root, "variant_no");
        var runId = Integer(root, "run_id");
        if (!Fresh(generated) || Timestamp(root, "ultimo_exito_completo") != finished ||
            started > finished || finished != generated || count is <= 0 or > 100_000 || runId <= 0 ||
            with < 0 || without != count - with || Integer(root, "variant_desconocido") != 0 ||
            Integer(root, "variant_lista_count") < with)
            throw new InvalidDataException();
        return new(runId, generated, started, finished, with, without);
    }

    private static int Integer(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number : throw new InvalidDataException();

    private static DateTimeOffset Timestamp(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var timestamp)
            ? timestamp : throw new InvalidDataException();

    private Index ReadIndex(CatalogVersion version, FileStamp stamp, string status, string path)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is <= 0 or > 256_000_000) throw new InvalidDataException();
        using var reader = new StreamReader(file, new UTF8Encoding(false, true));
        using var csv = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            DetectColumnCountChanges = true,
            MaxFieldSize = 4_000_000
        });
        if (!csv.Read() || !csv.ReadHeader() || csv.HeaderRecord is not { } header ||
            !header.SequenceEqual(["Juego", "Variant", "Slug", "URL", "Primera vez", "Última vez", "Detalles ArchivedCatalog (JSON)"]))
            throw new InvalidDataException();

        var titles = new Titles();
        var slugs = new HashSet<string>(StringComparer.Ordinal);
        var withCount = 0;
        var withoutCount = 0;
        while (csv.Read())
        {
            var title = csv.GetField(0)!;
            var variant = csv.GetField(1) switch { "Sí" => "with", "No" => "without", _ => throw new InvalidDataException() };
            var slug = csv.GetField(2)!;
            var url = csv.GetField(3)!;
            if (string.IsNullOrWhiteSpace(title) || title.Length > 500 || !SlugPattern.IsMatch(slug) ||
                url.Length > 500 || url != $"https://archived-source.invalid/{slug}/" || !slugs.Add(slug) ||
                !DateTimeOffset.TryParse(csv.GetField(5), CultureInfo.InvariantCulture, DateTimeStyles.None, out var seen) ||
                seen < version.Started || seen > version.Finished)
                throw new InvalidDataException();
            if (variant == "with") withCount++;
            else withoutCount++;
            if (withCount > version.WithVariant || withoutCount > version.WithoutVariant) throw new InvalidDataException();
            AddTitle(titles, title, slug, url, variant, ReadDetails(csv.GetField(6), variant == "without"));
        }
        if (withCount != version.WithVariant || withoutCount != version.WithoutVariant ||
            Stat(path) != stamp || ReadVersion(status) != version)
            throw new InvalidDataException();
        return new(version, stamp, titles);
    }

    private static SteamWishlistArchiveDetails? ReadDetails(string? json, bool allowDownload)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var size = root.TryGetProperty("archive_size_text", out var sizeField) &&
                sizeField.ValueKind == JsonValueKind.String ? sizeField.GetString() : null;
            var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (allowDownload && root.TryGetProperty("archivelinks", out var archivelinks) && archivelinks.ValueKind == JsonValueKind.Array)
                foreach (var entry in archivelinks.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("archivelink", out var field) ||
                        field.ValueKind != JsonValueKind.String || field.GetString() is not { Length: <= 4096 } candidate) continue;
                    var match = ArchiveLinkPattern.Match(candidate);
                    if (!match.Success) continue;
                    var hash = match.Groups["hash"].Value;
                    if (links.TryGetValue(hash, out var existing) && existing.Length >= candidate.Length) continue;
                    links[hash] = candidate;
                }
            var cover = root.TryGetProperty("cover_url", out var image) && image.ValueKind == JsonValueKind.String &&
                image.GetString() is { Length: <= 500 } address && Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
                uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;
            var tags = root.TryGetProperty("wp_tags", out var tagField) && tagField.ValueKind == JsonValueKind.Array
                ? tagField.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                    .Select(value => value.GetString()!).Where(value => value is { Length: > 0 and <= 48 })
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray()
                : [];
            var downloads = links.Values.Take(8).ToArray();
            return new(size is { Length: > 0 and <= 80 } ? size : null, downloads.Length == 1 ? downloads[0] : null,
                cover, tags, downloads);
        }
        catch (JsonException) { return null; }
    }

    private static void AddTitle(Titles titles, string title, string slug, string url, string variant,
        SteamWishlistArchiveDetails? details)
    {
        var emulated = Emulated.IsMatch(title);
        var suffix = ArchiveSuffix.Match(title);
        if (suffix.Success) title = title[..suffix.Index].TrimEnd();
        var edition = EditionSuffix.Match(title);
        var row = new Row(url, variant, edition.Success ? edition.Groups["edition"].Value : null, details, emulated);
        var key = Normalize(title);
        Add(titles.Exact, key);
        Add(titles.Exact, ExactTitleKey(title));
        titles.Leads.UnionWith(Leads(title));
        var whole = PartNumber.Replace(key, "");
        if (whole != key) titles.Parts[whole] = titles.Parts.GetValueOrDefault(whole) + 1;
        if (!edition.Success || row.Edition!.Equals("Enhanced Edition", StringComparison.OrdinalIgnoreCase) ||
            row.Edition.Equals("Definitive Edition", StringComparison.OrdinalIgnoreCase)) return;
        var baseTitle = title[..edition.Index].TrimEnd();
        var baseKey = Normalize(baseTitle);
        Add(baseKey == Normalize(slug) ? titles.Exact : titles.Editions, baseKey);

        void Add(Dictionary<string, List<Row>> index, string key)
        {
            if (key.Length == 0) return;
            if (!index.TryGetValue(key, out var matches)) index[key] = matches = [];
            matches.Add(row);
        }
    }

    private static string ExactTitleKey(string title) => "\0" + title
        .Replace("™", "").Replace("®", "").Replace("©", "")
        .Trim().ToUpperInvariant();

    private static string Normalize(string title)
    {
        var plain = title.Replace("™", "").Replace("®", "").Replace("©", "")
            .Replace("'", "").Replace("’", "").Normalize(NormalizationForm.FormKD);
        // "Tōkon" and "Tokon" are the same word. Only Latin letters lose their marks.
        plain = LatinMarks.Replace(plain, "").Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        return string.Join(' ', Words.Matches(plain).Select((match, index) => index == 0 ? match.Value : match.Value switch
        {
            "ii" => "2",
            "iii" => "3",
            "iv" => "4",
            "v" => "5",
            "vi" => "6",
            "vii" => "7",
            "viii" => "8",
            "ix" => "9",
            "x" => "10",
            "xi" => "11",
            "xii" => "12",
            "xiii" => "13",
            "xiv" => "14",
            "xv" => "15",
            "xvi" => "16",
            "xvii" => "17",
            "xviii" => "18",
            "xix" => "19",
            "xx" => "20",
            _ => match.Value
        }));
    }
}
