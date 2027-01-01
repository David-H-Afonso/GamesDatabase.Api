using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services;

/// <summary>Explicit metadata preview/apply. Signed plans bind owner, game, fields and the reviewed timestamp.</summary>
public sealed class GameMetadataService(GamesDbContext context, IGameService games, IPublicGameMetadataProvider sources, IGameDurationProvider durations, IGameArtworkProvider artwork, IDataProtectionProvider protection, TimeProvider clock, ILogger<GameMetadataService> logger, IHttpContextAccessor httpContext) : IGameMetadataService
{
    private readonly IDataProtector protector = protection.CreateProtector("GamesDatabase.Metadata.v1");
    private readonly IDataProtector criticProtector = protection.CreateProtector("GamesDatabase.Metadata.v2");
    private readonly IDataProtector artworkChoiceProtector = protection.CreateProtector("GamesDatabase.ArtworkChoice.v1");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> Allowed = ["name", "released", "developer", "critic", "logo", "hero", "cover", "story", "completion"];
    private static readonly HashSet<string> ArtworkRoles = ["logo", "hero", "cover"];
    private static readonly ConcurrentDictionary<string, DiagnosticLogThrottle> UnavailableSourceLogs = new(StringComparer.Ordinal);
    private static readonly DiagnosticLogThrottle ExpiredReviewLogs = new();
    private const int ReviewLifetimeSeconds = 600;
    private sealed class Plan
    {
        public int UserId { get; set; }
        public int GameId { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public bool Overwrite { get; set; }
        public int ReviewVersion { get; set; } = 1;
        public List<GameMetadataFieldDto> Fields { get; set; } = [];
        public Dictionary<string, List<GameArtworkAsset>> ArtworkOptions { get; set; } = [];
    }
    private sealed class ArtworkChoice
    {
        public int UserId { get; set; }
        public int GameId { get; set; }
        public string Role { get; set; } = string.Empty;
        public string AssetId { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public int? SteamGridDbId { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
    }
    private static object? Current(Game game, string field) => field switch
    {
        "name" => game.Name,
        "released" => game.Released,
        "developer" => game.Developer,
        "critic" => game.Critic,
        "logo" => game.Logo,
        "hero" => game.Hero,
        "cover" => game.Cover,
        "story" => game.Story,
        "completion" => game.Completion,
        _ => null
    };
    private static bool Empty(object? value) => value is null || value is string text && string.IsNullOrWhiteSpace(text);
    private static bool KnownCritic(string? provider) => provider is "Metacritic" or "OpenCritic" or "SteamDB";
    private static bool SameValue(object? current, JsonElement candidate) => JsonSerializer.SerializeToElement(current, Json).GetRawText() == candidate.GetRawText();
    private static bool HasCritic(PublicGameMetadata? metadata) => metadata is not null && metadata.Fields.TryGetValue("critic", out var value) && ValidValue("critic", JsonSerializer.SerializeToElement(value, Json));
    private static bool SameMetadataTitle(PublicGameMetadata left, PublicGameMetadata right) =>
        left.Aliases.Append(left.Identity.Name).Any(name => right.Aliases.Append(right.Identity.Name).Any(other => MetadataEditionMatching.SameTitle(name, other)));
    private static bool ValidValue(string field, JsonElement value)
    {
        if (field == "critic") return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var score) && score is >= 0 and <= 100;
        if (field is "story" or "completion") return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var hours) && hours is > 0 and <= 100_000;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text) return false;
        return field switch
        {
            "name" => text.Length <= 250 && !string.IsNullOrWhiteSpace(text),
            "developer" => text.Length <= 150 && !string.IsNullOrWhiteSpace(text),
            "released" => GameDateNormalizer.NormalizeSteamReleaseDate(text) == text,
            "logo" or "hero" or "cover" => PublicArtworkUrl.Valid(text),
            _ => false
        };
    }

    private string ProtectArtworkChoice(int userId, int gameId, DateTime updatedAt, string role, GameArtworkAsset option, int? steamGridDbId)
    {
        var claim = new ArtworkChoice
        {
            UserId = userId,
            GameId = gameId,
            UpdatedAt = updatedAt,
            Role = role,
            AssetId = option.AssetId,
            Value = option.Value,
            Source = option.Source,
            Url = option.Url,
            SteamGridDbId = steamGridDbId,
            ExpiresAt = clock.GetUtcNow().AddSeconds(ReviewLifetimeSeconds)
        };
        return artworkChoiceProtector.Protect(JsonSerializer.Serialize(claim, Json));
    }

    private ArtworkChoice? UnprotectArtworkChoice(string? token, int userId, int gameId)
    {
        if (token is not { Length: > 0 and <= 65536 }) return null;
        try
        {
            var claim = JsonSerializer.Deserialize<ArtworkChoice>(artworkChoiceProtector.Unprotect(token), Json);
            return claim is { UserId: var owner, GameId: var game, ExpiresAt: var expires }
                && owner == userId && game == gameId && expires > clock.GetUtcNow()
                && ArtworkRoles.Contains(claim.Role) && claim.AssetId.Length is > 0 and <= 100
                && PublicArtworkUrl.Valid(claim.Value) && metadataSourceUrlIsValid(claim)
                    ? claim : null;
        }
        catch (Exception error) when (error is CryptographicException or JsonException or FormatException) { return null; }
    }

    private static bool metadataSourceUrlIsValid(ArtworkChoice claim) => claim.Source switch
    {
        "steamgriddb" => claim.SteamGridDbId is > 0
            && claim.Url == $"https://www.steamgriddb.com/game/{claim.SteamGridDbId.Value}",
        "steam" => claim.SteamGridDbId is null && Uri.TryCreate(claim.Url, UriKind.Absolute, out var uri)
            && uri.Scheme == "https" && uri.Host == "store.steampowered.com" && uri.AbsolutePath.StartsWith("/app/", StringComparison.Ordinal),
        "launchbox" or "wikidata" or "dekudeals" or "nintendo" => claim.SteamGridDbId is null
            && Uri.TryCreate(claim.Url, UriKind.Absolute, out var catalog) && catalog.Scheme == "https"
            && catalog.IsDefaultPort && catalog.UserInfo.Length == 0 && catalog.Query.Length == 0 && catalog.Fragment.Length == 0
            && (claim.Source, catalog.Host) is ("launchbox", "gamesdb.launchbox-app.com") or ("wikidata", "www.wikidata.org")
                or ("dekudeals", "www.dekudeals.com") or ("nintendo", "www.nintendo.com"),
        _ => false
    };

