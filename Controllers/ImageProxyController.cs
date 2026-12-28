using System.Buffers.Binary;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using GamesDatabase.Api.Common;

namespace GamesDatabase.Api.Controllers;

[ApiController]
[Route("game-images")]
[AllowAnonymous]
public class ImageProxyController : ControllerBase
{
    private static readonly string[] _supportedImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".gif", ".ico", ".bmp"];
    private const int MaximumSourceBytes = 64 * 1024 * 1024;
    private const int MaximumCachedSizes = 8;
    // A cold viewport can request many images, each with a large native decode.
    private static readonly SemaphoreSlim ResizeSlots = new(2, 2);
    private static readonly DiagnosticLogThrottle ResizePressureLogs = new();
    private static readonly DiagnosticLogThrottle ResizeFailureLogs = new();
    private static readonly DiagnosticLogThrottle CacheFailureLogs = new();
    private static readonly DiagnosticLogThrottle NasFailureLogs = new();

    // Used when the UNC network path is inaccessible — falls back to fetching
    // the raw image from the NAS HTTP server configured in ImageSettings:BaseUrl.
    private static readonly HttpClient _nasHttpFallback = new(
        new HttpClientHandler { AllowAutoRedirect = true })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    private readonly IConfiguration _configuration;
    private readonly ILogger<ImageProxyController> _logger;

    public ImageProxyController(IConfiguration configuration, ILogger<ImageProxyController> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    [HttpGet("{**imagePath}")]
    [HttpHead("{**imagePath}")]
    public async Task<IActionResult> GetOptimizedImage(
        string imagePath,
        [FromQuery] int w = 0,
        [FromQuery] int h = 0,
        [FromQuery] bool original = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var networkSyncPath = _configuration["NetworkSync:NetworkPath"];
        // Prevent infinite proxy loop: if this request came from our own NAS fallback,
        // don't attempt another fallback — just 404 immediately.
        if (Request.Headers.ContainsKey("X-Image-Proxy"))
            return NotFound();

        if (!IsSafeRelativeImagePath(imagePath))
            return BadRequest("Invalid image path.");

        if (string.IsNullOrWhiteSpace(networkSyncPath))
            return await ProxyFromNasHttpAsync(imagePath, ct);

        var rootFull = Path.GetFullPath(networkSyncPath);
        var requestedFull = Path.GetFullPath(Path.Combine(networkSyncPath, imagePath));
        if (!requestedFull.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(requestedFull, rootFull, StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest("Invalid image path.");
        }

        requestedFull = ResolveExistingImagePath(requestedFull) ?? requestedFull;

        if (!System.IO.File.Exists(requestedFull))
            return await ProxyFromNasHttpAsync(imagePath, ct);

        w = w > 0 ? Math.Clamp(w, 1, 2560) : 0;
        h = h > 0 ? Math.Clamp(h, 1, 2560) : 0;

        // Apps that preview a shared link may not read WebP: they get the file as it is.
        if (original)
        {
            Response.Headers.CacheControl = "no-cache";
            return PhysicalFile(requestedFull, GetMimeType(requestedFull));
        }

        // ETag is derived from the source file's modification time, size and requested
        // dimensions AND encoder version, so a quality/codec change cannot return a
        // false 304 for a thumbnail produced by the previous encoder.
        var sourceInfo = new System.IO.FileInfo(requestedFull);
        var sourceLastModified = sourceInfo.LastWriteTimeUtc;
        var sourceLength = sourceInfo.Length;
        var eTag = $"\"{ImageThumbnailEncoder.CacheVersion}-{sourceLastModified.Ticks}-{sourceLength}-{w}-{h}\"";

        // Respond with 304 if the browser already has the current version.
        var ifNoneMatch = Request.Headers["If-None-Match"].FirstOrDefault();
        if (ifNoneMatch == eTag)
        {
            SetCacheHeaders(eTag, sourceLastModified);
            return StatusCode(304);
        }

        var resolvedRelativePath = Path.GetRelativePath(rootFull, requestedFull);
        var isolated = _configuration.GetValue<bool>("LocalDevelopment:DisableScheduledBackups");
        var configuredCache = _configuration["ImageSettings:ProxyCachePath"];
        // Local verification may read NAS artwork, never create/delete its production cache.
        var cacheRoot = !string.IsNullOrWhiteSpace(configuredCache)
            && Path.IsPathFullyQualified(configuredCache)
            && (!isolated || !configuredCache.StartsWith(@"\\", StringComparison.Ordinal))
            ? Path.GetFullPath(configuredCache)
            : isolated ? null : Path.Combine(rootFull, "_proxy_cache");
        var cacheDir = cacheRoot is null ? null : Path.Combine(cacheRoot, Path.GetDirectoryName(resolvedRelativePath) ?? "");
        // Include ticks + file size in the cache filename so a replaced file (even with
        // preserved timestamp) always gets a fresh cache entry without timestamp comparisons.
        var cachePrefix = $"{Path.GetFileNameWithoutExtension(resolvedRelativePath)}_{ImageThumbnailEncoder.CacheVersion}_";
        var cacheFile = $"{cachePrefix}{sourceLastModified.Ticks}_{sourceLength}_{w}x{h}.webp";
        var cachePath = cacheDir is null ? null : Path.Combine(cacheDir, cacheFile);

        FileStreamResult? Cached()
        {
            if (cachePath is null || !System.IO.File.Exists(cachePath)) return null;
            try
            {
                var stream = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, useAsync: true);
                SetCacheHeaders(eTag, sourceLastModified);
                return File(stream, "image/webp");
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        }

        PhysicalFileResult Original()
        {
            SetCacheHeaders(eTag, sourceLastModified);
            return PhysicalFile(requestedFull, GetMimeType(requestedFull));
        }

        if (Cached() is { } cached) return cached;
        if (sourceLength > MaximumSourceBytes)
        {
            if (ResizeFailureLogs.TryLog(out var suppressed))
                _logger.LogWarning("Image resize skipped: input {SourceBytes} bytes exceeds budget {MaximumBytes}; request {RequestId}, suppressed {SuppressedCount}",
                    sourceLength, MaximumSourceBytes, HttpContext.TraceIdentifier, suppressed);
            return Original();
        }
        if (!await ResizeSlots.WaitAsync(TimeSpan.FromSeconds(2), ct))
        {
            // Avoid making a temporary overload cache an unresized response as a thumbnail.
            if (ResizePressureLogs.TryLog(out var suppressed))
                _logger.LogWarning("Image resize queue saturated: serving original after 2 seconds; input {SourceBytes} bytes, target {Width}x{Height}, request {RequestId}, suppressed {SuppressedCount}",
                    sourceLength, w, h, HttpContext.TraceIdentifier, suppressed);
            Response.Headers.CacheControl = "no-store";
            return PhysicalFile(requestedFull, GetMimeType(requestedFull));
        }

        try
        {
            if (Cached() is { } filled) return filled;
            await using var input = new FileStream(requestedFull, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, useAsync: true);
            var length = input.Length;
            if (length > MaximumSourceBytes) return Original();
            var rawBytes = new byte[(int)length];
            await input.ReadExactlyAsync(rawBytes, ct);
            ct.ThrowIfCancellationRequested();
            var source = Path.GetExtension(requestedFull).Equals(".ico", StringComparison.OrdinalIgnoreCase)
                ? LargestIcoFrameOrOriginal(rawBytes) : rawBytes.AsSpan();
            var bytes = ImageThumbnailEncoder.EncodeWebp(source, w, h);
            ct.ThrowIfCancellationRequested();

            if (cacheDir is not null && cachePath is not null)
            {
                var temporary = $"{cachePath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    Directory.CreateDirectory(cacheDir);
                    await System.IO.File.WriteAllBytesAsync(temporary, bytes, ct);
                    System.IO.File.Move(temporary, cachePath, overwrite: true);
                    // Retain distinct sizes without allowing unbounded variants on disk.
                    var older = new DirectoryInfo(cacheDir).EnumerateFiles($"{cachePrefix}*.webp")
                        .Where(entry => entry.Name != cacheFile)
                        .OrderByDescending(entry => entry.LastWriteTimeUtc).ThenBy(entry => entry.Name, StringComparer.Ordinal)
                        .Skip(MaximumCachedSizes - 1);
                    foreach (var entry in older) entry.Delete();
                }
                catch (Exception cacheEx) when (cacheEx is IOException or UnauthorizedAccessException)
                {
                    if (CacheFailureLogs.TryLog(out var suppressed))
                        _logger.LogWarning("Image disk cache unavailable ({FailureType}); request {RequestId}, suppressed {SuppressedCount}",
                            cacheEx.GetType().Name, HttpContext.TraceIdentifier, suppressed);
                }
                finally
                {
                    try { System.IO.File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
                if (Cached() is { } stored) return stored;
            }
            SetCacheHeaders(eTag, sourceLastModified);
            return File(new MemoryStream(bytes, writable: false), "image/webp");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (NotSupportedException) { return Original(); } // Preserve animation.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            if (ResizeFailureLogs.TryLog(out var suppressed))
                _logger.LogWarning("Image resize failed ({FailureType}); serving original, input {SourceBytes} bytes, target {Width}x{Height}, request {RequestId}, suppressed {SuppressedCount}",
                    ex.GetType().Name, sourceLength, w, h, HttpContext.TraceIdentifier, suppressed);
            return Original();
        }
        finally { ResizeSlots.Release(); }
    }

    // Falls back to the configured NAS HTTP server when the UNC path is inaccessible
    // (e.g. credential conflict error 1219 on Windows prevents direct file access).
    private async Task<IActionResult> ProxyFromNasHttpAsync(string imagePath, CancellationToken ct)
    {
        var nasHttpBase = _configuration["ImageSettings:BaseUrl"]?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(nasHttpBase))
            return NotFound();

        if (!IsSafeRelativeImagePath(imagePath))
            return BadRequest("Invalid image path.");

        var candidatePaths = GetImagePathCandidates(imagePath);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_nasHttpFallback.Timeout);
        try
        {
            var addLoopPreventionHeader = IsSameRequestHost(nasHttpBase);
            foreach (var candidatePath in candidatePaths)
            {
                var url = $"{nasHttpBase}/game-images/{ToUrlPath(candidatePath)}";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (addLoopPreventionHeader)
                    request.Headers.TryAddWithoutValidation("X-Image-Proxy", "true");
                using var resp = await _nasHttpFallback.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (!resp.IsSuccessStatusCode) continue;

                await using var stream = await resp.Content.ReadAsStreamAsync(deadline.Token);
                Response.ContentType = resp.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
                Response.ContentLength = resp.Content.Headers.ContentLength;
                await stream.CopyToAsync(Response.Body, deadline.Token);
                return new EmptyResult();
            }

            return NotFound();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or UriFormatException)
        {
            if (NasFailureLogs.TryLog(out var suppressed))
                _logger.LogWarning("Image HTTP fallback failed ({FailureType}, upstream status {UpstreamStatus}, deadline reached {TimedOut}); request {RequestId}, suppressed {SuppressedCount}",
                    ex.GetType().Name, (int?)(ex as HttpRequestException)?.StatusCode, deadline.IsCancellationRequested, HttpContext.TraceIdentifier, suppressed);
            if (Response.HasStarted)
            {
                HttpContext.Abort();
                return new EmptyResult();
            }
            Response.ContentLength = null;
            Response.ContentType = null;
            return NotFound();
        }
    }

    private bool IsSameRequestHost(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
        && string.Equals(uri.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase)
        && uri.Port == Request.Host.Port;

    private static string? ResolveExistingImagePath(string requestedFull)
    {
        if (System.IO.File.Exists(requestedFull))
            return requestedFull;

        foreach (var candidate in GetImagePathCandidates(requestedFull).Skip(1))
        {
            if (System.IO.File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static IEnumerable<string> GetImagePathCandidates(string path)
    {
        yield return path;

        var directory = Path.GetDirectoryName(path);
        var fileName = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(fileName))
            yield break;

        foreach (var extension in _supportedImageExtensions)
        {
            var candidate = string.IsNullOrEmpty(directory)
                ? fileName + extension
                : Path.Combine(directory, fileName + extension);

            if (!string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase))
                yield return candidate;
        }
    }

    private static bool IsSafeRelativeImagePath(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || Path.IsPathRooted(imagePath)
            || imagePath.StartsWith('\\') || imagePath.Length > 1 && imagePath[1] == ':')
            return false;

        var extension = Path.GetExtension(imagePath);
        if (!_supportedImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)
            && !(extension.Length == 0 && new[] { "cover", "hero", "logo" }.Contains(Path.GetFileName(imagePath), StringComparer.OrdinalIgnoreCase)))
            return false;

        return imagePath
            .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .All(segment => segment != "." && segment != "..");
    }

    private static string ToUrlPath(string imagePath) =>
        string.Join('/', imagePath
            .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString));

    private static ReadOnlySpan<byte> LargestIcoFrameOrOriginal(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 22 || bytes[0] != 0 || bytes[1] != 0 || bytes[2] != 1 || bytes[3] != 0) return bytes;
        int count = bytes[4] | (bytes[5] << 8);
        if (count <= 0 || count > 256) return bytes;

        int bestOffset = 0, bestSize = 0;
        for (int i = 0; i < count; i++)
        {
            int entry = 6 + i * 16;
            if (entry + 16 > bytes.Length) break;
            int size = BinaryPrimitives.ReadInt32LittleEndian(bytes[(entry + 8)..]);
            int offset = BinaryPrimitives.ReadInt32LittleEndian(bytes[(entry + 12)..]);
            if (size <= bestSize || offset < 0 || offset > bytes.Length || size > bytes.Length - offset) continue;
            bestOffset = offset;
            bestSize = size;
        }
        // Only a PNG frame is a complete image by itself. A BMP frame lacks its file header, so
        // the whole ICO goes to the decoder instead.
        ReadOnlySpan<byte> png = [0x89, 0x50, 0x4E, 0x47];
        return bestSize > 0 && bytes.Slice(bestOffset, bestSize).StartsWith(png) ? bytes.Slice(bestOffset, bestSize) : bytes;
    }

    private void SetCacheHeaders(string eTag, DateTime lastModified)
    {
        // max-age=60: browser serves from cache with zero requests for the first minute
        //             (covers the typical "go to details and come back" session pattern).
        // stale-while-revalidate=604800: after 60 s the cached image is served instantly
        //             without blocking render, while a background conditional GET (If-None-Match)
        //             refreshes the cache entry. Changed images appear on the very next visit
        //             after the background revalidation completes — no 200-request waterfall.
        Response.Headers["Cache-Control"] = "public, max-age=60, stale-while-revalidate=604800";
        Response.Headers["ETag"] = eTag;
        Response.Headers["Last-Modified"] = lastModified.ToString("R");
    }

    private static string GetMimeType(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".ico" => "image/x-icon",
            ".bmp" => "image/bmp",
            _ => "application/octet-stream",
        };
}
