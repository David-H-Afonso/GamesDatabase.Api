using System.Text.Json;
using System.Text.Json.Serialization;

namespace GamesDatabase.Api.Contracts.Steam;


public class SteamOwnedGamesResponse
{
    [JsonPropertyName("response")]
    public SteamOwnedGamesData? Response { get; set; }
}

public class SteamOwnedGamesData
{
    [JsonPropertyName("game_count")]
    public int GameCount { get; set; }

    [JsonPropertyName("games")]
    public List<SteamOwnedGameRaw>? Games { get; set; }
}

public class SteamOwnedGameRaw
{
    [JsonPropertyName("appid")]
    public int AppId { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("playtime_forever")]
    public int PlaytimeForever { get; set; }

    [JsonPropertyName("playtime_2weeks")]
    public int? Playtime2Weeks { get; set; }

    [JsonPropertyName("rtime_last_played")]
    public long? LastPlayedUnixTime { get; set; }

    [JsonPropertyName("img_icon_url")]
    public string? ImgIconUrl { get; set; }
}

public class SteamPlayerAchievementsResponse
{
    [JsonPropertyName("playerstats")]
    public SteamPlayerStats? PlayerStats { get; set; }
}

public class SteamPlayerStats
{
    [JsonPropertyName("steamID")]
    public string? SteamId { get; set; }

    [JsonPropertyName("gameName")]
    public string? GameName { get; set; }

    [JsonPropertyName("achievements")]
    public List<SteamAchievementRaw>? Achievements { get; set; }

    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public class SteamAchievementRaw
{
    [JsonPropertyName("apiname")]
    public string ApiName { get; set; } = string.Empty;

    [JsonPropertyName("achieved")]
    public int Achieved { get; set; }

    [JsonPropertyName("unlocktime")]
    public long UnlockTime { get; set; }
}

public class SteamGameSchemaResponse
{
    [JsonPropertyName("game")]
    public SteamGameSchemaGame? Game { get; set; }
}

public class SteamGameSchemaGame
{
    [JsonPropertyName("gameName")]
    public string? GameName { get; set; }

    [JsonPropertyName("availableGameStats")]
    public SteamAvailableGameStats? AvailableGameStats { get; set; }
}

public class SteamAvailableGameStats
{
    [JsonPropertyName("achievements")]
    public List<SteamSchemaAchievement>? Achievements { get; set; }
}

public class SteamSchemaAchievement
{
    [JsonPropertyName("name")]
    public string ApiName { get; set; } = string.Empty;

    [JsonPropertyName("defaultvalue")]
    public int DefaultValue { get; set; }

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("hidden")]
    public int Hidden { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("icon")]
    public string? Icon { get; set; }

    [JsonPropertyName("icongray")]
    public string? IconGray { get; set; }
}

public class SteamPlayerSummariesResponse
{
    [JsonPropertyName("response")]
    public SteamPlayerSummariesData? Response { get; set; }
}

public class SteamPlayerSummariesData
{
    [JsonPropertyName("players")]
    public List<SteamPlayerRaw>? Players { get; set; }
}

public class SteamPlayerRaw
{
    [JsonPropertyName("steamid")]
    public string SteamId { get; set; } = string.Empty;

    [JsonPropertyName("personaname")]
    public string PersonaName { get; set; } = string.Empty;

    [JsonPropertyName("avatarfull")]
    public string? AvatarFull { get; set; }

    [JsonPropertyName("profileurl")]
    public string? ProfileUrl { get; set; }

    [JsonPropertyName("communityvisibilitystate")]
    public int CommunityVisibilityState { get; set; }
}


public class SteamStoreAppDetailsWrapper
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("data")]
    public SteamStoreAppData? Data { get; set; }
}

public class SteamStoreAppData
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("is_free")]
    public bool IsFree { get; set; }

    [JsonPropertyName("developers")]
    public List<string>? Developers { get; set; }

    [JsonPropertyName("publishers")]
    public List<string>? Publishers { get; set; }

    [JsonPropertyName("genres")]
    public List<SteamStoreGenre>? Genres { get; set; }

    [JsonPropertyName("categories")]
    public List<SteamStoreCategory>? Categories { get; set; }

    [JsonPropertyName("release_date")]
    public SteamStoreReleaseDate? ReleaseDate { get; set; }

    [JsonPropertyName("metacritic")]
    public SteamStoreMetacritic? Metacritic { get; set; }

    [JsonPropertyName("header_image")]
    public string? HeaderImage { get; set; }

    [JsonPropertyName("background")]
    public string? Background { get; set; }

    [JsonPropertyName("price_overview")]
    public SteamStorePriceOverview? PriceOverview { get; set; }
}