    /// <summary>
    /// Two games can share a title. The catalog page settles it when it links to this exact Steam game, or when
    /// it names the same developer and links to no other one. Anything less stays a choice for the user.
    /// </summary>
    private async Task<GameDurationLookup> ConfirmedBySteamAsync(GameDurationLookup unsettled, string name, PublicGameMetadata steam, CancellationToken token)
    {
        var titled = unsettled.Matches.Where(match => match.DekuDealsSlug is not null && MetadataEditionMatching.SameTitle(match.Name, name)).ToList();
        if (titled.Count is < 2 or > 3 || steam.Identity.SteamAppId is not { } appId) return unsettled;
        var pages = new List<GameDurationLookup>();
        foreach (var match in titled)
        {
            var page = await durations.LookupAsync(name, match.DekuDealsSlug, token);
            if (page.Unavailable) return unsettled;
            if (page.Metadata is not null) pages.Add(page);
        }
        var linked = pages.Where(page => page.Metadata!.SteamAppIds.Contains(appId)).ToList();
        if (linked.Count > 0) return linked.Count == 1 ? linked[0] : unsettled;
        var developer = steam.Fields.GetValueOrDefault("developer") as string;
        var credited = pages.Where(page => page.Metadata!.SteamAppIds.Count == 0 && developer is not null && page.Metadata.ListedDeveloper is { } listed
            && MetadataEditionMatching.SameTitle(listed, developer)).ToList();
        return credited.Count == 1 ? credited[0] : unsettled;
    }

