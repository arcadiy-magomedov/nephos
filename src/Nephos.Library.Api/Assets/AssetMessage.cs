using Nephos.ServiceDefaults;

namespace Nephos.Library.Api.Assets;

public sealed record AssetMessage(
    Guid Id, Guid LibraryId, string Subject, string FileName, string MediaType,
    long Size, string Sha256, bool HasPreview, DateTimeOffset CreatedAt, string? TraceParent, Guid? ResourceSetId = null)
{
    public bool IsValid() =>
        Id != Guid.Empty && LibraryId != Guid.Empty && ResourceSetId != Guid.Empty && !string.IsNullOrWhiteSpace(Subject) &&
        !string.IsNullOrWhiteSpace(FileName) && !string.IsNullOrWhiteSpace(MediaType) &&
        Size is > 0 and <= MediaProtocol.MaxUploadBytes && Sha256 is { Length: 64 } &&
        Sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
