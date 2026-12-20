using System.Buffers.Binary;
using Nephos.ServiceDefaults;

namespace Nephos.Tests;

public sealed class PreviewBundleTests
{
    private static async Task<byte[]> EncodeAsync()
    {
        using var stream = new MemoryStream();
        var source = new PreviewBundle(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(), 4032, 3024,
            [[0xff, 0xd8, 1, 0xff, 0xd9], [0xff, 0xd8, 2, 3, 0xff, 0xd9], [0xff, 0xd8, 4, 0xff, 0xd9]]);
        await source.WriteAsync(stream, CancellationToken.None);
        Assert.Equal(source.Length, stream.Length);
        return stream.ToArray();
    }

    [Fact]
    public async Task Binary_response_preserves_provenance_and_variant_boundaries()
    {
        var bytes = await EncodeAsync();
        using var stream = new MemoryStream(bytes);
        var result = await PreviewBundle.ReadAsync(stream, bytes.Length, CancellationToken.None);
        Assert.Equal(bytes[..32], result.Hash);
        Assert.Equal((4032, 3024), (result.Width, result.Height));
        Assert.Equal(new byte[] { 1, 2, 4 }, result.Variants.Select(v => v[2]));
    }

    [Fact]
    public async Task Rejects_unbounded_invalid_or_incomplete_responses_before_storage()
    {
        var bytes = await EncodeAsync();
        foreach (var (offset, value) in new[] { (32, 0), (36, 64_000_000), (40, -1), (44, 8 * 1024 * 1024 + 1), (52, 0) })
        {
            var invalid = bytes.ToArray();
            BinaryPrimitives.WriteInt32BigEndian(invalid.AsSpan(offset), value);
            await RejectAsync(invalid);
        }
        await RejectAsync(bytes[..^1]);
        await RejectAsync([.. bytes, 0]);
        await RejectAsync(bytes, bytes.Length - 1);

        static async Task RejectAsync(byte[] data, long? length = null)
        {
            using var stream = new MemoryStream(data);
            await Assert.ThrowsAnyAsync<IOException>(() => PreviewBundle.ReadAsync(stream, length, CancellationToken.None));
        }
    }
}
