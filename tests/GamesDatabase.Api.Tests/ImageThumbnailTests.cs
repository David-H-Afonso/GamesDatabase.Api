using GamesDatabase.Api.Common;
using GamesDatabase.Api.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class ImageThumbnailTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "opencode", "gdb-thumbnail-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(80, 0, 80, 40)]
    [InlineData(0, 30, 60, 30)]
    [InlineData(80, 30, 60, 30)]
    [InlineData(0, 0, 200, 100)]
    public void Static_thumbnails_retain_aspect_ratio_transparency_and_webp_contract(int width, int height, int expectedWidth, int expectedHeight)
    {
        var result = ImageThumbnailEncoder.EncodeWebp(Png(200, 100), width, height);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(result, 0, 4));
        Assert.Equal("WEBP", System.Text.Encoding.ASCII.GetString(result, 8, 4));
        using var decoded = SKBitmap.Decode(result);
        Assert.Equal(expectedWidth, decoded.Width);
        Assert.Equal(expectedHeight, decoded.Height);
        Assert.InRange(decoded.GetPixel(0, 0).Alpha, (byte)118, (byte)122);
    }

    [Fact]
    public void Invalid_payload_and_extreme_aspect_ratio_allocation_are_rejected()
    {
        Assert.Throws<InvalidDataException>(() => ImageThumbnailEncoder.EncodeWebp([1, 2, 3], 40, 40));
        Assert.Throws<InvalidDataException>(() => ImageThumbnailEncoder.EncodeWebp(Png(1, 2000), 2560, 0));
    }

    [Theory]
    [InlineData("cover.png")]
    [InlineData("cover")]
    public async Task Isolated_read_only_artwork_does_not_create_cache_on_the_source_root(string requested)
    {
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(Path.Combine(root, "cover.png"), Png(200, 100));
        var controller = Controller();
        var response = Assert.IsType<FileStreamResult>(await controller.GetOptimizedImage(requested, 80));
        Assert.Equal("image/webp", response.ContentType);
        await using var stream = response.FileStream;
        Assert.False(Directory.Exists(Path.Combine(root, "_proxy_cache")));
        var etag = controller.Response.Headers.ETag.ToString();
        Assert.Contains(ImageThumbnailEncoder.CacheVersion, etag);
        var source = new FileInfo(Path.Combine(root, "cover.png"));
        controller.Request.Headers.IfNoneMatch = $"\"{source.LastWriteTimeUtc.Ticks}-{source.Length}-80-0\"";
        var refreshed = Assert.IsType<FileStreamResult>(await controller.GetOptimizedImage(requested, 80));
        await refreshed.FileStream.DisposeAsync();
        controller.Request.Headers.IfNoneMatch = etag;
        Assert.Equal(304, Assert.IsType<StatusCodeResult>(await controller.GetOptimizedImage(requested, 80)).StatusCode);
    }

    [Theory]
    [InlineData("../cover.png")]
    [InlineData("settings.json")]
    [InlineData("gamesdatabase.db")]
    [InlineData("C:\\private\\cover.png")]
    public async Task Image_route_cannot_serve_parent_paths_or_non_image_files(string path) =>
        Assert.IsType<BadRequestObjectResult>(await Controller().GetOptimizedImage(path, 80));

    [Fact]
    public async Task The_picture_of_a_shared_link_is_served_in_its_own_format()
    {
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "share-card.png");
        await File.WriteAllBytesAsync(file, Png(80, 40));
        Assert.Equal("image/webp", Assert.IsType<FileStreamResult>(await Controller().GetOptimizedImage("share-card.png")).ContentType);
        var response = Assert.IsType<PhysicalFileResult>(await Controller().GetOptimizedImage("share-card.png", original: true));
        Assert.Equal(file, response.FileName);
        Assert.Equal("image/png", response.ContentType);
        Assert.IsType<BadRequestObjectResult>(await Controller().GetOptimizedImage("../share-card.png", original: true));
    }

    [Fact]
    public async Task Animated_gif_remains_original_instead_of_silently_losing_frames()
    {
        byte[] header = [71, 73, 70, 56, 57, 97, 1, 0, 1, 0, 128, 0, 0, 0, 0, 0, 255, 255, 255];
        byte[] frame = [33, 249, 4, 0, 10, 0, 0, 0, 44, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, 68, 1, 0];
        var gif = header.Concat(frame).Concat(frame).Append((byte)59).ToArray();
        Assert.Throws<NotSupportedException>(() => ImageThumbnailEncoder.EncodeWebp(gif, 40, 40));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "hero.gif");
        await File.WriteAllBytesAsync(file, gif);
        var response = Assert.IsType<PhysicalFileResult>(await Controller().GetOptimizedImage("hero.gif", 40));
        Assert.Equal(file, response.FileName);
        Assert.Equal("image/gif", response.ContentType);
        Assert.Equal(gif, await File.ReadAllBytesAsync(file));
    }

    [Fact]
    public async Task Distinct_sizes_are_reused_and_cache_publish_keeps_a_bounded_set_of_complete_files()
    {
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(Path.Combine(root, "cover.png"), Png(200, 100));
        var cache = Path.Combine(root, "thumbs");
        foreach (var width in Enumerable.Range(20, 10))
        {
            var result = Assert.IsType<FileStreamResult>(await Controller(cache).GetOptimizedImage("cover.png", width));
            await using var stream = Assert.IsType<FileStream>(result.FileStream);
            using var image = SKBitmap.Decode(stream);
            Assert.Equal(width, image.Width);
        }

        var stored = Directory.GetFiles(cache);
        Assert.Equal(8, stored.Length);
        Assert.All(stored, file => Assert.EndsWith(".webp", file));
        var expected = Assert.Single(stored, file => file.EndsWith("_29x0.webp", StringComparison.Ordinal));
        var writtenAt = File.GetLastWriteTimeUtc(expected);
        var cached = Assert.IsType<FileStreamResult>(await Controller(cache).GetOptimizedImage("cover", 29));
        await using var cachedStream = Assert.IsType<FileStream>(cached.FileStream);
        Assert.Equal(expected, cachedStream.Name);
        Assert.Equal(writtenAt, File.GetLastWriteTimeUtc(expected));
    }

    [Fact]
    public async Task Oversized_ICO_is_streamed_without_materializing_or_caching_it()
    {
        Directory.CreateDirectory(root);
        var original = Path.Combine(root, "logo.ico");
        // Set the file length without allocating a large managed fixture.
        using (var file = File.Create(original)) file.SetLength(64L * 1024 * 1024 + 1);
        var cache = Path.Combine(root, "thumbs");
        var result = Assert.IsType<PhysicalFileResult>(await Controller(cache).GetOptimizedImage("logo.ico", 100));
        Assert.Equal(original, result.FileName);
        Assert.Equal("image/x-icon", result.ContentType);
        Assert.False(Directory.Exists(cache));
    }

    [Fact]
    public async Task ICO_with_a_bitmap_frame_is_resized_instead_of_served_whole()
    {
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(Path.Combine(root, "logo.ico"), BitmapIcon(64));
        var response = Assert.IsType<FileStreamResult>(await Controller().GetOptimizedImage("logo.ico", 16));
        Assert.Equal("image/webp", response.ContentType);
        await using var stream = response.FileStream;
        using var decoded = SKBitmap.Decode(stream);
        Assert.Equal(16, decoded.Width);
    }

    [Fact]
    public void AVIF_is_left_to_the_browser() =>
        Assert.Throws<NotSupportedException>(() => ImageThumbnailEncoder.EncodeWebp([0, 0, 0, 32, .. "ftypavif"u8, 0, 0, 0, 0], 40, 0));

    // ICONDIR, one entry and a 32 bpp DIB (colour rows followed by the transparency mask).
    private static byte[] BitmapIcon(int size)
    {
        var mask = (size + 31) / 32 * 4 * size;
        var image = 40 + size * size * 4 + mask;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((short)0); writer.Write((short)1); writer.Write((short)1);
        writer.Write((byte)size); writer.Write((byte)size); writer.Write((byte)0); writer.Write((byte)0);
        writer.Write((short)1); writer.Write((short)32); writer.Write(image); writer.Write(22);
        writer.Write(40); writer.Write(size); writer.Write(size * 2); writer.Write((short)1); writer.Write((short)32);
        writer.Write(new byte[24]);
        for (var pixel = 0; pixel < size * size; pixel++) writer.Write(0xFF336699u);
        writer.Write(new byte[mask]);
        writer.Flush();
        return stream.ToArray();
    }

    private ImageProxyController Controller(string? cache = null) => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["NetworkSync:NetworkPath"] = root,
        ["LocalDevelopment:DisableScheduledBackups"] = "true",
        ["ImageSettings:ProxyCachePath"] = cache,
    }).Build(), NullLogger<ImageProxyController>.Instance)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

    private static byte[] Png(int width, int height)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        surface.Canvas.Clear(new SKColor(30, 80, 120, 120));
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
