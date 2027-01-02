using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GamesDatabase.Api.Controllers;

[ApiController, Authorize]
public sealed class PlaySessionsController(PlaySessionService sessions) : BaseApiController
{
    [HttpGet("api/games/{gameId:int}/play-sessions")]
    public async Task<IActionResult> Game(int gameId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!CurrentUserId.HasValue) return Unauthorized();
        var result = await sessions.ForGame(CurrentUserId.Value, gameId, cancellationToken);
        return result is null ? NotFound() : Ok(result);
    }

    [HttpGet("api/collection/play-sessions")]
    public async Task<IActionResult> Collection([FromQuery] int? year, [FromQuery] int? month, [FromQuery] string? timeZone, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!CurrentUserId.HasValue) return Unauthorized();
        var zone = ReleaseDateMatching.FindTimeZone(timeZone);
        if (year is null or < 1900 or > 2100 || month is null or < 1 or > 12 || zone is null)
            return BadRequest(new { error = "Invalid statistics period." });
        return Ok(await sessions.ForMonth(CurrentUserId.Value, year.Value, month.Value, zone, cancellationToken));
    }
}
