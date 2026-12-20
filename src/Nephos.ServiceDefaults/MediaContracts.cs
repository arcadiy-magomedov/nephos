using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Nephos.ServiceDefaults;

public static class MediaProtocol
{
    public const long MaxUploadBytes = 8L * 1024 * 1024 * 1024;
    public static readonly ActivitySource Activities = new("Nephos.Media");

    private static readonly HashSet<string> SupportedUploadMediaTypes = new(StringComparer.Ordinal)
    {
        // Photos
        "image/jpeg", "image/png", "image/heic", "image/heif", "image/webp", "image/gif",
        // Videos / cinema
        "video/mp4", "video/quicktime", "video/x-matroska", "video/webm",
        // Books / documents
        "application/pdf", "application/epub+zip",
        // Audio
        "audio/mpeg", "audio/flac", "audio/mp4", "audio/ogg",
        // Opaque non-executable binary fallback (active web formats like text/html & image/svg+xml stay rejected)
        "application/octet-stream"
    };

    public static bool IsSupportedUploadMediaType(string mediaType) =>
        SupportedUploadMediaTypes.Contains(mediaType);

    public static bool IsInternal(HttpContext context, IConfiguration configuration, string keyName = "Services:Key")
    {
        var expected = configuration[keyName]
            ?? throw new InvalidOperationException($"{keyName} is required.");
        var provided = context.Request.Headers["X-Nephos-Service-Key"].ToString();
        return expected.Length >= 32 && provided.Length <= 512 && CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)), SHA256.HashData(Encoding.UTF8.GetBytes(provided)));
    }

}
