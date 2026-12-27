using GamesDatabase.Api.Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GamesDatabase.Api.Controllers;

[ApiController]
[Route("api/steam/replays")]
[Authorize]
public sealed class SteamReplayController(ISteamReplayService replays) : BaseApiController
{
    /// <summary>The Steam Replays kept for the current user, newest first.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken) =>
        CurrentUserId is int userId ? Ok(await replays.ListAsync(userId, cancellationToken)) : Unauthorized();

    /// <summary>Reads from Steam every year that the user shares. The years that Steam does not give stay as they were.</summary>
    [HttpPost("import")]
    public async Task<IActionResult> Import(CancellationToken cancellationToken)
    {
        if (CurrentUserId is not int userId) return Unauthorized();
        return await replays.ImportAsync(userId, cancellationToken) is { } results
            ? Ok(results) : BadRequest(new { code = "steamNotLinked", message = "No Steam account linked" });
    }
}
