using System.Net;
using GamesDatabase.Api.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GamesDatabase.Api.Controllers;

/// <summary>Serves public artwork through the API when a browser cannot reach a provider CDN directly.</summary>
[ApiController]
[AllowAnonymous]
[Route("api/artwork-images")]
public sealed class ArtworkImageProxyController(IHttpClientFactory clients, ILogger<ArtworkImageProxyController> logger) : ControllerBase
{
    private const int MaximumImageBytes = 8_000_000;
    private static readonly HashSet<string> SupportedMediaTypes = new(StringComparer.OrdinalIgnoreCase) { "image/png", "image/jpeg", "image/webp", "image/vnd.microsoft.icon", "image/x-icon" };

    [HttpGet("proxy")]
    public async Task<IActionResult> Get([FromQuery] string? url, CancellationToken cancellationToken)
    {
        if (!PublicArtworkUrl.Valid(url)) return BadRequest();
        var uri = new Uri(url!);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("image/png,image/jpeg,image/webp,image/vnd.microsoft.icon,image/x-icon");
        try
        {
            var client = clients.CreateClient("game-artwork-proxy");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound) return NotFound();
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!response.IsSuccessStatusCode || response.RequestMessage?.RequestUri is { } actual && actual != uri
                || mediaType is null || !SupportedMediaTypes.Contains(mediaType)
                || response.Content.Headers.ContentLength > MaximumImageBytes)
                return StatusCode(StatusCodes.Status502BadGateway);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var buffer = new MemoryStream();
            var block = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(block, cancellationToken)) > 0)
            {
                if (buffer.Length + count > MaximumImageBytes) return StatusCode(StatusCodes.Status502BadGateway);
                buffer.Write(block, 0, count);
            }
            if (buffer.Length == 0) return StatusCode(StatusCodes.Status502BadGateway);
            Response.Headers.CacheControl = "public, max-age=86400";
            Response.Headers.XContentTypeOptions = "nosniff";
            return File(buffer.ToArray(), mediaType);
        }
        catch (Exception error) when ((error is HttpRequestException or IOException or OperationCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Artwork image proxy failed for {Host}: {FailureType}", uri.Host, error.GetType().Name);
            return StatusCode(StatusCodes.Status502BadGateway);
        }
    }
}