public class SteamStoreGenre
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;
}

public class SteamStoreCategory
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;
}

public class SteamStoreReleaseDate
{
    [JsonPropertyName("coming_soon")]
    public bool ComingSoon { get; set; }

    [JsonPropertyName("date")]
    public string? Date { get; set; }
}

public class SteamStoreMetacritic
{
    [JsonPropertyName("score")]
    public int Score { get; set; }
}

public class SteamStorePriceOverview
{
    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("initial")]
    public long? Initial { get; set; }

    [JsonPropertyName("final")]
    public long? Final { get; set; }

    [JsonPropertyName("discount_percent")]
    public int? DiscountPercent { get; set; }

    [JsonPropertyName("final_formatted")]
    public string? FinalFormatted { get; set; }
}


public class SteamOwnedGameDto
{
    public int AppId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int PlaytimeForever { get; set; }
    public int? Playtime2Weeks { get; set; }
    public DateTime? LastPlayedAt { get; set; }
    public string? IconUrl { get; set; }
}

public class SteamPlayerAchievementsResult
{
    public bool Success { get; set; }
    public bool ProfilePrivate { get; set; }
    public string? Error { get; set; }
    public List<SteamAchievementRaw> Achievements { get; set; } = new();
}

public class SteamGameSchemaDto
{
    public string? GameName { get; set; }
    public List<SteamSchemaAchievement> Achievements { get; set; } = new();
}

public class SteamPlayerSummaryDto
{
    public string SteamId { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public string? AvatarUrl { get; set; }
    public string? ProfileUrl { get; set; }
    public bool IsPublic { get; set; }
}

public class SteamAppDetailsDto
{
    public int AppId { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsFree { get; set; }
    public string? Developer { get; set; }
    public string? Publisher { get; set; }
    public string? GenresJson { get; set; }
    public string? CategoriesJson { get; set; }
    public string? ReleaseDate { get; set; }
    public int? MetacriticScore { get; set; }
    public string? HeaderImageUrl { get; set; }
    public string? BackgroundImageUrl { get; set; }
    public string? Price { get; set; }
}

public class SteamAssetUrlsDto
{
    public string? LogoUrl { get; set; }
    public List<SteamLogoOptionDto>? LogoOptions { get; set; }
    public string? HeroUrl { get; set; }
    public string? CoverUrl { get; set; }
    public List<SteamHeroOptionDto>? HeroOptions { get; set; }
}

public sealed record SteamHeroOptionDto(string Kind, string Url);
public sealed record SteamLogoOptionDto(string Kind, string Url);


public class SteamSyncResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public int GamesUpdated { get; set; }
    public int AchievementsUpdated { get; set; }
    public int TotalGames { get; set; }
    public int ProcessedGames { get; set; }
    public int FailedGames { get; set; }
    public int WarningCount { get; set; }
    public int InfoCount { get; set; }
    public Dictionary<string, int> ReasonCounts { get; set; } = new();
    public List<SteamSyncIssueDto> Issues { get; set; } = [];
    public bool AchievementsSyncSucceeded { get; set; } = true;
    public List<string> Warnings { get; set; } = new();
}

public class SteamImportResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public int Created { get; set; }
    public int Linked { get; set; }
    public int Skipped { get; set; }
    public List<SteamImportedGameDto> ImportedGames { get; set; } = new();
}

public class SteamImportedGameDto
{
    public int AppId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int? GdbGameId { get; set; }
    public string Action { get; set; } = string.Empty; // "created" | "linked" | "skipped"
}


public class SteamImportRequest
{
    public List<int> AppIds { get; set; } = new();
    public List<SteamImportGameRequest> Games { get; set; } = new();
    public bool CreateMissing { get; set; } = true;
}

public sealed class SteamWishlistImportRequest
{
    public string? AnalysisCountry { get; set; }
    public bool Complete { get; set; }
    public string Source { get; set; } = string.Empty;
    public string? SteamId { get; set; }
    public List<SteamWishlistImportItem> Items { get; set; } = [];
}

public sealed record SteamWishlistSourceOverride(string Country, string Provider, string Decision, string? SourceUrl);