    public async Task<CatalogServiceResult<GameMetadataPreviewDto>> PreviewAsync(int gameId, int userId, GameMetadataLookupRequest request, CancellationToken cancellationToken = default)
    {
        if (request.ReviewVersion is not (1 or 2)) return CatalogServiceResult<GameMetadataPreviewDto>.BadRequest("Invalid metadata review version.");
        if (request.SteamAppId is <= 0 || request.WikidataId is { } id && !System.Text.RegularExpressions.Regex.IsMatch(id, "^Q[1-9][0-9]{0,14}$")) return CatalogServiceResult<GameMetadataPreviewDto>.BadRequest("Invalid metadata identity.");
        if (request.DekuDealsSlug is not null && !DekuDealsDurationProvider.ValidSlug(request.DekuDealsSlug)) return CatalogServiceResult<GameMetadataPreviewDto>.BadRequest("Invalid duration identity.");
        if (request.SearchName is { } searched && (string.IsNullOrWhiteSpace(searched) || searched.Length > 250) || request.Unified && request.ReviewVersion != 2) return CatalogServiceResult<GameMetadataPreviewDto>.BadRequest("Invalid metadata search.");
        if (request.LaunchBoxId is <= 0 or > 999_999_999) return CatalogServiceResult<GameMetadataPreviewDto>.BadRequest("Invalid artwork identity.");
        var multipleArtworkSources = request.ArtworkProvider == "all";
        var selectedProviders = request.ArtworkProviders?.ToHashSet(StringComparer.Ordinal);
        bool IncludesProvider(string provider) => selectedProviders is null || selectedProviders.Contains(provider);
        if (selectedProviders is not null && (!multipleArtworkSources || selectedProviders.Count is < 1 or > 4
            || selectedProviders.Count != request.ArtworkProviders!.Count || selectedProviders.Any(provider => provider is not ("steam" or "steamgriddb" or "launchbox" or "official"))))
            return CatalogServiceResult<GameMetadataPreviewDto>.BadRequest("Invalid artwork sources.");
        if (request.SteamGridDbId is <= 0 || !multipleArtworkSources && request.LaunchBoxId.HasValue && request.SteamGridDbId.HasValue) return CatalogServiceResult<GameMetadataPreviewDto>.BadRequest("Invalid artwork identity.");
        if (request.ArtworkRoles is { } roles && (roles.Count is < 1 or > 3 || roles.Distinct(StringComparer.Ordinal).Count() != roles.Count || roles.Any(role => !ArtworkRoles.Contains(role))))
            return CatalogServiceResult<GameMetadataPreviewDto>.BadRequest("Invalid artwork roles.");
        if (request.ArtworkProvider is not (null or "steam" or "steamgriddb" or "launchbox" or "official" or "all")
            || multipleArtworkSources && request.ReviewVersion != 2
            || request.ArtworkProvider == "steam" && (request.LaunchBoxId.HasValue || request.SteamGridDbId.HasValue)
            || request.ArtworkProvider == "steamgriddb" && request.LaunchBoxId.HasValue
            || request.ArtworkProvider == "launchbox" && request.SteamGridDbId.HasValue
            || request.ArtworkProvider == "official" && (request.LaunchBoxId.HasValue || request.SteamGridDbId.HasValue))
            return CatalogServiceResult<GameMetadataPreviewDto>.BadRequest("Invalid artwork source.");
        var game = await context.Games.AsNoTracking().Include(game => game.Platform).SingleOrDefaultAsync(game => game.Id == gameId && game.UserId == userId, cancellationToken);
        if (game is null) return CatalogServiceResult<GameMetadataPreviewDto>.NotFoundResult("Game unavailable.");
        if (game.SteamAppId.HasValue && request.SteamAppId.HasValue && game.SteamAppId != request.SteamAppId) return CatalogServiceResult<GameMetadataPreviewDto>.BadRequest("Change the linked App ID explicitly before using another Steam identity.");
        var title = request.SearchName?.Trim() ?? game.Name;
        var appId = game.SteamAppId ?? request.SteamAppId;
        var includeSteamArtwork = request.IncludeArtwork && (!multipleArtworkSources || appId.HasValue && IncludesProvider("steam"));
        var artworkRoles = request.ArtworkRoles?.ToHashSet(StringComparer.Ordinal) ?? ArtworkRoles;
        if (request.ArtworkProvider == "steam" && !appId.HasValue)
            return CatalogServiceResult<GameMetadataPreviewDto>.BadRequest("Steam artwork requires a linked App ID.");
        var result = new GameMetadataPreviewDto { Overwrite = request.Overwrite, ReviewVersion = request.ReviewVersion };
        var library = new GameMetadataIdentityDto { Name = title, ReleaseYear = MetadataEditionMatching.Year(game.Released), Platforms = game.Platform?.UserId == userId && MetadataEditionMatching.KnownPlatform(game.Platform.Name) ? [game.Platform.Name] : [] };
        // A batch reuses what its worker has just prepared; only a person asks for a fresh reading.
        var refresh = request.Unified || request.BestMatch ? request.Refresh : request.ReviewVersion == 2 && request.Overwrite;
        void Unavailable(string notice, Exception? error = null)
        {
            result.Notices.Add(notice);
            if (error is MetadataSourceUnavailableException { RetryAfterSeconds: { } delay }) result.RetryAfterSeconds = Math.Max(result.RetryAfterSeconds ?? 0, delay);
            // Notice codes come from the lookup stages below, never the request.
            if (UnavailableSourceLogs.GetOrAdd(notice, static _ => new()).TryLog(out var suppressed))
                logger.LogWarning("Metadata lookup source unavailable: {NoticeCode}; error {FailureType}, retry after {RetryAfterSeconds}s, request {RequestId}, suppressed {SuppressedCount}",
                    notice, error?.GetType().Name, result.RetryAfterSeconds, httpContext.HttpContext?.TraceIdentifier, suppressed);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        PublicGameMetadata? steam = null;
        var needsDurations = request.IncludeDurations && (request.Overwrite || Empty(game.Story) || Empty(game.Completion));
        // Deku Deals is asked by name and does not need Steam's answer, only its title. Start as soon as one is known.
        (string Name, Task<GameDurationLookup> Lookup)? early = null;
        void StartDurations(string name)
        {
            if ((request.Unified || request.BestMatch) && needsDurations && request.DekuDealsSlug is null && request.WikidataId is null)
                early ??= (name, durations.LookupAsync(name, null, token, forceRefresh: refresh));
        }
        var requireExplicitArtworkIdentity = !request.Unified && request.ArtworkProvider is "steamgriddb" or "all" && !game.SteamAppId.HasValue
            && !request.SteamAppId.HasValue && !request.SteamGridDbId.HasValue;
        if (!appId.HasValue && request.WikidataId is null && request.DekuDealsSlug is null && !requireExplicitArtworkIdentity)
        {
            try
            {
                var matches = await sources.SearchSteamAsync(title, token);
                result.Matches.AddRange(matches);
                var match = MetadataEditionMatching.Best(matches, title, match => match, library);
                appId = match?.SteamAppId;
                StartDurations(match?.Name ?? title);
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested) { Unavailable("steamUnavailable", error); }
        }
        if (request.Unified && appId.HasValue) includeSteamArtwork = request.IncludeArtwork && IncludesProvider("steam");
        if (appId.HasValue)
        {
            // The store name is not known yet and a library title can be personal: only a review bets on it, and only a matching answer is used.
            if (request.Unified) StartDurations(title);
            try { steam = await sources.SteamAsync(appId.Value, includeSteamArtwork, token, includeArtworkAlternatives: request.ArtworkProvider is "steam" or "all"); }
            catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested) { Unavailable("steamUnavailable", error); }
        }
        if (steam is not null && !string.IsNullOrWhiteSpace(steam.Identity.Name) && !game.SteamAppId.HasValue && !request.SteamAppId.HasValue && MetadataEditionMatching.Conflicts(steam.Identity, library)) { steam = null; appId = null; result.Notices.Add("editionMismatch"); }
        var wiki = new List<PublicGameMetadata>();
        PublicGameMetadata? chosenWiki = null;
        if (request.WikidataId is not null || steam is null || new[] { "name", "released", "developer" }.Any(field => !steam.Fields.ContainsKey(field)))
        {
            try
            {
                wiki = await sources.WikidataAsync(string.IsNullOrWhiteSpace(steam?.Identity.Name) ? title : steam.Identity.Name, appId, token, request.WikidataId, refresh);
                result.Matches.AddRange(wiki.Select(item => item.Identity));
                chosenWiki = request.WikidataId is not null ? wiki.SingleOrDefault(item => item.Identity.WikidataId == request.WikidataId)
                    : appId.HasValue && wiki.Count == 1 && !MetadataEditionMatching.Conflicts(wiki[0].Identity, steam?.Identity ?? library) ? wiki[0]
                    : MetadataEditionMatching.Best(wiki, title, item => item.Identity, steam?.Identity ?? library);
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested) { Unavailable("wikidataUnavailable", error); }
        }
        // Wikidata publishes the App ID of games whose store name differs from the usual one (Stalker 2). A console copy keeps its own facts.
        if (steam is null && !appId.HasValue && request.DekuDealsSlug is null && chosenWiki?.Identity.SteamAppId is { } publishedAppId && !MetadataEditionMatching.Conflicts(new() { Platforms = ["PC"] }, new() { Platforms = library.Platforms }))
        {
            appId = publishedAppId;
            if (request.Unified) includeSteamArtwork = request.IncludeArtwork && IncludesProvider("steam");
            try
            {
                steam = await sources.SteamAsync(publishedAppId, includeSteamArtwork, token, includeArtworkAlternatives: request.ArtworkProvider is "steam" or "all");
                if (string.IsNullOrWhiteSpace(steam?.Identity.Name)) steam = null;
                // Both names belong to the entity that published the App ID.
                else if (!chosenWiki.Aliases.Contains(steam.Identity.Name)) chosenWiki.Aliases = [.. chosenWiki.Aliases, steam.Identity.Name];
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested) { Unavailable("steamUnavailable", error); }
        }
        var durationName = request.WikidataId is not null && chosenWiki is null ? null
            : !string.IsNullOrWhiteSpace(steam?.Identity.Name) ? steam.Identity.Name : chosenWiki?.Identity.Name;
        var needsCritic = request.IncludeCritic && request.ReviewVersion == 2 && (request.Overwrite || Empty(game.Critic));
        PublicGameMetadata? platformCritic = null;
        // Steam's score is the PC one. Any other copy, or a game Steam has no score for, looks for the score of its own platform first.
        var copyPlatform = library.Platforms.Count > 0 ? MetadataEditionMatching.Platform(library.Platforms[0]) : appId.HasValue ? "pc" : null;
        if (needsCritic && copyPlatform is not null && (copyPlatform != "pc" || !HasCritic(steam)))
        {
            try { platformCritic = await sources.PlatformCriticAsync(appId, chosenWiki?.Identity.WikidataId, copyPlatform, token, refresh); }
            catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested) { Unavailable("platformCriticSourceUnavailable", error); }
        }
        needsCritic = needsCritic && !HasCritic(steam) && !HasCritic(platformCritic);
        var needsDate = (request.Overwrite || Empty(game.Released)) && steam?.Fields.ContainsKey("released") != true && chosenWiki?.Fields.ContainsKey("released") != true;
        var needsArtwork = request.IncludeArtwork && artworkRoles.Any(field => (request.Overwrite || Empty(Current(game, field)))
            && (request.ArtworkProvider is not null || steam?.Fields.ContainsKey(field) != true || field == "logo" && steam?.Fields.GetValueOrDefault("logo") is string steamLogo && PublicArtworkUrl.IsSteamCommunityIcon(steamLogo)));
        GameDurationLookup? duration = null;
        var settledBySteam = false;
        if (needsDurations || needsCritic || needsDate || needsArtwork || request.DekuDealsSlug is not null)
        {
            // A reviewed edition must not silently revert to the custom library
            // title when that explicit identity cannot be resolved.
            if (durationName is null && (request.SteamAppId.HasValue || request.WikidataId is not null || request.BestMatch && game.SteamAppId.HasValue)) result.Notices.Add("chooseIdentity");
            else try
                {
                    var catalogName = durationName ?? title;
                    if (early is { } started && MetadataEditionMatching.SameTitle(started.Name, catalogName)) (catalogName, duration) = (started.Name, await started.Lookup);
                    else duration = await durations.LookupAsync(catalogName, request.DekuDealsSlug, token, forceRefresh: refresh);
                    if (duration.Metadata is null && !duration.Unavailable && !duration.IdentityConfirmed && request.DekuDealsSlug is null
                        && MetadataEditionMatching.ByYear(duration.Matches, catalogName, steam?.Identity ?? chosenWiki?.Identity ?? library) is { DekuDealsSlug: { } sameYear })
                        duration = await durations.LookupAsync(catalogName, sameYear, token);
                    if (duration.Metadata is null && !duration.Unavailable && !duration.IdentityConfirmed && request.DekuDealsSlug is null && steam is not null)
                    {
                        var settled = await ConfirmedBySteamAsync(duration, catalogName, steam, token);
                        settledBySteam = settled != duration;
                        duration = settled;
                    }
                    if (duration.Metadata is null && !duration.Unavailable && request.DekuDealsSlug is null && chosenWiki is not null)
                    {
                        var aliasMatches = duration.Matches.Where(match => match.Source == "dekudeals" && DekuDealsDurationProvider.ValidSlug(match.DekuDealsSlug) && chosenWiki.Aliases.Any(alias => MetadataEditionMatching.SameTitle(alias, match.Name))).ToList();
                        if (aliasMatches.Count == 1) duration = await durations.LookupAsync(catalogName, aliasMatches[0].DekuDealsSlug, token);
                    }
                    result.Matches.AddRange(duration.Matches);
                    if (duration.RetryAfterSeconds.HasValue) result.RetryAfterSeconds = Math.Max(result.RetryAfterSeconds ?? 0, duration.RetryAfterSeconds.Value);
                    if (duration.Unavailable)
                    {
                        var notice = "catalogSourceUnavailable";
                        if (duration.Metadata is null && needsDurations) notice = "durationSourceUnavailable";
                        else if (duration.Metadata is null && needsCritic) notice = "criticSourceUnavailable";
                        Unavailable(notice);
                    }
                    else if (duration.Metadata is null && (needsDurations || needsCritic)) result.Notices.Add(!duration.IdentityConfirmed && duration.Matches.Count > 0 ? "chooseDurationIdentity" : needsDurations ? "durationUnavailable" : "criticUnavailable");
                    if (duration.Metadata is not null)
                    {
                        if (needsDurations && !duration.Metadata.SourceHours.Keys.Any(field => field is "story" or "completion")) result.Notices.Add("durationUnavailable");
                        if (needsCritic && !HasCritic(duration.Metadata)) result.Notices.Add("criticUnavailable");
                    }
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested) { Unavailable(needsDurations ? "durationSourceUnavailable" : needsCritic ? "criticSourceUnavailable" : "catalogSourceUnavailable", error); }
        }
        // An early lookup for another title was only a head start: its outcome, failures included, belongs to nobody.
        if (early is { } unused) await Task.WhenAny(unused.Lookup);
        var deku = duration?.Metadata;
        var explicitRoot = request.WikidataId is not null || request.SteamAppId.HasValue || game.SteamAppId.HasValue || request.DekuDealsSlug is not null;
        if (request.DekuDealsSlug is not null && deku is not null && request.WikidataId is null && steam is null)
            chosenWiki = MetadataEditionMatching.Best(wiki, deku.Identity.Name, item => item.Identity, deku.Identity);
        var ambiguousWiki = steam is null && request.WikidataId is null && request.DekuDealsSlug is null && chosenWiki is null
            && wiki.Count(item => MetadataEditionMatching.SameTitle(item.Identity.Name, title) && !MetadataEditionMatching.Conflicts(item.Identity, library)) > 1;
        var disagreement = chosenWiki is not null && deku is not null && (!SameMetadataTitle(chosenWiki, deku) || MetadataEditionMatching.Conflicts(chosenWiki.Identity, deku.Identity));
        if (disagreement && !explicitRoot && library.ReleaseYear is null && library.Platforms.Count == 0) { ambiguousWiki = true; chosenWiki = null; }
        var unresolved = durationName is null && (request.WikidataId is not null || request.SteamAppId.HasValue || game.SteamAppId.HasValue);
        var facts = new List<PublicGameMetadata>();
        if (steam is not null) facts.Add(steam);
        if (chosenWiki is not null) facts.Add(chosenWiki);
        if (ambiguousWiki && !appId.HasValue) platformCritic = null;
        if (ambiguousWiki || unresolved) result.Notices.Add("chooseIdentity");
        else if (deku is not null)
        {
            var anchor = steam?.Identity ?? chosenWiki?.Identity ?? (request.DekuDealsSlug is not null ? deku.Identity : library);
            var chosenByUser = request.Unified && request.ConfirmDekuDeals && request.DekuDealsSlug is not null;
            var port = settledBySteam || steam?.Identity.SteamAppId is { } confirmedId && deku.SteamAppIds.Contains(confirmedId) || steam is not null && MetadataEditionMatching.SameGameReleasedLaterOnSteam(deku.Identity, steam.Identity, duration!.Matches);
            if (!chosenByUser && !port && (disagreement || !(chosenWiki is not null ? SameMetadataTitle(chosenWiki, deku) : MetadataEditionMatching.SameTitle(deku.Identity.Name, anchor.Name)) || MetadataEditionMatching.Conflicts(deku.Identity, anchor))) result.Notices.Add("editionMismatch");
            else facts.Add(deku);
        }
        // No critic has scored it: the rating of Steam's own players, last of all. It never replaces a critic's score already saved.
        if (needsCritic && (game.Critic is null || game.CriticProvider == "SteamDB") && steam?.Identity.SteamAppId is { } ratedAppId && !facts.Any(HasCritic))
        {
            try
            {
                if (await sources.SteamDbRatingAsync(ratedAppId, token, refresh) is { } rating)
                {
                    facts.Add(rating);
                    result.Notices.RemoveAll(notice => notice == "criticUnavailable");
                }
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested) { Unavailable("criticSourceUnavailable", error); }
        }
        bool CanUseArtworkFrom(PublicGameMetadata source) => request.ArtworkProvider switch
        {
            "steam" => source.Identity.Source == "steam",
            "steamgriddb" => source.Identity.Source == "steamgriddb",
            "launchbox" => source.Identity.Source == "launchbox",
            "official" => source.Identity.Source is "dekudeals" or "wikidata" or "nintendo",
            "all" => source.Identity.Source switch
            {
                "steam" => includeSteamArtwork,
                "steamgriddb" or "launchbox" => IncludesProvider(source.Identity.Source),
                _ => IncludesProvider("official"),
            },
            _ => true
        };
        foreach (var source in facts) result.Notices.AddRange(source.Notices);
        if (request.IncludeArtwork && !ambiguousWiki && !unresolved)
        {
            var requestedArtwork = artworkRoles.Where(field => (request.Overwrite || Empty(Current(game, field)))
                && (request.ArtworkProvider is not null || field != "hero" || !facts.Any(source => source.Fields.ContainsKey(field)))).ToList();
            if (requestedArtwork.Count > 0)
            {
                var artworkMatches = new List<GameMetadataIdentityDto>();
                if (request.ArtworkProvider != "steam")
                {
                    try
                    {
                        var root = steam?.Identity ?? chosenWiki?.Identity ?? facts.FirstOrDefault()?.Identity ?? library;
                        var artworkName = chosenWiki is not null && deku is not null && facts.Contains(deku) && SameMetadataTitle(chosenWiki, deku) ? deku.Identity.Name : root.Name;
                        if (string.IsNullOrWhiteSpace(artworkName)) artworkName = title;
                        var artworkEdition = new GameMetadataIdentityDto
                        {
                            Name = artworkName,
                            SteamAppId = root.SteamAppId ?? appId,
                            ReleaseYear = root.ReleaseYear ?? library.ReleaseYear,
                            Platforms = library.Platforms.Count > 0 && !MetadataEditionMatching.Conflicts(new() { Platforms = library.Platforms }, root) ? library.Platforms : root.Platforms
                        };
                        var evidence = new List<PublicGameMetadata> { new() { Identity = artworkEdition } };
                        evidence.AddRange(facts);
                        var images = await artwork.LookupAsync(evidence, requestedArtwork, token, refresh, request.LaunchBoxId, request.SteamGridDbId,
                            request.ArtworkProvider, includeArtworkOptions: request.ArtworkProvider is "steamgriddb" or "all",
                            selectedProviders: selectedProviders, includeWordmarks: request.IncludeArtworkWordmarks);
                        if (request.ArtworkProvider is "steamgriddb" or "all" && images.ArtworkOptions.Count > 0)
                        {
                            var selectedSteamGridDbId = images.Sources.Select(source => source.Identity.SteamGridDbId).FirstOrDefault(value => value.HasValue);
                            if (selectedSteamGridDbId.HasValue)
                            {
                                var dismissals = await context.SteamGridDbArtworkDismissals.AsNoTracking()
                                    .Where(item => item.UserId == userId && item.SteamGridDbId == selectedSteamGridDbId.Value)
                                    .Select(item => new { item.Role, item.AssetId })
                                    .ToListAsync(token);
                                foreach (var role in requestedArtwork)
                                {
                                    if (!images.ArtworkOptions.TryGetValue(role, out var options)) continue;
                                    var blocked = dismissals.Where(item => item.Role == role).Select(item => item.AssetId).ToHashSet();
                                    var remainingOptions = options.Where(option => !TryArtworkPreferenceId(option.AssetId, role, out var assetId) || !blocked.Contains(assetId)).ToList();
                                    images.ArtworkOptions[role] = remainingOptions;
                                    foreach (var source in images.Sources.Where(source => source.Identity.Source == "steamgriddb" && source.Identity.SteamGridDbId == selectedSteamGridDbId))
                                    {
                                        source.ArtworkOptions[role] = remainingOptions;
                                        if (remainingOptions.Count > 0) source.Fields[role] = remainingOptions[0].Value;
                                        else source.Fields.Remove(role);
                                    }
                                }
                            }
                        }
                        // Keep artwork from the explicitly requested provider separate from
                        // Steam facts and unrelated catalogs. Automatic batches retain their
                        // existing source ranking by leaving ArtworkProvider null.
                        var approvedImages = images.Sources.Where(source => CanUseArtworkFrom(source)
                            && source.Identity.Source is "steam" or "wikidata" or "dekudeals" or "steamgriddb" or "launchbox" or "nintendo");
                        // A unified review shows Steam first; other flows keep ranking verified upgrades first.
                        facts.InsertRange(request.Unified ? facts.Count : 0, approvedImages.Select(source => new PublicGameMetadata
                        {
                            Identity = source.Identity,
                            Fields = source.Fields.Where(pair => pair.Key is "logo" or "hero" or "cover").ToDictionary(),
                            ArtworkOptions = source.ArtworkOptions
                        }));
                        artworkMatches = request.ArtworkProvider == "steamgriddb"
                            ? images.Matches.Where(match => match.Source == "steamgriddb").ToList()
                            : images.Matches;
                        result.Matches.AddRange(artworkMatches);
                        if (images.RetryAfterSeconds.HasValue) result.RetryAfterSeconds = Math.Max(result.RetryAfterSeconds ?? 0, images.RetryAfterSeconds.Value);
                        if (images.Unavailable) Unavailable("artworkSourceUnavailable");
                    }
                    catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested) { Unavailable("artworkSourceUnavailable", error); }
                }
                if (requestedArtwork.Any(field => !facts.Any(source => CanUseArtworkFrom(source) && source.Fields.ContainsKey(field))))
                {
                    var hasArtworkIdentityChoices = request.ArtworkProvider switch
                    {
                        "steamgriddb" => artworkMatches.Any(match => match.Source == "steamgriddb"),
                        "launchbox" => artworkMatches.Any(match => match.Source == "launchbox"),
                        "all" => artworkMatches.Any(match => match.Source is "steamgriddb" or "launchbox"),
                        _ => false
                    };
                    result.Notices.Add(hasArtworkIdentityChoices ? "chooseArtworkIdentity" : "artworkUnavailable");
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var fields = new Dictionary<string, GameMetadataFieldDto>();
        var resolvedArtwork = new HashSet<string>(StringComparer.Ordinal);
        // The score of the copy's own platform goes before the one any other source lists.
        foreach (var source in platformCritic is null ? facts : facts.Prepend(platformCritic))
        {
            if (source.Identity.Source is "steam" or "wikidata" or "dekudeals" or "launchbox" && !result.Matches.Any(match => match.Url == source.Identity.Url)) result.Matches.Add(source.Identity);
            foreach (var (field, value) in source.Fields)
            {
                if (!Allowed.Contains(field) || fields.ContainsKey(field) || !request.Overwrite && !Empty(Current(game, field))) continue;
                if (source.Identity.Source is "steamgriddb" or "launchbox" or "nintendo" && field is not ("logo" or "hero" or "cover")) continue;
                if (field is "logo" or "hero" or "cover" && !CanUseArtworkFrom(source)) continue;
                if (field == "critic" && !request.IncludeCritic || field is "logo" or "hero" or "cover" && (!request.IncludeArtwork || !artworkRoles.Contains(field))) continue;
                if (field is "story" or "completion" && (!request.IncludeDurations || source.Identity.Source != "dekudeals" || !source.SourceHours.ContainsKey(field))) continue;
                var criticProvider = field == "critic" ? source.Identity.Source is "steam" or "wikipedia" ? "Metacritic" : request.ReviewVersion == 2 && source.Identity.Source == "steamreviews" ? "SteamDB" : request.ReviewVersion == 2 && source.Identity.Source == "dekudeals" && source.CriticProvider is "Metacritic" or "OpenCritic" && DekuDealsDurationProvider.ValidCriticUrl(source.CriticProvider, source.CriticUrl) ? source.CriticProvider : null : null;
                if (field == "critic" && criticProvider is null) continue;
                var candidate = JsonSerializer.SerializeToElement(value, Json);
                if (!ValidValue(field, candidate)) continue;
                if (field == "logo" && !Empty(game.Logo) && PublicArtworkUrl.IsSteamCommunityIcon(candidate.GetString()!)
                    && !(request.ArtworkProvider is "steam" or "all" && request.Overwrite)) continue;
                if (field is "logo" or "cover" && !resolvedArtwork.Add(field)) continue;
                var unchanged = SameValue(Current(game, field), candidate) && (field != "critic" || game.CriticProvider == criticProvider);
                if (SameValue(Current(game, field), candidate) && !(request.ReviewVersion == 2 && request.Overwrite)) continue;
                fields[field] = new()
                {
                    Field = field,
                    Value = candidate,
                    Current = JsonSerializer.SerializeToElement(Current(game, field), Json),
                    Source = source.Identity.Source,
                    Url = source.Identity.Url,
                    SourceHours = source.SourceHours.TryGetValue(field, out var hours) ? hours : null,
                    CriticProvider = criticProvider,
                    CurrentCriticProvider = field == "critic" && KnownCritic(game.CriticProvider) ? game.CriticProvider : null,
                    CriticUrl = field == "critic" ? source.CriticUrl : null,
                    CriticScope = field == "critic" ? source.Identity.Source switch { "steam" or "steamreviews" => "steam-edition", "wikipedia" => "own-platform", _ => "listed-platform" } : null,
                    Unchanged = unchanged
                };
                if (!ArtworkRoles.Contains(field)) continue;
                var options = source.ArtworkOptions.GetValueOrDefault(field) ?? [];
                if (multipleArtworkSources)
                    options = facts.Where(CanUseArtworkFrom)
                        .SelectMany(item => ArtworkAlternatives(item, field))
                        .DistinctBy(option => option.AssetId)
                        .DistinctBy(option => option.Value)
                        .GroupBy(option => option.AssetId.StartsWith("wordmark-", StringComparison.Ordinal))
                        .SelectMany(group => group.GroupBy(option => option.Source)
                            .SelectMany(provider => provider.Select((option, index) => (option, index)))
                            // Both official Steam heroes go before what other people drew.
                            .OrderBy(item => field == "hero" && item.option.Source == "steam" ? 0 : item.index).Take(20).Select(item => item.option)).ToList();
                // A 32-pixel community icon or a temporary event poster is a last resort, not the first suggestion.
                if (request.Unified) options = options.OrderBy(option => PublicArtworkUrl.IsSteamCommunityIcon(option.Value) || option.Value.Contains("_alt_assets", StringComparison.OrdinalIgnoreCase)).ToList();
                if (request.Unified && options.Count > 0 && options[0].Value != candidate.GetString())
                {
                    // Replacing takes the recommended value, so it must be the first image shown.
                    var first = JsonSerializer.SerializeToElement(options[0].Value, Json);
                    fields[field].Value = first;
                    fields[field].Source = options[0].Source;
                    fields[field].Url = options[0].Url;
                    fields[field].Unchanged = SameValue(Current(game, field), first);
                }
                if (options.Count > 0)
                {
                    result.ArtworkOptions[field] = options.Select(option => new GameMetadataArtworkOptionDto
                    {
                        AssetId = option.AssetId,
                        Role = field,
                        SteamGridDbId = option.SteamGridDbId,
                        Value = option.Value,
                        Source = option.Source,
                        Url = option.Url,
                        Width = option.Width,
                        Height = option.Height,
                        SelectionToken = ProtectArtworkChoice(userId, gameId, game.UpdatedAt, field, option, option.SteamGridDbId)
                    }).ToList();
                }
            }
        }
        result.Fields = fields.Values.ToList();
        if (request.Unified) result.Candidates = MetadataCandidateGrouping.Group(result.Matches, title, facts.Select(source => source.Identity).ToList());
        result.Matches = result.Matches.DistinctBy(match => match.Url).Take(12).ToList();
        if (result.Fields.Count > 0)
        {
            var plan = new Plan
            {
                UserId = userId,
                GameId = gameId,
                UpdatedAt = game.UpdatedAt,
                ExpiresAt = clock.GetUtcNow().AddSeconds(ReviewLifetimeSeconds),
                Overwrite = request.Overwrite,
                ReviewVersion = request.ReviewVersion,
                Fields = result.Fields,
                ArtworkOptions = result.ArtworkOptions.ToDictionary(pair => pair.Key,
                    pair => pair.Value.Select(option => new GameArtworkAsset
                    {
                        AssetId = option.AssetId,
                        Value = option.Value,
                        Source = option.Source,
                        Url = option.Url,
                        SteamGridDbId = option.SteamGridDbId,
                        Width = option.Width,
                        Height = option.Height
                    }).ToList(), StringComparer.Ordinal)
            };
            result.Token = (request.ReviewVersion == 2 ? criticProtector : protector).Protect(JsonSerializer.Serialize(plan, Json));
            result.ReviewExpiresInSeconds = ReviewLifetimeSeconds;
        }
        else if (!result.Notices.Any(notice => notice.StartsWith("choose", StringComparison.Ordinal) || notice.EndsWith("SourceUnavailable", StringComparison.Ordinal) || notice is "steamUnavailable" or "wikidataUnavailable")) result.Notices.Add(result.Matches.Count > 0 && facts.Count == 0 ? "chooseIdentity" : "noChanges");
        result.Notices = result.Notices.Distinct().ToList();
        return CatalogServiceResult<GameMetadataPreviewDto>.Ok(result);
    }

    private static IEnumerable<GameArtworkAsset> ArtworkAlternatives(PublicGameMetadata source, string role)
    {
        if (source.ArtworkOptions.TryGetValue(role, out var options)) return options;
        if (source.Identity.Source == "steamgriddb" || source.Fields.GetValueOrDefault(role) is not string value
            || !PublicArtworkUrl.Valid(value)) return [];
        return [new()
        {
            AssetId = $"{source.Identity.Source}-{role}-default",
            Value = value,
            Source = source.Identity.Source,
            Url = source.Identity.Url
        }];
    }

    public async Task<CatalogServiceResult<GameMetadataApplyDto>> ApplyAsync(int gameId, int userId, GameMetadataApplyRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Token is null || request.Token.Length is < 1 or > 65536 || request.Fields is null || request.Fields.Count is < 1 or > 9
            || request.Fields.Distinct().Count() != request.Fields.Count || request.Fields.Any(field => !Allowed.Contains(field))
            || request.ArtworkChoices is { } artworkChoices && (artworkChoices.Count > 3
                || artworkChoices.Any(choice => !ArtworkRoles.Contains(choice.Key) || choice.Value is not { Length: > 0 and <= 100 } || !request.Fields.Contains(choice.Key))))
            return CatalogServiceResult<GameMetadataApplyDto>.BadRequest("Invalid metadata selection.");
        Plan? plan; var reviewVersion = 2;
        try
        {
            string payload;
            try { payload = criticProtector.Unprotect(request.Token); }
            catch (CryptographicException) { reviewVersion = 1; payload = protector.Unprotect(request.Token); }
            plan = JsonSerializer.Deserialize<Plan>(payload, Json);
        }
        catch (Exception error) when (error is CryptographicException or JsonException or FormatException) { return CatalogServiceResult<GameMetadataApplyDto>.BadRequest("Metadata review is invalid."); }
        if (plan is null || plan.ReviewVersion != reviewVersion || plan.GameId != gameId) return CatalogServiceResult<GameMetadataApplyDto>.BadRequest("Metadata review is invalid.");
        if (plan.UserId != userId) return new() { StatusCode = 403, Error = "Metadata review belongs to another account." };
        var now = clock.GetUtcNow();
        if (plan.ExpiresAt <= now)
        {
            if (ExpiredReviewLogs.TryLog(out var suppressed))
                logger.LogInformation("Metadata review expired {ExpiredSeconds}s ago; version {ReviewVersion}, request {RequestId}, suppressed {SuppressedCount}",
                    (long)(now - plan.ExpiresAt).TotalSeconds, reviewVersion, httpContext.HttpContext?.TraceIdentifier, suppressed);
            return CatalogServiceResult<GameMetadataApplyDto>.ConflictResult(GameMetadataErrors.ReviewExpired);
        }
        // A persistent job owns the outer transaction so its exact receipt and
        // this mutation commit atomically. Direct API callers still own theirs.
        await using var transaction = context.Database.CurrentTransaction is null ? await context.Database.BeginTransactionAsync(cancellationToken) : null;
        var game = await context.Games.SingleOrDefaultAsync(game => game.Id == gameId && game.UserId == userId, cancellationToken);
        if (game is null) return CatalogServiceResult<GameMetadataApplyDto>.NotFoundResult("Game unavailable.");
        if (game.UpdatedAt != plan.UpdatedAt) return CatalogServiceResult<GameMetadataApplyDto>.ConflictResult("Game changed. Look up and review the latest values again.");
        var patch = new Dictionary<string, object>();
        var unchangedFields = new List<string>();
        foreach (var field in request.Fields)
        {
            var value = plan.Fields.SingleOrDefault(candidate => candidate.Field == field);
            if (value is not null && ArtworkRoles.Contains(field) && request.ArtworkChoices?.TryGetValue(field, out var selectedAssetId) == true)
            {
                var option = plan.ArtworkOptions.GetValueOrDefault(field)?.SingleOrDefault(candidate => candidate.AssetId == selectedAssetId);
                if (option is null || !PublicArtworkUrl.Valid(option.Value) || !metadataSourceUrlIsValid(new ArtworkChoice
                {
                    Role = field,
                    AssetId = option.AssetId,
                    Value = option.Value,
                    Source = option.Source,
                    Url = option.Url,
                    SteamGridDbId = option.SteamGridDbId
                }))
                    return CatalogServiceResult<GameMetadataApplyDto>.ConflictResult("Artwork choice is no longer available. Review again.");
                if (option.AssetId != selectedAssetId || option.Source == "steamgriddb" && (option.SteamGridDbId is null or <= 0))
                    return CatalogServiceResult<GameMetadataApplyDto>.ConflictResult("Artwork choice is no longer available. Review again.");
                value.Value = JsonSerializer.SerializeToElement(option.Value, Json);
                value.Source = option.Source;
                value.Url = option.Url;
            }
            else if (value is not null && ArtworkRoles.Contains(field) && plan.ArtworkOptions.ContainsKey(field))
                return CatalogServiceResult<GameMetadataApplyDto>.ConflictResult("Choose an artwork alternative before saving it.");
            if (value is null || !ValidValue(field, value.Value) || !plan.Overwrite && !Empty(Current(game, field))) return CatalogServiceResult<GameMetadataApplyDto>.ConflictResult("Metadata selection changed. Review again.");
            var sameValue = SameValue(Current(game, field), value.Value);
            var criticProvider = field == "critic" ? reviewVersion == 1 ? "Metacritic" : value.CriticProvider : null;
            if (field == "critic" && (criticProvider is not ("Metacritic" or "OpenCritic" or "SteamDB") || (criticProvider == "SteamDB") != (value.Source == "steamreviews") || value.Source == "dekudeals" && !DekuDealsDurationProvider.ValidCriticUrl(criticProvider, value.CriticUrl))) return CatalogServiceResult<GameMetadataApplyDto>.BadRequest("Invalid critic provenance.");
            if (!sameValue) patch[field] = value.Value.ValueKind == JsonValueKind.Number ? value.Value.GetInt32() : value.Value.GetString()!;
            if (field == "critic" && game.CriticProvider != criticProvider) patch["criticProvider"] = criticProvider!;
            else if (sameValue) unchangedFields.Add(field);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (patch.Count > 0)
        {
            var saved = await games.UpdateGameAsync(gameId, JsonSerializer.SerializeToElement(patch, Json), userId);
            if (!saved.Success) return CatalogServiceResult<GameMetadataApplyDto>.BadRequest(saved.Error ?? "Metadata could not be saved.");
        }
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        var updated = await games.GetGameByIdAsync(gameId, userId);
        return updated is null ? CatalogServiceResult<GameMetadataApplyDto>.NotFoundResult("Game unavailable.") : CatalogServiceResult<GameMetadataApplyDto>.Ok(new() { Game = updated, AppliedFields = request.Fields, UnchangedFields = unchangedFields });
    }

    private static bool TryArtworkPreferenceId(string assetId, string role, out int preferenceId)
    {
        const string prefix = "wordmark-";
        var wordmark = role == "logo" && assetId.StartsWith(prefix, StringComparison.Ordinal);
        var digits = wordmark ? assetId.AsSpan(prefix.Length) : assetId.AsSpan();
        if (!int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out preferenceId) || preferenceId <= 0)
            return false;
        // Logo and icon IDs are assigned by separate SteamGridDB endpoints.
        if (wordmark) preferenceId = -preferenceId;
        return true;
    }

