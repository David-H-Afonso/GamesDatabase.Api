namespace GamesDatabase.Api.Domain.Entities;

/// <summary>The web sends the photo already cropped to 256 px, so it fits in the account row.</summary>
public static class UserAvatar
{
    public const int MaxLength = 200_000;

    /// <summary>The declared type must be a photo format and match the first bytes of the file.</summary>
    public static bool IsValid(string dataUrl)
    {
        const string prefix = "data:image/", marker = ";base64,";
        var comma = dataUrl.IndexOf(marker, StringComparison.Ordinal);
        if (dataUrl.Length > MaxLength || comma < 0 || !dataUrl.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var bytes = new byte[dataUrl.Length];
        if (!Convert.TryFromBase64String(dataUrl[(comma + marker.Length)..], bytes, out var length)) return false;
        ReadOnlySpan<byte> file = bytes.AsSpan(0, length);
        return dataUrl[prefix.Length..comma] switch
        {
            "jpeg" => file.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }),
            "png" => file.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }),
            "webp" => length > 12 && file.StartsWith("RIFF"u8) && file[8..].StartsWith("WEBP"u8),
            _ => false
        };
    }
}