public sealed class SteamWishlistImportItem
{
    public SteamWishlistPriceDto? Steam { get; set; }
    public SteamWishlistBrowserObservation? Akp { get; set; }
    public Dictionary<string, SteamWishlistBrowserObservation>? Sources { get; set; }
    public bool? IsDlc { get; set; }
    public bool? OnlineHeavy { get; set; }
    public int AppId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Position { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? HeaderImageUrl { get; set; }
}

/// <summary>A recommendation chosen by hand.</summary>
public sealed class SteamWishlistDecision
{
    public static readonly string[] Actions = ["superDeal", "steamOpportunity", "smallBuy", "keyDeal", "keyshop", "available", "offer", "wait"];

    /// <summary>Null goes back to the automatic recommendation.</summary>
    public string? Action { get; set; }
    public string Country { get; set; } = "ES";
    public int? SteamMinor { get; set; }
    public int? KeyMinor { get; set; }
    public string? Currency { get; set; }
    /// <summary>"available", "missing" or "unknown" when it was chosen.</summary>
    public string Alternative { get; set; } = "unknown";
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
    public DateTime DecidedAt { get; set; }
}

public sealed record SteamWishlistOwnedRequest(bool Owned);

public sealed class SteamWishlistItemDto
{
    public string? HeaderImageUrl { get; set; }
    public DateTime? OwnedAt { get; set; }
    public SteamWishlistDecision? Decision { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DecisionJson { get; set; }
    public int? GdbGameId { get; set; }
    public int AppId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Position { get; set; }
    public DateTime FirstImportedAt { get; set; }
    public DateTime LastSeenAt { get; set; }
}

public sealed class SteamWishlistPriceDto
{
    public long? ObservedLowMinor { get; set; }
    public DateTime? ObservedSince { get; set; }
    /// <summary>The last price that could be read, when the latest check found none.</summary>
    public long? LastKnownMinor { get; set; }
    public string? LastKnownCurrency { get; set; }
    public DateTime? LastKnownAt { get; set; }
    public int AppId { get; set; }
    public string Provider { get; set; } = "steam";
    public string Country { get; set; } = string.Empty;
    public string Status { get; set; } = "unknown";
    public long? FinalMinor { get; set; }
    public long? InitialMinor { get; set; }
    public string? Currency { get; set; }
    public int? DiscountPercent { get; set; }
    public bool? IsFree { get; set; }
    public string? SourceUrl { get; set; }
    public DateTime CheckedAt { get; set; }
}

public sealed class SteamWishlistAnalysisStartRequest
{
    public int? AppId { get; set; }
    public int[]? AppIds { get; set; }
    public Guid ClientRequestId { get; set; }
    public string Country { get; set; } = "ES";
    public bool BrowserSources { get; set; }
}

public class SteamWishlistAnalysisItemDto
{
    public int AppId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Status { get; set; } = "pending";
    public int Attempts { get; set; }
    public string? ErrorCode { get; set; }
    public bool? IsDlc { get; set; }
    public bool? OnlineHeavy { get; set; }
    public bool? IsComingSoon { get; set; }
    public int? SteamReleaseYear { get; set; }
    public Dictionary<string, SteamWishlistBrowserObservation>? Sources { get; set; }
    public SteamWishlistKeyPrices? KeyPrices { get; set; }
}

/// <summary>What gg.deals knows about one game: the cheapest key shop and the cheapest official store, now and ever.</summary>
public sealed class SteamWishlistKeyPrices
{
    public long? KeyshopMinor { get; set; }
    public long? StoreMinor { get; set; }
    public long? LowestKeyshopMinor { get; set; }
    public long? LowestStoreMinor { get; set; }
    public string? Currency { get; set; }
    public string? SourceUrl { get; set; }
    public DateTime CheckedAt { get; set; }
}

public sealed class SteamWishlistBrowserObservation
{
    public string Status { get; set; } = "pending";
    public int Attempts { get; set; }
    public string? Reason { get; set; }
    public string? SourceUrl { get; set; }
    public string? Currency { get; set; }
    public long? FinalMinor { get; set; }
    public string? Edition { get; set; }
    public string? Region { get; set; }
    public string? Merchant { get; set; }
    public string? BadgeId { get; set; }
    public string? Size { get; set; }
    public string? CoverUrl { get; set; }
    public string[]? Tags { get; set; }
    public SteamWishlistSourceLink[]? Links { get; set; }
    public bool AlreadyAvailable { get; set; }
    public DateTime? CheckedAt { get; set; }
    public int? ReleaseYear { get; set; }
    public SteamWishlistUnverifiedGift? UnverifiedGift { get; set; }
    public string? CorrectionSource { get; set; }
    public SteamWishlistBrowserObservation? Previous { get; set; }
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class SteamWishlistSourceLink
{
    public string Id { get; set; } = string.Empty;
    public string LabelEs { get; set; } = string.Empty;
    public string LabelEn { get; set; } = string.Empty;
    public string Href { get; set; } = string.Empty;
}

public sealed record SteamWishlistUnverifiedGift(long FinalMinor, string Currency, string Merchant);
public sealed record SteamWishlistBrowserTask(Guid Lease, string Provider, int AppId, string Name, string Country, bool Probe, string? PreviousUrl = null, bool? IsDlc = null, IReadOnlyList<string>? Upcoming = null);

public sealed record SteamWishlistBrowserReport(Guid Lease, SteamWishlistBrowserObservation Result);

public sealed record SteamWishlistBrowserLookupRequest(int AppId, string? Name, string? Country);
public sealed record SteamWishlistBrowserLookupResult(Dictionary<string, SteamWishlistBrowserObservation> Sources);
public sealed record SteamWishlistBrowserPairStartRequest(string? Challenge);
public sealed record SteamWishlistBrowserPairExchangeRequest(string? Code, string? Verifier);

public sealed class SteamWishlistAnalysisJobDto
{
    public Guid Id { get; set; }
    public string Country { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public bool CancelRequested { get; set; }
    public int Total { get; set; }
    public int Processed { get; set; }
    public int Succeeded { get; set; }
    public int Unknown { get; set; }
    public int Failed { get; set; }
    public int? CurrentAppId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public List<SteamWishlistAnalysisItemDto> Items { get; set; } = [];
}

public sealed class SteamWishlistImportResult
{
    public int Total { get; set; }
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Removed { get; set; }
    /// <summary>Games of this list found in the Steam library for the first time.</summary>
    public int Owned { get; set; }
    public bool Complete { get; set; }
    public string ReadStatus { get; set; } = "complete";
    public int PagesRead { get; set; }
    public DateTime ImportedAt { get; set; }
    public string Source { get; set; } = string.Empty;
}

public sealed class SteamWishlistReadResult
{
    public List<SteamWishlistImportItem> Items { get; set; } = [];
    public bool Complete { get; set; }
    public string Status { get; set; } = "failed";
    public int PagesRead { get; set; }
}

public class SteamImportGameRequest
{
    public int AppId { get; set; }
    public string? LogoUrl { get; set; }
    public string? HeroUrl { get; set; }
    public string? CoverUrl { get; set; }
}

public class SteamLinkGameRequest
{
    public int AppId { get; set; }
    public int GameId { get; set; }
}

public class SteamManualLinkRequest
{
    public string SteamId { get; set; } = string.Empty;
}

public class SteamDismissMatchSuggestionsRequest
{
    public List<SteamDismissMatchSuggestionRequestItem> Suggestions { get; set; } = new();
}

public class SteamDismissMatchSuggestionRequestItem
{
    public int SteamAppId { get; set; }
    public int GdbGameId { get; set; }
}


public class SteamProfileResponse
{
    public string SteamId { get; set; } = string.Empty;
    public string SteamNickname { get; set; } = string.Empty;
    public string? SteamAvatarUrl { get; set; }
    public string? ProfileUrl { get; set; }
    public bool IsPublic { get; set; }
    public DateTime SteamLinkedAt { get; set; }
}

public class SteamAchievementDto
{
    public int Id { get; set; }
    public int SteamAppId { get; set; }
    public string ApiName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool Achieved { get; set; }
    public DateTime? UnlockTime { get; set; }
    public string? IconUrl { get; set; }
    public string? IconGrayUrl { get; set; }
    public bool Hidden { get; set; }
    public int GroupId { get; set; }
    public bool Archived { get; set; }
    public double? GlobalPercent { get; set; }
    public double? ProgressCurrent { get; set; }
    public double? ProgressMin { get; set; }
    public double? ProgressMax { get; set; }
}

public class SteamLibraryGameDto
{
    public int AppId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int PlaytimeForever { get; set; }
    public int? Playtime2Weeks { get; set; }
    public string? IconUrl { get; set; }
    public int? GdbGameId { get; set; }
    public string? GdbGameName { get; set; }
}

public class SteamMatchSuggestionDto
{
    public int SteamAppId { get; set; }
    public string SteamName { get; set; } = string.Empty;
    public string? SteamIconUrl { get; set; }
    public int GdbGameId { get; set; }
    public string GdbGameName { get; set; } = string.Empty;
    public int Confidence { get; set; }
}

public class SteamReviewSummaryDto
{
    public const int MinimumReviews = 10;
    public int ReviewCount { get; set; }
    public int PercentPositive { get; set; }
    /// <summary>SteamDB's published formula: the fewer the reviews, the closer the rating stays to 50. Null with too few of them.</summary>
    public int? SteamDbRating
    {
        get
        {
            if (ReviewCount < MinimumReviews) return null;
            var share = PercentPositive / 100.0;
            return (int)Math.Round(100 * (share - (share - 0.5) * Math.Pow(2, -Math.Log10(ReviewCount + 1))), MidpointRounding.AwayFromZero);
        }
    }
}


public class SteamStoreSearchResponse
{
    [JsonPropertyName("total")]
    public int Total { get; set; }