    public async Task<CatalogServiceResult<bool>> DismissArtworkAsync(int gameId, int userId, MetadataArtworkPreferenceRequest request, CancellationToken cancellationToken = default)
    {
        var claim = UnprotectArtworkChoice(request.Token, userId, gameId);
        if (claim is null || claim.Source != "steamgriddb" || claim.SteamGridDbId is not > 0
            || !TryArtworkPreferenceId(claim.AssetId, claim.Role, out var assetId))
            return CatalogServiceResult<bool>.BadRequest("Invalid artwork preference.");

        var gameUpdatedAt = await context.Games.AsNoTracking()
            .Where(game => game.Id == gameId && game.UserId == userId)
            .Select(game => (DateTime?)game.UpdatedAt)
            .SingleOrDefaultAsync(cancellationToken);
        if (!gameUpdatedAt.HasValue) return CatalogServiceResult<bool>.NotFoundResult("Game unavailable.");
        if (gameUpdatedAt.Value != claim.UpdatedAt)
            return CatalogServiceResult<bool>.ConflictResult("Game changed. Review artwork alternatives again.");

        var preference = await context.SteamGridDbArtworkDismissals.SingleOrDefaultAsync(item =>
            item.UserId == userId && item.SteamGridDbId == claim.SteamGridDbId.Value
            && item.Role == claim.Role && item.AssetId == assetId, cancellationToken);
        if (request.Dismissed && preference is null)
        {
            context.SteamGridDbArtworkDismissals.Add(new SteamGridDbArtworkDismissal
            {
                UserId = userId,
                SteamGridDbId = claim.SteamGridDbId.Value,
                Role = claim.Role,
                AssetId = assetId,
                CreatedAt = clock.GetUtcNow().UtcDateTime
            });
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                context.Entry(context.SteamGridDbArtworkDismissals.Local.Single(item =>
                    item.UserId == userId && item.SteamGridDbId == claim.SteamGridDbId.Value
                    && item.Role == claim.Role && item.AssetId == assetId)).State = EntityState.Detached;
                if (!await context.SteamGridDbArtworkDismissals.AnyAsync(item =>
                        item.UserId == userId && item.SteamGridDbId == claim.SteamGridDbId.Value
                        && item.Role == claim.Role && item.AssetId == assetId, cancellationToken))
                    throw;
            }
        }
        else if (!request.Dismissed && preference is not null)
        {
            context.SteamGridDbArtworkDismissals.Remove(preference);
            await context.SaveChangesAsync(cancellationToken);
        }
        return CatalogServiceResult<bool>.Ok(request.Dismissed);
    }

    public async Task<bool> ValidateArtworkChoicesAsync(int gameId, int userId, JsonElement gameUpdate, CancellationToken cancellationToken = default)
    {
        if (gameUpdate.ValueKind != JsonValueKind.Object) return false;
        if (!gameUpdate.TryGetProperty("artworkChoiceTokens", out var choices)) return true;
        if (choices.ValueKind != JsonValueKind.Object) return false;
        if (choices.EnumerateObject().Count() > 3) return false;
        var gameUpdatedAt = await context.Games.AsNoTracking()
            .Where(game => game.Id == gameId && game.UserId == userId)
            .Select(game => (DateTime?)game.UpdatedAt)
            .SingleOrDefaultAsync(cancellationToken);
        if (!gameUpdatedAt.HasValue) return false;
        foreach (var choice in choices.EnumerateObject())
        {
            if (!ArtworkRoles.Contains(choice.Name) || choice.Value.ValueKind != JsonValueKind.String
                || !gameUpdate.TryGetProperty(choice.Name, out var selectedValue)
                || selectedValue.ValueKind != JsonValueKind.String)
                return false;
            var claim = UnprotectArtworkChoice(choice.Value.GetString(), userId, gameId);
            if (claim is null || claim.Role != choice.Name || claim.UpdatedAt != gameUpdatedAt.Value
                || claim.Value != selectedValue.GetString())
                return false;
        }
        return true;
    }
}
