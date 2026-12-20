using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Nephos.ServiceDefaults;
using NetVips;
using static NetVips.Enums;

namespace Nephos.Renderer;

internal static partial class Render
{
    // IccTransform silently substitutes a built-in profile for malformed embedded profiles.
    [LibraryImport("libvips.so.42", EntryPoint = "vips_icc_is_compatible_profile")]
    private static partial int CompatibleProfile(Image image, ReadOnlySpan<byte> profile, nuint length);

    internal static PreviewBundle Create(byte[] source)
    {
        NetVips.NetVips.Concurrency = 1;
        Cache.Max = 0;
        using var input = Open(source);
        if ((long)input.Width * input.Height > 64_000_000 ||
            input.Contains("n-pages") && (int)input.Get("n-pages") != 1)
            throw new InvalidDataException("Unsupported dimensions or animation.");
        var swapAxes = input.Contains("orientation") && (int)input.Get("orientation") is >= 5 and <= 8;
        using var scaled = Fit(input, PreviewSizes.All[^1]);
        using var rgb = ToSrgb(scaled);
        // Rotations need random access. Materialize the bounded image, not the sequential original.
        using var decoded = rgb.CopyMemory();
        using var pixels = decoded.Autorot();
        var variants = new byte[PreviewSizes.All.Length][];
        for (var i = 0; i < variants.Length; i++)
        {
            using var preview = Fit(pixels, PreviewSizes.All[i]);
            variants[i] = preview.JpegsaveBuffer(q: 85, optimizeCoding: true, keep: ForeignKeep.None);
        }
        return new(SHA256.HashData(source), swapAxes ? input.Height : input.Width,
            swapAxes ? input.Width : input.Height, variants);
    }

    private static Image Fit(Image image, int side)
    {
        var longest = Math.Max(image.Width, image.Height);
        return longest <= side ? image.Copy() : image.Resize((double)side / longest, kernel: Kernel.Lanczos3);
    }

    private static Image ToSrgb(Image image)
    {
        if (!image.Contains("icc-profile-data")) return image.Colourspace(Interpretation.Srgb);
        var profile = (byte[])image.Get("icc-profile-data");
        if (CompatibleProfile(image, profile, (nuint)profile.Length) == 0)
            throw new InvalidDataException("Invalid color profile.");
        return image.IccTransform("srgb", embedded: true, intent: Intent.Perceptual, depth: 8);
    }

    private static Image Open(byte[] source)
    {
        ReadOnlySpan<byte> data = source;
        if (data.Length < 12) throw new InvalidDataException("Truncated header.");
        if (data[0] == 0xff && data[1] == 0xd8)
            return Image.JpegloadBuffer(source, access: Access.Sequential, failOn: FailOn.Error);
        if (data[0] == 0x89 && data[1..].StartsWith("PNG\r\n\u001a\n"u8))
        {
            var hasProfile = ValidatePng(data[8..]);
            var png = Image.PngloadBuffer(source, access: Access.Sequential, failOn: FailOn.Warning);
            // libpng can discard an invalid iCCP chunk without failing the load.
            if (hasProfile && !png.Contains("icc-profile-data"))
            {
                png.Dispose();
                throw new InvalidDataException("Invalid PNG profile.");
            }
            return png;
        }
        if (data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8))
            return Image.WebploadBuffer(source, access: Access.Sequential, failOn: FailOn.Error);
        if (data[4..].StartsWith("ftyp"u8))
        {
            ValidateHeif(data);
            return Image.HeifloadBuffer(source, access: Access.Sequential, failOn: FailOn.Error);
        }
        throw new InvalidDataException("Unsupported image.");
    }

    private static bool ValidatePng(ReadOnlySpan<byte> data)
    {
        // libpng exposes the default frame of an APNG as a still.
        var hasProfile = false;
        while (data.Length >= 12)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(data);
            if (size > data.Length - 12 || data[4..8].SequenceEqual("acTL"u8))
                throw new InvalidDataException("Invalid or animated PNG.");
            if (data[4..8].SequenceEqual("iCCP"u8)) hasProfile = true;
            if (data[4..8].SequenceEqual("IDAT"u8)) return hasProfile;
            data = data[(12 + (int)size)..];
        }
        throw new InvalidDataException("Missing PNG data.");
    }

    private static void ValidateHeif(ReadOnlySpan<byte> data)
    {
        // libheif counts image items, not timed tracks. Reject sequences even with a still cover.
        var first = true;
        while (!data.IsEmpty)
        {
            if (data.Length < 8) throw new InvalidDataException("Truncated HEIF box.");
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(data);
            var header = size == 1 ? 16 : 8;
            if (data.Length < header) throw new InvalidDataException("Truncated HEIF box.");
            if (size == 1) size = BinaryPrimitives.ReadUInt64BigEndian(data[8..]);
            else if (size == 0) size = (ulong)data.Length;
            var type = data[4..8];
            if (size < (ulong)header || size > (ulong)data.Length ||
                type.SequenceEqual("moov"u8) || type.SequenceEqual("moof"u8) || type.SequenceEqual("styp"u8))
                throw new InvalidDataException("Invalid or timed HEIF.");
            if (type.SequenceEqual("ftyp"u8))
            {
                var brands = data[header..(int)size];
                if (!first || brands.Length < 8 || brands.Length % 4 != 0)
                    throw new InvalidDataException("Invalid HEIF brands.");
                var supported = false;
                for (var i = 0; i < brands.Length; i += 4)
                {
                    if (i == 4) continue;
                    var brand = Encoding.ASCII.GetString(brands.Slice(i, 4));
                    if (brand is "msf1" or "hevc" or "hevx" or "hevm" or "hevs" or "avis" or "heim" or "heis" or "avif")
                        throw new InvalidDataException("Unsupported HEIF brand.");
                    supported |= brand is "heic" or "heix";
                }
                if (!supported) throw new InvalidDataException("Missing HEIC brand.");
            }
            first = false;
            data = data[(int)size..];
        }
    }
}
