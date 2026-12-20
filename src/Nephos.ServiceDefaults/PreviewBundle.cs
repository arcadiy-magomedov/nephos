using System.Buffers.Binary;

namespace Nephos.ServiceDefaults;

internal sealed record PreviewBundle(byte[] Hash, int Width, int Height, byte[][] Variants)
{
    public const string MediaType = "application/vnd.nephos.previews.v1+octet-stream";
    private const int HeaderSize = 40; // SHA-256 and two big-endian dimensions
    public const int MaximumBytes = 12 * 1024 * 1024;
    private static int PrefixSize => HeaderSize + PreviewSizes.All.Length * 4;
    public int Length => PrefixSize + Variants.Sum(v => v.Length);

    public async Task WriteAsync(Stream stream, CancellationToken token)
    {
        var prefix = new byte[PrefixSize];
        Hash.CopyTo(prefix, 0);
        BinaryPrimitives.WriteInt32BigEndian(prefix.AsSpan(32), Width);
        BinaryPrimitives.WriteInt32BigEndian(prefix.AsSpan(36), Height);
        for (var i = 0; i < Variants.Length; i++)
            BinaryPrimitives.WriteInt32BigEndian(prefix.AsSpan(HeaderSize + i * 4), Variants[i].Length);
        await stream.WriteAsync(prefix, token);
        foreach (var variant in Variants)
            await stream.WriteAsync(variant, token);
    }

    public static async Task<PreviewBundle> ReadAsync(Stream stream, long? contentLength, CancellationToken token)
    {
        var prefix = new byte[PrefixSize];
        await stream.ReadExactlyAsync(prefix, token);
        var width = BinaryPrimitives.ReadInt32BigEndian(prefix.AsSpan(32));
        var height = BinaryPrimitives.ReadInt32BigEndian(prefix.AsSpan(36));
        if (width <= 0 || height <= 0 || (long)width * height > 64_000_000)
            throw new IOException("Invalid preview source dimensions.");

        var variants = new byte[PreviewSizes.All.Length][];
        var total = PrefixSize;
        for (var i = 0; i < variants.Length; i++)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(prefix.AsSpan(HeaderSize + i * 4));
            if (length is < 4 or > 8 * 1024 * 1024 || length > MaximumBytes - total)
                throw new IOException("Preview exceeds the response budget.");
            total += length;
            var bytes = new byte[length];
            await stream.ReadExactlyAsync(bytes, token);
            if (bytes[0] != 0xff || bytes[1] != 0xd8 || bytes[^2] != 0xff || bytes[^1] != 0xd9)
                throw new IOException("Invalid preview JPEG.");
            variants[i] = bytes;
        }
        if (contentLength is not null && total != contentLength || await stream.ReadAsync(prefix.AsMemory(0, 1), token) != 0)
            throw new IOException("Unexpected preview response length.");
        return new(prefix[..32], width, height, variants);
    }
}
