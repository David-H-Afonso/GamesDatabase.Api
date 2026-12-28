using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace GamesDatabase.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public sealed class PlaylistsController(IPlaylistService playlistService) : BaseApiController
{
    [HttpGet("groups")]
    public async Task<IActionResult> GetGroups() => Ok(await playlistService.GetGroupsAsync(GetCurrentUserIdOrDefault(1)));

    [HttpPost("groups")]
    public async Task<IActionResult> CreateGroup(PlaylistGroupSaveDto dto)
    {
        var result = await playlistService.SaveGroupAsync(null, dto, GetCurrentUserIdOrDefault(1));
        return result.Success ? Ok(result.Data) : result.Conflict ? Conflict(result.Error) : BadRequest(result.Error);
    }

    [HttpPost("groups/reorder")]
    public async Task<IActionResult> ReorderGroups(ReorderPlaylistsDto dto)
    {
        var result = await playlistService.ReorderGroupsAsync(dto, GetCurrentUserIdOrDefault(1));
        return result.Success ? Ok() : ErrorResult(result);
    }

    [HttpPut("groups/{id}")]
    public async Task<IActionResult> UpdateGroup(int id, PlaylistGroupSaveDto dto)
    {
        var result = await playlistService.SaveGroupAsync(id, dto, GetCurrentUserIdOrDefault(1));
        return result.Success ? Ok(result.Data) : result.NotFound ? NotFound(result.Error) : result.Conflict ? Conflict(result.Error) : BadRequest(result.Error);
    }

    [HttpDelete("groups/{id}")]
    public async Task<IActionResult> DeleteGroup(int id)
    {
        var result = await playlistService.DeleteGroupAsync(id, GetCurrentUserIdOrDefault(1));
        return result.Success ? NoContent() : ErrorResult(result);
    }

    [HttpPost("{id}/move")]
    public async Task<IActionResult> MovePlaylist(int id, PlaylistMoveDto dto)
    {
        var result = await playlistService.MovePlaylistAsync(id, dto, GetCurrentUserIdOrDefault(1));
        return result.Success ? Ok() : ErrorResult(result);
    }

    [HttpPut("{id:int}/pin")]
    public async Task<IActionResult> PinPlaylist(int id, PlaylistPinDto dto)
    {
        var result = await playlistService.SetPinnedAsync(id, dto.Pinned, GetCurrentUserIdOrDefault(1));
        return result.Success ? NoContent() : ErrorResult(result);
    }

    [HttpGet("{id:int}/fit/{gameId:int}")]
    public async Task<IActionResult> GetFit(int id, int gameId)
    {
        var result = await playlistService.GetFitAsync(id, gameId, GetCurrentUserIdOrDefault(1));
        return result.Success ? Ok(result.Data) : result.NotFound ? NotFound(result.Error) : BadRequest(result.Error);
    }

    [HttpPost("{id:int}/opened")]
    public async Task<IActionResult> PlaylistOpened(int id)
    {
        var result = await playlistService.RecordOpenedAsync(id, GetCurrentUserIdOrDefault(1));
        return result.Success ? NoContent() : ErrorResult(result);
    }

    [HttpGet]
    public async Task<ActionResult<IEnumerable<PlaylistSummaryDto>>> GetPlaylists() => Ok(await playlistService.GetPlaylistsAsync(GetCurrentUserIdOrDefault(1)));

    [HttpGet("shelves")]
    public async Task<ActionResult<PlaylistShelvesDto>> GetShelves([FromQuery] int preview = 18) =>
        Ok(await playlistService.GetShelvesAsync(GetCurrentUserIdOrDefault(1), Math.Clamp(preview, 1, 40)));

    [HttpPost("preview")]
    public async Task<IActionResult> Preview(PlaylistPreviewRequest request)
    {
        if (!CurrentUserId.HasValue) return Unauthorized();
        var result = await playlistService.PreviewAsync(request, CurrentUserId.Value);
        return result.Success ? Ok(result.Data) : BadRequest(new { error = result.Error });
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<PlaylistDto>> GetPlaylist(int id)
    {
        var playlist = await playlistService.GetPlaylistByIdAsync(id, GetCurrentUserIdOrDefault(1));
        return playlist is null ? NotFound("Playlist no encontrada.") : Ok(playlist);
    }

    [HttpPost]
    public async Task<ActionResult<PlaylistDto>> CreatePlaylist(PlaylistCreateDto dto)
    {
        var result = await playlistService.CreatePlaylistAsync(dto, GetCurrentUserIdOrDefault(1));
        return ToActionResult(result, nameof(GetPlaylist));
    }

    [HttpPost("{id:int}/duplicate")]
    public async Task<ActionResult<PlaylistDto>> DuplicatePlaylist(int id, PlaylistDuplicateDto dto)
    {
        if (CurrentUserId is not > 0) return Unauthorized();
        return ToActionResult(await playlistService.DuplicatePlaylistAsync(id, dto, CurrentUserId.Value), nameof(GetPlaylist));
    }

    [HttpPut("{id}")]
    public async Task<ActionResult<PlaylistDto>> UpdatePlaylist(int id, PlaylistUpdateDto dto)
    {
        var result = await playlistService.UpdatePlaylistAsync(id, dto, GetCurrentUserIdOrDefault(1));
        return ToActionResult(result);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeletePlaylist(int id)
    {
        var result = await playlistService.DeletePlaylistAsync(id, GetCurrentUserIdOrDefault(1));
        return result.Success ? NoContent() : ErrorResult(result);
    }

    [HttpPost("reorder")]
    public async Task<IActionResult> ReorderPlaylists(ReorderPlaylistsDto dto)
    {
        var result = await playlistService.ReorderPlaylistsAsync(dto, GetCurrentUserIdOrDefault(1));
        return result.Success ? Ok() : ErrorResult(result);
    }

    [HttpGet("{id}/export")]
    public async Task<ActionResult<PlaylistTransferDto>> ExportPlaylist(int id, [FromQuery] PlaylistExportReference reference = PlaylistExportReference.Id)
    {
        var result = await playlistService.ExportPlaylistAsync(id, reference, GetCurrentUserIdOrDefault(1));
        return result.Success ? Ok(result.Data) : result.NotFound ? NotFound(result.Error) : result.Conflict ? Conflict(result.Error) : result.StatusCode == 500 ? StatusCode(500, result.Error) : BadRequest(result.Error);
    }

    [HttpPost("import")]
    public async Task<ActionResult<PlaylistDto>> ImportPlaylist(PlaylistTransferDto dto)
    {
        var result = await playlistService.ImportPlaylistAsync(dto, GetCurrentUserIdOrDefault(1));
        return ToActionResult(result);
    }

    [HttpPost("{id}/items")]
    public async Task<ActionResult<PlaylistDto>> AddItem(int id, AddPlaylistItemDto dto)
    {
        var result = await playlistService.AddItemAsync(id, dto, GetCurrentUserIdOrDefault(1));
        return ToActionResult(result);
    }

    [HttpPost("{id:int}/items/batch")]
    public async Task<ActionResult<PlaylistDto>> AddGames(int id, PlaylistGamesDto dto)
    {
        if (CurrentUserId is not > 0) return Unauthorized();
        return ToActionResult(await playlistService.AddGamesAsync(id, dto, CurrentUserId.Value));
    }

    [HttpPost("{id:int}/items/remove")]
    public async Task<ActionResult<PlaylistDto>> RemoveGames(int id, PlaylistGamesDto dto)
    {
        if (CurrentUserId is not > 0) return Unauthorized();
        return ToActionResult(await playlistService.RemoveGamesAsync(id, dto, CurrentUserId.Value));
    }

    [HttpDelete("{id}/items/{itemId}")]
    public async Task<ActionResult<PlaylistDto>> RemoveItem(int id, int itemId)
    {
        var result = await playlistService.RemoveItemAsync(id, itemId, GetCurrentUserIdOrDefault(1));
        return ToActionResult(result);
    }

    [HttpPost("{id}/items/reorder")]
    public async Task<IActionResult> ReorderItems(int id, ReorderPlaylistItemsDto dto)
    {
        var result = await playlistService.ReorderItemsAsync(id, dto, GetCurrentUserIdOrDefault(1));
        return result.Success ? Ok() : ErrorResult(result);
    }

    private ActionResult<PlaylistDto> ToActionResult(CatalogServiceResult<PlaylistDto> result, string? actionName = null)
    {
        if (result.Success) return actionName is null ? Ok(result.Data) : CreatedAtAction(actionName, new { id = result.Data!.Id }, result.Data);
        return result.NotFound ? NotFound(result.Error) : result.Conflict ? Conflict(result.Error) : result.StatusCode == 500 ? StatusCode(500, result.Error) : BadRequest(result.Error);
    }

    private IActionResult ErrorResult(CatalogServiceResult result) => result.NotFound ? NotFound(result.Error) : result.StatusCode == 500 ? StatusCode(500, result.Error) : BadRequest(result.Error);
}
