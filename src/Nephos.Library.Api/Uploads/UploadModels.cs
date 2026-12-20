using Nephos.ServiceDefaults;

namespace Nephos.Library.Api.Uploads;

public sealed record UploadIntent(Guid Id, Guid LibraryId, string FileName, string MediaType, long Size, string Sha256,
    DateTimeOffset? CapturedAt = null, Guid? ResourceSetId = null, int? MaxChunkSize = null)
{
    public bool IsValid() =>
        Id != Guid.Empty && LibraryId != Guid.Empty && ResourceSetId != Guid.Empty &&
        (MaxChunkSize is null or >= UploadSizing.MinimumPartBytes) &&
        Size is > 0 and <= MediaProtocol.MaxUploadBytes &&
        !string.IsNullOrWhiteSpace(FileName) && FileName.Length <= 200 &&
        !FileName.Any(c => char.IsControl(c) || c is '/' or '\\') &&
        MediaProtocol.IsSupportedUploadMediaType(MediaType) &&
        Sha256 is { Length: 64 } && Sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
        (CapturedAt is null || CapturedAt >= new DateTimeOffset(1800, 1, 1, 0, 0, 0, TimeSpan.Zero) &&
            CapturedAt <= DateTimeOffset.UtcNow.AddDays(1));
}

public sealed record UploadSession(Guid Id, string Subject, Guid LibraryId, string FileName, string MediaType,
    long Size, string Sha256, DateTimeOffset CapturedAt, Guid? ResourceSetId, int ChunkSize, string ObjectKey,
    string? MultipartId, string State, string? Error, Guid? LeaseId, string? TraceParent = null);
public sealed record UploadStatus(Guid Id, string State, int ChunkSize, int[] ReceivedParts, Guid? AssetId, string? Error);
public sealed record PartLease(Guid? Id, string? ETag);
public sealed record CatalogBlob(Guid Id, string Sha256, string ObjectKey, long Size);
public sealed class UploadConflictException(string message) : Exception(message);
public sealed class UploadBusyException(string message) : Exception(message);
public sealed class UploadQuotaException(string message) : Exception(message);

public sealed class UploadSizing
{
    public const int MinimumPartBytes = 5 * 1024 * 1024;
    public const int MaximumPartBytes = 64 * 1024 * 1024;
    public const int MaximumParts = 10000;
    public int PreferredPartBytes { get; }

    public UploadSizing(int preferredPartBytes = MinimumPartBytes)
    {
        if (preferredPartBytes is < MinimumPartBytes or > MaximumPartBytes)
            throw new ArgumentOutOfRangeException(nameof(preferredPartBytes));
        PreferredPartBytes = preferredPartBytes;
    }

    public int Select(long size, int? maximumChunkSize = null)
    {
        if (size is <= 0 or > MediaProtocol.MaxUploadBytes) throw new ArgumentOutOfRangeException(nameof(size));
        var maximum = Math.Min(maximumChunkSize ?? MaximumPartBytes, MaximumPartBytes);
        var selected = checked((int)Math.Max(Math.Min(PreferredPartBytes, maximum), (size + MaximumParts - 1) / MaximumParts));
        if (selected < MinimumPartBytes || selected > maximum)
            throw new UploadConflictException("Client and server upload part limits are incompatible.");
        return selected;
    }

    public static int Count(long size, int chunkSize) => checked((int)((size + chunkSize - 1) / chunkSize));
    public static int PartLength(UploadSession upload, int part)
    {
        if (part < 0 || part >= Count(upload.Size, upload.ChunkSize))
            throw new UploadConflictException("Part is outside the upload session.");
        return (int)Math.Min(upload.ChunkSize, upload.Size - (long)part * upload.ChunkSize);
    }
}
