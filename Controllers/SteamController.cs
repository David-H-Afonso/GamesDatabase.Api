using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Contracts.Steam;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GamesDatabase.Api.Controllers;

[ApiController]
[Route("api/steam")]
[Authorize]
public class SteamController : BaseApiController
{
    private readonly ISteamProfileService _profile;
    private readonly ISteamSyncService _steamSync;
    private readonly ISteamStoreService _steamStore;
    private readonly ISteamSyncJobService _syncJobs;
    private readonly ISteamArtworkService _artwork;
    private readonly ISteamWishlistAnalysisJobService _wishlistJobs;
    private readonly ISteamWishlistReader _wishlistReader;
    private readonly WishlistSourceRegistry _sources;
    private readonly WishlistLinkPolicy _links;
    private readonly GamesDbContext _db;

    public SteamController(
        ISteamProfileService profile,
        ISteamSyncService steamSync,
        ISteamStoreService steamStore,
        ISteamSyncJobService syncJobs,
        ISteamArtworkService artwork,
        ISteamWishlistAnalysisJobService wishlistJobs,
        ISteamWishlistReader wishlistReader,
        WishlistSourceRegistry sources,
        WishlistLinkPolicy links,
        GamesDbContext db)
    {
        _profile = profile;
        _steamSync = steamSync;
        _steamStore = steamStore;
        _syncJobs = syncJobs;
        _artwork = artwork;
        _wishlistJobs = wishlistJobs;
        _wishlistReader = wishlistReader;
        _sources = sources;
        _links = links;
        _db = db;
    }

