using System.Security.Cryptography;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Contracts.Steam;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace GamesDatabase.Api.Controllers;

[ApiController]
[Route("api/steam/wishlist/analysis-jobs/{jobId:guid}/browser")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[EnableRateLimiting("dealforge-browser")]
public sealed class SteamWishlistBrowserController(
    SteamWishlistAnalysisJobService jobs, IDataProtectionProvider protection,
    SteamWishlistBrowserPairing pairingCodes) : BaseApiController
{
    private ITimeLimitedDataProtector Pairing => protection.CreateProtector("SteamWishlistBrowser.v1").ToTimeLimitedDataProtector();

    [Authorize]
    [HttpPost("/api/steam/wishlist/browser/pair")]
    public IActionResult PairBrowser() => CurrentUserId is int owner
        ? BrowserToken(owner)
        : Unauthorized();

    [Authorize]
    [HttpPost("/api/steam/wishlist/browser/pair/start")]
    [RequestSizeLimit(1024)]
    public IActionResult StartBrowserPair(SteamWishlistBrowserPairStartRequest request)
    {
        if (CurrentUserId is not int owner) return Unauthorized();
        if (request.Challenge is not { Length: 43 } challenge ||
            !SteamWishlistBrowserPairing.CodePattern().IsMatch(challenge)) return BadRequest();
        var code = pairingCodes.Start(owner, challenge);
        return code is null ? StatusCode(429) : Ok(new { code });
    }

    [AllowAnonymous]
    [HttpPost("/api/steam/wishlist/browser/pair/exchange")]
    [RequestSizeLimit(1024)]
    public IActionResult ExchangeBrowserPair(SteamWishlistBrowserPairExchangeRequest request)
    {
        if (request.Code is not { Length: 43 } code || !SteamWishlistBrowserPairing.CodePattern().IsMatch(code) ||
            request.Verifier is not { Length: >= 43 and <= 128 } verifier ||
            !SteamWishlistBrowserPairing.VerifierPattern().IsMatch(verifier)) return BadRequest();
        return pairingCodes.Exchange(code, verifier) is int owner ? BrowserToken(owner) : Unauthorized();
    }

    [AllowAnonymous]
    [HttpPost("/api/steam/wishlist/browser/lookup")]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Lookup(SteamWishlistBrowserLookupRequest request, CancellationToken token)
    {
        if (ReadOwner(Guid.Empty) is not int owner) return Unauthorized();
        var country = request.Country?.Trim().ToUpperInvariant();
        if (request.AppId <= 0 || request.Name is not { Length: > 0 and <= 500 } name ||
            string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ||
            country is not { Length: 2 } || country.Any(character => character is < 'A' or > 'Z'))
            return BadRequest();
        return Ok(await jobs.LookupBrowserAsync(owner, request.AppId, name.Trim(), country, token));
    }

    private IActionResult BrowserToken(int owner) =>
        Ok(new { token = Pairing.Protect($"browser:{owner}", TimeSpan.FromDays(90)) });

    [Authorize]
    [HttpPost("pair")]
    public async Task<IActionResult> Pair(Guid jobId, CancellationToken token)
    {
        if (CurrentUserId is not int owner) return Unauthorized();
        var job = await jobs.GetAsync(owner, jobId, token);
        if (job is null || job.FinishedAt is not null || !job.Items.Any(item => item.Sources is not null))
            return NotFound();
        return Ok(new { token = Pairing.Protect($"{jobId:N}:{owner}", TimeSpan.FromDays(7)) });
    }

    [AllowAnonymous]
    [HttpPost("claim")]
    [HttpPost("/api/steam/wishlist/browser/claim")]
    public async Task<IActionResult> Claim(Guid jobId, [FromQuery] string? provider, CancellationToken token)
    {
        if (ReadOwner(jobId) is not int owner) return Unauthorized();
        if (provider is not (null or "akp" or "archivedcatalog")) return BadRequest();
        var job = jobId == Guid.Empty ? await jobs.GetCurrentAsync(owner, token) : await jobs.GetAsync(owner, jobId, token);
        if (job is null || job.FinishedAt is not null || job.CancelRequested)
            return jobId == Guid.Empty ? NoContent() : StatusCode(410);
        var task = await jobs.ClaimBrowserAsync(owner, job.Id, token, provider);
        if (task is null && provider is not null &&
            job.Items.Any(item => item.Sources?.TryGetValue(provider, out var source) == true && source.Status == "pending"))
            Response.Headers.RetryAfter = "4";
        if (task is not null) return Ok(task);
        Response.Headers["Retry-After"] = "2";
        return NoContent();
    }

    [AllowAnonymous]
    [HttpPost("report")]
    [HttpPost("/api/steam/wishlist/browser/report")]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> Report(Guid jobId, SteamWishlistBrowserReport report, CancellationToken token)
    {
        if (ReadOwner(jobId) is not int owner) return Unauthorized();
        if (jobId == Guid.Empty)
        {
            var job = await jobs.GetCurrentAsync(owner, token);
            if (job is null || job.FinishedAt is not null || job.CancelRequested) return Conflict();
            jobId = job.Id;
        }
        return await jobs.ReportBrowserAsync(owner, jobId, report, token) ? NoContent() : Conflict();
    }

    private int? ReadOwner(Guid jobId)
    {
        var credential = Request.Headers["X-DealForge-Token"].ToString();
        if (credential.Length is 0 or > 2048) return null;
        try
        {
            var parts = Pairing.Unprotect(credential).Split(':');
            var scope = jobId == Guid.Empty ? "browser" : jobId.ToString("N");
            return parts.Length == 2 && parts[0] == scope && int.TryParse(parts[1], out var owner)
                ? owner : null;
        }
        catch (CryptographicException) { return null; }
    }
}