    [JsonPropertyName("items")]
    public List<SteamStoreSearchItemRaw>? Items { get; set; }
}

public class SteamStoreSearchItemRaw
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    // Steam returns this field as a string ("82"), an empty string, or a number (0),
    // depending on the item, so it is read as raw JSON and normalized by the caller.
    [JsonPropertyName("metascore")]
    public JsonElement? Metascore { get; set; }

    [JsonPropertyName("tiny_image")]
    public string? TinyImage { get; set; }

    [JsonPropertyName("price")]
    public SteamStoreSearchPriceRaw? Price { get; set; }
}

public class SteamDateSuggestionDto
{
    public int ReviewVersion { get; set; } = 2;
    public string ReviewTimeZone { get; set; } = "UTC";
    public int GameId { get; set; }
    public string GameName { get; set; } = string.Empty;
    public int SteamAppId { get; set; }
    public string SteamName { get; set; } = string.Empty;
    public string? SteamIconUrl { get; set; }
    public int? SteamPlaytimeForever { get; set; }
    public string? CurrentStarted { get; set; }
    public string? CurrentFinished { get; set; }
    public string? ProposedStarted { get; set; }
    public string? ProposedFinished { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string? ObservedLastPlayed { get; set; }
    public string? FirstAchievementDate { get; set; }
    public string? LastAchievementDate { get; set; }
    public string StartedSource { get; set; } = string.Empty;
    public string FinishedSource { get; set; } = string.Empty;
    public bool IsFinishedConflict { get; set; }
    public bool IsFinishedSteamManaged { get; set; }
    public List<string> Notes { get; set; } = new();
}

public class SteamApplyDateSuggestionsRequest
{
    public string TimeZone { get; set; } = "UTC";
    public List<SteamApplyDateSuggestionItem> Suggestions { get; set; } = new();
}

public class SteamApplyDateSuggestionItem
{
    public int GameId { get; set; }
    public string? Started { get; set; }
    public string? Finished { get; set; }
    public DateTime? ExpectedUpdatedAt { get; set; }
}

public class SteamDismissDateSuggestionsRequest
{
    public string TimeZone { get; set; } = "UTC";
    public List<SteamDismissDateSuggestionItem> Suggestions { get; set; } = new();
}

public class SteamDismissDateSuggestionItem
{
    public int GameId { get; set; }
    public string? Started { get; set; }
    public string? Finished { get; set; }
    public DateTime? ExpectedUpdatedAt { get; set; }
}

public class SteamApplyDateSuggestionsResponse
{
    public int Updated { get; set; }
    public List<string> Errors { get; set; } = new();
    public List<SteamAppliedDateDto> Applied { get; set; } = new();
    public List<SteamSkippedDateDto> Skipped { get; set; } = new();
}

public sealed record SteamAppliedDateDto(int GameId, string? Started, string? Finished, DateTime UpdatedAt);
public sealed record SteamSkippedDateDto(int GameId, string Reason);

public class SteamStoreSearchPriceRaw
{
    [JsonPropertyName("final_formatted")]
    public string? FinalFormatted { get; set; }

    [JsonPropertyName("discount_percent")]
    public int DiscountPercent { get; set; }

    [JsonPropertyName("initial_formatted")]
    public string? InitialFormatted { get; set; }
}

public class SteamStoreSearchItemDto
{
    public int AppId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? HeroUrl { get; set; }
    public string? CoverUrl { get; set; }
    public string? LogoUrl { get; set; }
    public string? Price { get; set; }
    public int? DiscountPercent { get; set; }
    public string? OriginalPrice { get; set; }
    public int? Metascore { get; set; }
}

public class SteamAddStoreGameRequest
{
    public int? WishlistStatusId { get; set; }
    public int AppId { get; set; }
    public string? LogoUrl { get; set; }
    public string? HeroUrl { get; set; }
    public string? CoverUrl { get; set; }
}