    /// <summary>Returns the Steam profile data linked to the current user.</summary>
    [HttpGet("profile")]
    public async Task<IActionResult> GetProfile()
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        var result = await _profile.GetProfileAsync(userId.Value);
        if (result == null) return NotFound(new { message = "No Steam account linked" });
        return Ok(result);
    }

    /// <summary>Unlinks the Steam account from the current user.</summary>
    [HttpDelete("link")]
    public async Task<IActionResult> UnlinkSteam()
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        if (_syncJobs.IsActive(userId.Value)) return Conflict(new { code = "steamSyncBusy", message = "A Steam sync is already running" });
        await _profile.UnlinkSteamAsync(userId.Value);
        return NoContent();
    }

    /// <summary>Links a Steam account manually by SteamID64. Useful for desktop builds where OpenID redirects are not available.</summary>
    [HttpPost("link/manual")]
    public async Task<IActionResult> LinkSteamManually([FromBody] SteamManualLinkRequest request)
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        if (_syncJobs.IsActive(userId.Value)) return Conflict(new { code = "steamSyncBusy", message = "A Steam sync is already running" });
        var result = await _profile.LinkSteamManuallyAsync(userId.Value, request.SteamId);
        if (result == null)
            return BadRequest(new { message = "SteamID must be a 17-digit SteamID64 or a Steam profile URL containing it." });
        return Ok(result);
    }

    /// <summary>Links an existing GDB game to a Steam AppID.</summary>
    [HttpPost("link-game")]
    public async Task<IActionResult> LinkGame([FromBody] SteamLinkGameRequest request)
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        if (_syncJobs.IsActive(userId.Value)) return Conflict(new { code = "steamSyncBusy", message = "A Steam sync is already running" });
        var (success, error, result) = await _profile.LinkGameAsync(userId.Value, request);
        if (!success) return NotFound(new { message = error });
        return Ok(result);
    }

    /// <summary>Returns the user's Steam library with GDB match status.</summary>
    [HttpGet("library")]
    public async Task<IActionResult> GetLibrary()
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        var result = await _profile.GetLibraryAsync(userId.Value);
        if (result == null) return BadRequest(new { message = "No Steam account linked" });
        return Ok(result);
    }

    /// <summary>Imports selected Steam games into GDB.</summary>
    [HttpPost("import")]
    public async Task<IActionResult> ImportGames([FromBody] SteamImportRequest request)
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        if ((request.AppIds == null || request.AppIds.Count == 0) && (request.Games == null || request.Games.Count == 0))
            return BadRequest(new { message = "No AppIDs provided" });

        if (_syncJobs.IsActive(userId.Value)) return Conflict(new { code = "steamSyncBusy", message = "A Steam sync is already running" });
        var result = await _steamSync.ImportLibraryAsync(userId.Value, request);
        return Ok(result);
    }

    /// <summary>Syncs all GDB games that have a SteamAppId for the current user.</summary>
    [HttpPost("sync")]
    public async Task<IActionResult> SyncAll()
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        if (_syncJobs.IsActive(userId.Value)) return Conflict(new { code = "steamSyncBusy", message = "A Steam sync is already running" });
        var result = await _steamSync.SyncAllUserGamesAsync(userId.Value);
        if (!result.Success) return BadRequest(new { message = result.Error });
        return Ok(result);
    }

    /// <summary>Syncs a specific GDB game with its Steam data.</summary>
    [HttpPost("sync/{gameId:int}")]
    public async Task<IActionResult> SyncGame(int gameId)
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        if (_syncJobs.IsActive(userId.Value)) return Conflict(new { code = "steamSyncBusy", message = "A Steam sync is already running" });
        var result = await _steamSync.SyncGameAsync(userId.Value, gameId);
        if (!result.Success) return BadRequest(new { message = result.Error });
        return Ok(result);
    }

    /// <summary>Starts/deduplicates an on-demand sync without waiting for Steam.</summary>
    [HttpPost("sync/jobs")]
    public async Task<IActionResult> StartSyncJob(CancellationToken cancellationToken)
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        var result = await _syncJobs.StartAsync(CurrentUserId.Value, cancellationToken);
        if (result.Error != null)
            return StatusCode(result.Error == "queueFull" ? 429 : result.Error == "serviceStopping" ? 503 : 400, new { code = result.Error, message = result.Error });
        return AcceptedAtAction(nameof(GetSyncJob), new { jobId = result.Job!.Id }, result.Job);
    }

    [HttpGet("wishlist/sources")]
    public IActionResult GetWishlistSources([FromServices] WishlistSourceRegistry sources)
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        return Ok(sources.Sources);
    }

    /// <summary>Link schemes the web may show. Always includes https; other schemes are enabled by the server administrator.</summary>
    [HttpGet("wishlist/link-schemes")]
    public IActionResult GetWishlistLinkSchemes()
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        return Ok(_links.AllowedSchemes);
    }

    /// <summary>Returns the current user's separately stored Steam wishlist.</summary>
    [HttpGet("wishlist")]
    public async Task<IActionResult> GetWishlist(CancellationToken cancellationToken)
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        var items = await _db.SteamWishlistItems.AsNoTracking()
            .Where(item => item.UserId == CurrentUserId.Value && item.RemovedAt == null)
            .OrderBy(item => item.Position).ThenBy(item => item.SteamAppId)
            .Select(item => new SteamWishlistItemDto
            {
                GdbGameId = _db.Games.Where(game => game.UserId == item.UserId && game.SteamAppId == item.SteamAppId)
                    .OrderBy(game => game.Id).Select(game => (int?)game.Id).FirstOrDefault(),
                AppId = item.SteamAppId,
                Name = item.Name,
                Position = item.Position,
                FirstImportedAt = item.FirstImportedAt,
                LastSeenAt = item.LastSeenAt,
                HeaderImageUrl = item.HeaderImageUrl,
                OwnedAt = item.OwnedAt,
                DecisionJson = item.DecisionJson
            }).ToListAsync(cancellationToken);
        foreach (var item in items)
        {
            item.Decision = ReadDecision(item.DecisionJson);
            if (item.Decision is not null) item.Decision.Extra = null;
        }
        return Ok(items);
    }

    private static readonly System.Text.Json.JsonSerializerOptions DecisionJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    private static SteamWishlistDecision? ReadDecision(string? json)
    {
        try { return json is null ? null : System.Text.Json.JsonSerializer.Deserialize<SteamWishlistDecision>(json, DecisionJson); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Finds the header art of the games that do not have it yet.</summary>
    [HttpPost("wishlist/artwork")]
    public async Task<IActionResult> FindWishlistArtwork(CancellationToken cancellationToken)
    {
        if (CurrentUserId is not int owner) return Unauthorized();
        var missing = await _db.SteamWishlistItems
            .Where(item => item.UserId == owner && item.RemovedAt == null && item.HeaderImageUrl == null)
            .Take(2000).ToListAsync(cancellationToken);
        if (missing.Count == 0) return Ok(new Dictionary<int, string>());
        var found = (await _wishlistReader.ReadStoreItemsAsync(missing.Select(item => item.SteamAppId).ToArray(), cancellationToken))
            .ToDictionary(item => item.Key, item => item.Value.Header);
        foreach (var item in missing)
            if (found.TryGetValue(item.SteamAppId, out var url)) item.HeaderImageUrl = url;
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(found);
    }

    /// <summary>Marks a wished game as already owned, which hides it even if Steam keeps it in the wishlist.</summary>
    [HttpPut("wishlist/{appId:int}/owned")]
    public async Task<IActionResult> SetWishlistOwned(int appId, [FromBody] SteamWishlistOwnedRequest request, CancellationToken cancellationToken)
    {
        if (CurrentUserId is not int owner) return Unauthorized();
        var item = await _db.SteamWishlistItems.SingleOrDefaultAsync(value =>
            value.UserId == owner && value.SteamAppId == appId && value.RemovedAt == null, cancellationToken);
        if (item is null) return NotFound();
        item.OwnedAt = request.Owned ? item.OwnedAt ?? DateTime.UtcNow : null;
        item.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(new { item.OwnedAt });
    }

    /// <summary>Saves the recommendation chosen by hand for one game, or goes back to the automatic one.</summary>
    [HttpPut("wishlist/{appId:int}/decision")]
    public async Task<IActionResult> SetWishlistDecision(int appId, [FromBody] SteamWishlistDecision request, CancellationToken cancellationToken)
    {
        if (CurrentUserId is not int owner) return Unauthorized();
        if (request.Action is { } action && (!SteamWishlistDecision.Actions.Contains(action) ||
            request.Country is not { Length: 2 } || !request.Country.All(char.IsAsciiLetterUpper) ||
            request.SteamMinor is < 0 or > 10000000 || request.KeyMinor is < 0 or > 10000000 ||
            request.Currency is { } currency && (currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper)) ||
            request.Alternative is not ("available" or "missing" or "unknown")))
            return BadRequest(new { code = "invalidWishlistDecision" });
        var item = await _db.SteamWishlistItems.SingleOrDefaultAsync(value =>
            value.UserId == owner && value.SteamAppId == appId && value.RemovedAt == null, cancellationToken);
        if (item is null) return NotFound();
        request.Extra = ReadDecision(item.DecisionJson)?.Extra;
        request.DecidedAt = DateTime.UtcNow;
        item.DecisionJson = request.Action is null ? null : System.Text.Json.JsonSerializer.Serialize(request, DecisionJson);
        request.Extra = null;
        item.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(new { decision = request.Action is null ? null : request });
    }

    /// <summary>
    /// Imports a browser-read wishlist. A complete snapshot is required before removed entries
    /// are reconciled; partial/failed reads must be sent with Complete=false and never remove data.
    /// </summary>
    [HttpPost("wishlist/import")]
    public async Task<IActionResult> ImportWishlist([FromBody] SteamWishlistImportRequest request, CancellationToken cancellationToken)
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        if (request.Items is null || request.Items.Count > 2000 ||
            request.Items.Any(item => item.AppId <= 0 || string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 300 || item.Position < 0) ||
            request.Items.Select(item => item.AppId).Distinct().Count() != request.Items.Count ||
            request.Source is not ("steam-browser" or "steam-extension") ||
            request.AnalysisCountry is { } market && (request.Complete || market.Length != 2 || !market.All(char.IsAsciiLetterUpper)) ||
            request.SteamId is { } submitted && (submitted.Length != 17 || !submitted.All(char.IsAsciiDigit)))
            return BadRequest(new { code = "invalidWishlistImport" });

        var userId = CurrentUserId.Value;
        if (!await _db.Users.AsNoTracking().AnyAsync(user => user.Id == userId && user.SteamId != null, cancellationToken))
            return Conflict(new { code = "steamNotLinked" });
        var result = await SaveWishlistImportAsync(userId, request, cancellationToken, request.SteamId);
        return result is null ? Conflict(new { code = "steamAccountChanged" }) : Ok(result);
    }

    /// <summary>Reads all publicly available Steam wishlist pages for the linked account.</summary>
    [HttpPost("wishlist/import-from-steam")]
    public async Task<IActionResult> ImportWishlistFromSteam([FromServices] ISteamApiService steamApi, CancellationToken cancellationToken)
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        var steamId = await _db.Users.AsNoTracking()
            .Where(user => user.Id == CurrentUserId.Value)
            .Select(user => user.SteamId)
            .SingleOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(steamId)) return Conflict(new { code = "steamNotLinked" });

        SteamWishlistReadResult read;
        try
        {
            read = await _wishlistReader.ReadAsync(steamId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { code = "steamWishlistUnavailable", readStatus = "failed" });
        }

        if ((read.Status is "failed" or "blocked" or "unknown") && read.Items.Count == 0)
            return StatusCode(read.Status == "blocked" ? StatusCodes.Status424FailedDependency : StatusCodes.Status502BadGateway,
                new { code = read.Status == "blocked" ? "steamWishlistBlocked" : read.Status == "unknown" ? "steamWishlistUnknown" : "steamWishlistUnavailable", readStatus = read.Status, read.PagesRead });

        var import = await SaveWishlistImportAsync(CurrentUserId.Value, new SteamWishlistImportRequest
        {
            Complete = read.Complete,
            Source = "steam-api",
            Items = read.Items
        }, cancellationToken, steamId, await steamApi.GetOwnedAppIdsAsync(steamId, cancellationToken));
        if (import is null) return Conflict(new { code = "steamAccountChanged" });
        import.ReadStatus = read.Status;
        import.PagesRead = read.PagesRead;
        return Ok(import);
    }

    private async Task<SteamWishlistImportResult?> SaveWishlistImportAsync(
        int userId, SteamWishlistImportRequest request, CancellationToken cancellationToken, string? expectedSteamId = null,
        HashSet<int>? ownedAppIds = null)
    {
        var now = DateTime.UtcNow;
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        if (expectedSteamId is not null && !await _db.Users.AnyAsync(user => user.Id == userId &&
            user.SteamId == expectedSteamId, cancellationToken)) return null;
        var existing = await _db.SteamWishlistItems
            .Where(item => item.UserId == userId)
            .ToDictionaryAsync(item => item.SteamAppId, cancellationToken);

        var added = 0;
        var updated = 0;
        var owned = 0;
        foreach (var incoming in request.Items)
        {
            var name = incoming.Name.Trim();
            var inLibrary = ownedAppIds?.Contains(incoming.AppId) == true;
            if (inLibrary && existing.GetValueOrDefault(incoming.AppId)?.OwnedAt is null) owned++;
            if (!existing.TryGetValue(incoming.AppId, out var item))
            {
                _db.SteamWishlistItems.Add(new SteamWishlistItem
                {
                    UserId = userId,
                    SteamAppId = incoming.AppId,
                    Name = name.Length > 0 ? name : $"App {incoming.AppId}",
                    Position = incoming.Position,
                    HeaderImageUrl = incoming.HeaderImageUrl,
                    OwnedAt = inLibrary ? now : null,
                    FirstImportedAt = now,
                    LastSeenAt = now,
                    UpdatedAt = now
                });
                added++;
                continue;
            }

            // Steam gives no name for some delisted games: the saved one stays.
            if (name.Length == 0) name = item.Name;
            if (item.Name != name || item.Position != incoming.Position || item.RemovedAt.HasValue)
                updated++;
            // Wished again after leaving the list: an old mark no longer says anything about it.
            if (item.RemovedAt.HasValue) (item.OwnedAt, item.DecisionJson) = (null, null);
            item.Name = name;
            item.Position = incoming.Position;
            item.HeaderImageUrl = incoming.HeaderImageUrl ?? item.HeaderImageUrl;
            if (inLibrary) item.OwnedAt ??= now;
            item.LastSeenAt = now;
            item.RemovedAt = null;
            item.UpdatedAt = now;
        }

        var removed = 0;
        if (request.Complete)
        {
            var incomingIds = request.Items.Select(item => item.AppId).ToHashSet();
            var missing = existing.Values.Where(item => item.RemovedAt == null && !incomingIds.Contains(item.SteamAppId));
            foreach (var item in missing)
            {
                item.RemovedAt = now;
                item.UpdatedAt = now;
                removed++;
            }
        }

        if (request.AnalysisCountry is { } market)
            await RestoreWishlistAnalysisAsync(userId, market, request.Items, now, cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new SteamWishlistImportResult
        {
            Total = request.Items.Count,
            Added = added,
            Updated = updated,
            Removed = removed,
            Owned = owned,
            Complete = request.Complete,
            ImportedAt = now,
            Source = request.Source
        };
    }

    private async Task RestoreWishlistAnalysisAsync(int userId, string country, List<SteamWishlistImportItem> incoming,
        DateTime now, CancellationToken token)
    {
        var ids = incoming.Select(item => item.AppId).ToArray();
        var priceDates = await _db.SteamWishlistPriceSnapshots.AsNoTracking()
            .Where(price => price.UserId == userId && price.Country == country && price.Provider == "steam" && ids.Contains(price.SteamAppId))
            .GroupBy(price => price.SteamAppId)
            .Select(group => new { AppId = group.Key, CheckedAt = group.Max(price => price.CheckedAt) })
            .ToDictionaryAsync(price => price.AppId, price => price.CheckedAt, token);
        var saved = (await _wishlistJobs.GetObservationsAsync(userId, country, token)).ToDictionary(item => item.AppId);
        var observations = new List<SteamWishlistAnalysisItemDto>();
        foreach (var item in incoming)
        {
            if (item.Steam is { } price && price.AppId == item.AppId && price.Country == country &&
                price.Provider == "steam" && price.Status == "ok" && ValidImportDate(price.CheckedAt, now) &&
                price.CheckedAt > priceDates.GetValueOrDefault(item.AppId) &&
                (price.IsFree == true && price.FinalMinor is null or 0 ||
                    price.FinalMinor is > 0 and <= 10000000 && price.Currency is { Length: 3 } currency && currency.All(char.IsAsciiLetterUpper)))
            {
                _db.SteamWishlistPriceSnapshots.Add(new()
                {
                    UserId = userId,
                    SteamAppId = item.AppId,
                    Country = country,
                    Provider = "steam",
                    Status = "ok",
                    FinalMinor = price.FinalMinor,
                    Currency = price.Currency,
                    IsFree = price.IsFree,
                    InitialMinor = price.InitialMinor is >= 0 and <= 10000000 ? price.InitialMinor : null,
                    DiscountPercent = price.DiscountPercent is >= 0 and <= 100 ? price.DiscountPercent : null,
                    CheckedAt = price.CheckedAt,
                    SourceUrl = $"https://store.steampowered.com/app/{item.AppId}/"
                });
            }
            var old = saved.GetValueOrDefault(item.AppId);
            var restored = new SteamWishlistAnalysisItemDto
            {
                AppId = item.AppId,
                Name = item.Name.Trim(),
                Status = "ok",
                IsDlc = old?.IsDlc ?? item.IsDlc,
                OnlineHeavy = old?.OnlineHeavy ?? item.OnlineHeavy,
                Sources = new()
            };
            var incomingSources = (item.Sources ?? new()).Where(pair => _sources.Contains(pair.Key)).ToDictionary();
            if (item.Akp is not null) incomingSources["akp"] = item.Akp;
            foreach (var (provider, source) in incomingSources)
            {
                if (source?.CheckedAt is not { } checkedAt || !ValidImportDate(checkedAt, now) ||
                    old?.Sources?.GetValueOrDefault(provider)?.CheckedAt is { } prior && checkedAt <= prior ||
                    source.Status is not ("ok" or "unknown" or "blocked" or "unavailable" or "skipped") ||
                    source.SourceUrl is { } address && (address.Length > 500 || !Uri.TryCreate(address, UriKind.Absolute, out var url) ||
                        url.Scheme != "https" || provider == "akp" && url.Host != "www.allkeyshop.com" || !url.IsDefaultPort || url.UserInfo.Length != 0)) continue;
                if (source.Status == "ok" && provider == "akp" && (source.SourceUrl is null ||
                    source.FinalMinor is not (> 0 and <= 10000000) || source.Currency is not ("EUR" or "USD" or "GBP"))) continue;
                if (provider != "akp" &&
                    (source.BadgeId is { } badge && !_sources.Sources.Single(info => info.Id == provider).Badges.Any(value => value.Id == badge) ||
                     source.Size?.Length > 120 || source.Tags is { Length: > 20 } ||
                     source.Tags?.Any(tag => tag is null || tag.Length > 120) == true ||
                     source.CoverUrl is { } cover && (cover.Length > 500 || !Uri.TryCreate(cover, UriKind.Absolute, out var coverUri) ||
                         coverUri.Scheme != "https" || coverUri.UserInfo.Length != 0))) continue;
                if (new[] { source.Edition, source.Region, source.Merchant, source.Reason }
                    .Any(text => text?.Length > 120)) continue;
                restored.Sources[provider] = new()
                {
                    Status = source.Status,
                    Reason = source.Reason,
                    CheckedAt = checkedAt,
                    SourceUrl = source.SourceUrl,
                    FinalMinor = provider == "akp" && source.Status == "ok" ? source.FinalMinor : null,
                    Currency = provider == "akp" && source.Status == "ok" ? source.Currency : null,
                    Edition = source.Edition,
                    Region = source.Region,
                    Merchant = source.Merchant,
                    BadgeId = provider != "akp" ? source.BadgeId : null,
                    Size = provider != "akp" ? source.Size : null,
                    CoverUrl = provider != "akp" ? source.CoverUrl : null,
                    Tags = provider != "akp" ? source.Tags : null,
                    Links = provider != "akp" ? _links.SanitizeImported(source.Links) : null,
                    AlreadyAvailable = provider != "akp" && source.AlreadyAvailable,
                    UnverifiedGift = provider == "akp" && source.UnverifiedGift is { } gift &&
                        gift.FinalMinor is > 0 and <= 10000000 && gift.Currency is "EUR" or "USD" or "GBP" &&
                        gift.Merchant is { Length: > 0 and <= 120 } &&
                        (source.FinalMinor is null || gift.Currency == source.Currency && gift.FinalMinor < source.FinalMinor)
                        ? gift : null
                };
            }
            if (restored.Sources.Count > 0 || old is null && (restored.IsDlc.HasValue || restored.OnlineHeavy.HasValue))
                observations.Add(restored);
        }
        if (observations.Count > 0)
            _db.SteamWishlistAnalysisJobs.Add(new()
            {
                UserId = userId,
                Country = country,
                ClientRequestId = Guid.NewGuid(),
                RequestHash = "import",
                State = "completed",
                CreatedAt = now,
                UpdatedAt = now,
                FinishedAt = now,
                ItemsJson = System.Text.Json.JsonSerializer.Serialize(observations, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
            });
    }

    private static bool ValidImportDate(DateTime date, DateTime now) =>
        date >= now.AddYears(-2) && date <= now;

    [HttpGet("wishlist/prices")]
    public async Task<IActionResult> GetWishlistPrices([FromQuery] string country = "ES", CancellationToken cancellationToken = default)
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        country = country.ToUpperInvariant();
        if (!System.Text.RegularExpressions.Regex.IsMatch(country, "^[A-Z]{2}$"))
            return BadRequest(new { code = "invalidPriceRequest" });

        var userId = CurrentUserId.Value;
        var latestIds = _db.SteamWishlistPriceSnapshots
            .Where(snapshot => snapshot.UserId == userId && snapshot.Country == country)
            .GroupBy(snapshot => new { snapshot.SteamAppId, snapshot.Provider, snapshot.Country })
            .Select(group => group.Max(snapshot => snapshot.Id));
        var prices = await _db.SteamWishlistPriceSnapshots.AsNoTracking()
            .Where(snapshot => latestIds.Contains(snapshot.Id) &&
                _db.SteamWishlistItems.Any(item => item.UserId == userId && item.SteamAppId == snapshot.SteamAppId && item.RemovedAt == null))
            .OrderBy(snapshot => snapshot.SteamAppId)
            .Select(snapshot => new SteamWishlistPriceDto
            {
                AppId = snapshot.SteamAppId,
                Provider = snapshot.Provider,
                Country = snapshot.Country,
                Status = snapshot.Status,
                FinalMinor = snapshot.FinalMinor,
                InitialMinor = snapshot.InitialMinor,
                Currency = snapshot.Currency,
                DiscountPercent = snapshot.DiscountPercent,
                IsFree = snapshot.IsFree,
                SourceUrl = snapshot.SourceUrl,
                CheckedAt = snapshot.CheckedAt
            }).ToListAsync(cancellationToken);
        if (prices.Any(price => price.Status != "ok"))
        {
            var lastKnownIds = _db.SteamWishlistPriceSnapshots
                .Where(snapshot => snapshot.UserId == userId && snapshot.Country == country && snapshot.Status == "ok" &&
                    snapshot.FinalMinor > 0 && snapshot.Currency != null)
                .GroupBy(snapshot => new { snapshot.SteamAppId, snapshot.Provider })
                .Select(group => group.Max(snapshot => snapshot.Id));
            var lastKnown = await _db.SteamWishlistPriceSnapshots.AsNoTracking()
                .Where(snapshot => lastKnownIds.Contains(snapshot.Id))
                .ToDictionaryAsync(snapshot => (snapshot.SteamAppId, snapshot.Provider), cancellationToken);
            foreach (var price in prices.Where(price => price.Status != "ok"))
            {
                if (!lastKnown.TryGetValue((price.AppId, price.Provider), out var last)) continue;
                price.LastKnownMinor = last.FinalMinor;
                price.LastKnownCurrency = last.Currency;
                price.LastKnownAt = last.CheckedAt;
            }
        }
        var cutoff = DateTime.UtcNow.Date.AddYears(-2);
        var observed = await _db.SteamWishlistPriceSnapshots.AsNoTracking()
            .Where(snapshot => snapshot.UserId == userId && snapshot.Country == country && snapshot.Provider == "steam" &&
                snapshot.Status == "ok" && snapshot.FinalMinor > 0 && snapshot.Currency != null && snapshot.CheckedAt >= cutoff &&
                _db.SteamWishlistItems.Any(item => item.UserId == userId && item.SteamAppId == snapshot.SteamAppId && item.RemovedAt == null))
            .GroupBy(snapshot => new { snapshot.SteamAppId, snapshot.Currency })
            .Select(group => new
            {
                group.Key.SteamAppId,
                group.Key.Currency,
                Lowest = group.Min(snapshot => snapshot.FinalMinor),
                First = group.Min(snapshot => snapshot.CheckedAt),
                Last = group.Max(snapshot => snapshot.CheckedAt)
            }).ToListAsync(cancellationToken);
        var lows = observed.ToDictionary(row => (row.SteamAppId, row.Currency));
        foreach (var price in prices.Where(price => price.Provider == "steam"))
        {
            if (lows.TryGetValue((price.AppId, price.Currency), out var low) && low.First.Date < low.Last.Date)
            {
                price.ObservedLowMinor = low.Lowest;
                price.ObservedSince = low.First;
            }
        }
        return Ok(prices);
    }

    [HttpPost("wishlist/analysis-jobs")]
    public async Task<IActionResult> StartWishlistAnalysis([FromBody] SteamWishlistAnalysisStartRequest request, CancellationToken cancellationToken)
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        var (job, error) = await _wishlistJobs.StartAsync(CurrentUserId.Value, request, cancellationToken);
        if (error is not null)
        {
            var status = error == "wishlistAnalysisQueueFull" ? StatusCodes.Status429TooManyRequests
                : error is "wishlistAnalysisAlreadyActive" or "wishlistAnalysisRequestChanged" ? StatusCodes.Status409Conflict
                : error == "wishlistEmpty" ? StatusCodes.Status400BadRequest
                : StatusCodes.Status400BadRequest;
            return StatusCode(status, new { code = error });
        }
        return AcceptedAtAction(nameof(GetWishlistAnalysis), new { jobId = job!.Id }, job);
    }

    [HttpGet("wishlist/analysis-jobs/current")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetCurrentWishlistAnalysis(CancellationToken cancellationToken)
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        return Ok(await _wishlistJobs.GetCurrentAsync(CurrentUserId.Value, cancellationToken));
    }

    [HttpGet("wishlist/observations")]
    public async Task<IActionResult> GetWishlistObservations([FromQuery] string country = "ES", CancellationToken cancellationToken = default)
    {
        if (CurrentUserId is not int owner) return Unauthorized();
        if (country.Length != 2 || !country.All(char.IsAsciiLetter)) return BadRequest();
        return Ok(await _wishlistJobs.GetObservationsAsync(owner, country.ToUpperInvariant(), cancellationToken));
    }

    [HttpPut("wishlist/{appId:int}/source-override")]
    public async Task<IActionResult> OverrideWishlistSource(int appId, [FromBody] SteamWishlistSourceOverride request,
        CancellationToken token)
    {
        if (CurrentUserId is not int owner) return Unauthorized();
        if (request.Country is not ("ES" or "DE" or "FR" or "GB" or "US") ||
            request.Provider != "akp" && !_sources.Contains(request.Provider) || request.Decision is not ("found" or "missing" or "auto"))
            return BadRequest(new { code = "invalidWishlistOverride" });
        if (request.Decision == "found" && (request.SourceUrl is not { Length: > 0 and <= 500 } address ||
            !Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != "https" ||
            request.Provider == "akp" && (url.Host != "www.allkeyshop.com" || url.AbsolutePath == "/") ||
            !url.IsDefaultPort || url.UserInfo.Length != 0))
            return BadRequest(new { code = "invalidWishlistOverride" });
        await using var transaction = await _db.Database.BeginTransactionAsync(token);
        var game = await _db.SteamWishlistItems.SingleOrDefaultAsync(item =>
            item.UserId == owner && item.SteamAppId == appId && item.RemovedAt == null, token);
        if (game is null) return NotFound();
        var key = $"manual:{appId}:{request.Provider}";
        var existing = await _db.SteamWishlistAnalysisJobs.Where(job =>
            job.UserId == owner && job.Country == request.Country && job.State == "manual" && job.RequestHash == key).ToListAsync(token);
        _db.SteamWishlistAnalysisJobs.RemoveRange(existing);
        if (request.Decision != "auto")
        {
            var now = DateTime.UtcNow;
            var found = request.Decision == "found";
            var row = new SteamWishlistAnalysisItemDto
            {
                AppId = appId,
                Name = game.Name,
                Status = "ok",
                Sources = new()
                {
                    [request.Provider] = new()
                    {
                        Status = "unknown",
                        Reason = found ? "manualFound" : "noExactMatch",
                        CheckedAt = now,
                        SourceUrl = found ? request.SourceUrl : null,
                        CorrectionSource = "manual"
                    }
                }
            };
            _db.SteamWishlistAnalysisJobs.Add(new()
            {
                UserId = owner,
                Country = request.Country,
                State = "manual",
                RequestHash = key,
                ClientRequestId = Guid.NewGuid(),
                CreatedAt = now,
                UpdatedAt = now,
                FinishedAt = now,
                ItemsJson = System.Text.Json.JsonSerializer.Serialize(new[] { row },
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
            });
        }
        await _db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Ok(new { saved = true });
    }

    [HttpGet("wishlist/analysis-jobs/{jobId:guid}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetWishlistAnalysis(Guid jobId, CancellationToken cancellationToken)
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        var job = await _wishlistJobs.GetAsync(CurrentUserId.Value, jobId, cancellationToken);
        return job is null ? NotFound() : Ok(job);
    }

    [HttpDelete("wishlist/analysis-jobs/{jobId:guid}")]
    public async Task<IActionResult> CancelWishlistAnalysis(Guid jobId, CancellationToken cancellationToken)
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        var job = await _wishlistJobs.CancelAsync(CurrentUserId.Value, jobId, cancellationToken);
        return job is null ? NotFound() : Ok(job);
    }

    [HttpGet("sync/jobs/current")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult GetCurrentSyncJob()
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        return Ok(new SteamSyncCurrentJobResponse(_syncJobs.GetCurrent(CurrentUserId.Value)));
    }

    [HttpGet("sync/jobs/{jobId:guid}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult GetSyncJob(Guid jobId)
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        var job = _syncJobs.GetById(CurrentUserId.Value, jobId);
        return job == null ? NotFound() : Ok(job);
    }

    /// <summary>Returns stored achievements for a GDB game.</summary>
    [HttpGet("achievements/{gameId:int}")]
    public async Task<IActionResult> GetAchievements(int gameId)
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        var result = await _profile.GetAchievementsAsync(userId.Value, gameId);
        return Ok(result);
    }

    /// <summary>Returns grouped progress without changing the legacy achievements array.</summary>
    [HttpGet("achievements/{gameId:int}/progress")]
    public async Task<IActionResult> GetAchievementProgress(int gameId)
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();
        var result = await _profile.GetAchievementProgressAsync(userId.Value, gameId);
        return result == null ? NotFound() : Ok(result);
    }

    /// <summary>Returns cached store metadata for a Steam AppID. Fetches from Steam Store if not cached or stale.</summary>
    [HttpGet("app/{appId:int}/metadata")]
    public async Task<IActionResult> GetAppMetadata(int appId)
    {
        var details = await _steamStore.GetOrCacheAppDetailsAsync(appId);
        if (details == null)
            return NotFound(new { message = $"Could not retrieve metadata for AppID {appId}" });
        return Ok(details);
    }

    /// <summary>Read-only artwork candidates for an explicit editor action; never syncs/saves a game.</summary>
    [HttpGet("app/{appId:int}/artwork")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetAppArtwork(int appId, [FromQuery] string? role, CancellationToken cancellationToken)
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        if (appId <= 0) return BadRequest(new { code = "invalidSteamAppId" });
        if (role is not (null or "hero" or "logo" or "cover")) return BadRequest(new { code = "invalidArtworkRole" });
        var result = await _artwork.GetAsync(appId, cancellationToken, role, includeAlternatives: role == "logo");
        return result is null ? NotFound(new { code = "steamArtworkUnavailable" }) : Ok(result);
    }

    /// <summary>SteamDB's rating calculated from Steam's review figures. Nothing is saved.</summary>
    [HttpGet("app/{appId:int}/steamdb-rating")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetSteamDbRating(int appId, CancellationToken cancellationToken)
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        if (appId <= 0) return BadRequest(new { code = "invalidSteamAppId" });
        try
        {
            var reviews = await _steamStore.GetReviewSummaryAsync(appId, cancellationToken);
            return Ok(new { rating = reviews?.SteamDbRating, reviewCount = reviews?.ReviewCount ?? 0 });
        }
        catch (Exception error) when (error is HttpRequestException or System.Text.Json.JsonException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { code = "steamReviewsUnavailable" });
        }
    }

    /// <summary>Suggests GDB games that might match unlinked Steam library games by name similarity.</summary>
    [HttpGet("match-suggestions")]
    public async Task<IActionResult> GetMatchSuggestions()
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        var result = await _profile.GetMatchSuggestionsAsync(userId.Value);
        return Ok(result);
    }

    /// <summary>Suggests Steam Store apps that might match GDB games without a Steam AppID.</summary>
    [HttpGet("store-match-suggestions")]
    public async Task<IActionResult> GetStoreMatchSuggestions()
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        var result = await _profile.GetStoreMatchSuggestionsAsync(userId.Value);
        return Ok(result);
    }

    /// <summary>Stores rejected Steam/GDB suggestion pairs so future searches can offer other matches.</summary>
    [HttpPost("match-suggestions/dismiss")]
    public async Task<IActionResult> DismissMatchSuggestions([FromBody] SteamDismissMatchSuggestionsRequest request)
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        var (dismissed, error) = await _profile.DismissMatchSuggestionsAsync(userId.Value, request);
        if (error != null) return BadRequest(new { message = error });
        return Ok(new { dismissed });
    }

    /// <summary>Offers explicitly reviewed activity references for missing dates; never claims a confirmed story-finish date.</summary>
    [HttpGet("date-suggestions")]
    public async Task<IActionResult> GetDateSuggestions([FromQuery] int? gameId = null, [FromQuery] bool includeStarted = true, [FromQuery] int reviewVersion = 1, [FromQuery] string timeZone = "UTC")
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();
        if (reviewVersion is not (1 or 2) || GamesDatabase.Api.Common.ReleaseDateMatching.FindTimeZone(timeZone) is null) return BadRequest(new { code = "invalidDateReview" });

        var result = await _profile.GetDateSuggestionsAsync(userId.Value, gameId, includeStarted, reviewVersion == 2, timeZone);
        if (result == null) return BadRequest(new { message = "No Steam account linked" });
        return Ok(result);
    }

    [HttpPost("date-suggestions/apply")]
    public async Task<IActionResult> ApplyDateSuggestions([FromBody] SteamApplyDateSuggestionsRequest request)
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        var result = await _profile.ApplyDateSuggestionsAsync(userId.Value, request);
        if (result == null) return BadRequest(new { message = "No date suggestions provided" });
        return Ok(result);
    }

    [HttpPost("date-suggestions/dismiss")]
    public async Task<IActionResult> DismissDateSuggestions([FromBody] SteamDismissDateSuggestionsRequest request)
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        var (dismissed, error) = await _profile.DismissDateSuggestionsAsync(userId.Value, request);
        if (error != null) return BadRequest(new { message = error });
        return Ok(new { dismissed });
    }

    /// <summary>Searches the Steam Store for any game by name (does not require ownership).</summary>
    [HttpGet("store/search")]
    public async Task<IActionResult> SearchStore([FromQuery] string q)
    {
        if (string.IsNullOrWhiteSpace(q) || q.Length < 2)
            return BadRequest(new { message = "La búsqueda debe tener al menos 2 caracteres" });

        var results = await _steamStore.SearchStoreAsync(q);
        return Ok(results);
    }

    /// <summary>Adds a Steam Store game (not necessarily owned) to GDB.</summary>
    [HttpPost("store/add")]
    public async Task<IActionResult> AddStoreGame([FromBody] SteamAddStoreGameRequest request)
    {
        var userId = CurrentUserId;
        if (!userId.HasValue) return Unauthorized();

        if (_syncJobs.IsActive(userId.Value)) return Conflict(new { code = "steamSyncBusy", message = "A Steam sync is already running" });
        if (request.WishlistStatusId.HasValue && !await _db.SteamWishlistItems.AnyAsync(item =>
            item.UserId == userId.Value && item.SteamAppId == request.AppId && item.RemovedAt == null))
            return NotFound(new { code = "wishlistItemNotFound" });
        var result = await _steamSync.AddStoreGameAsync(userId.Value, request.AppId, request.LogoUrl, request.HeroUrl, request.CoverUrl, request.WishlistStatusId);
        return Ok(result);
    }
}
