namespace Nephos.Faces.Api;

public static class Pipeline
{
    public const string Model = "scrfd10g-dfa-kprpe-vitb-wf12m-v2";
    public const string Preprocess = "exif-rgb-scrfd640-dfa160-kprpe112-v2";
    public const string Version = Model + ":" + Preprocess + ":aro-leiden-mp-v2";
    public const int EmbeddingDim = 512;
    public const double Threshold = 0.42;
    public const double UsableThreshold = 0.48;
    public const double AmbiguityMargin = 0.05;
    public const int MaxPrototypesPerPerson = 6;
    public const int MinClusterAssets = 2;
    public const int MaxBytes = 20 * 1024 * 1024;
    public static bool SupportsMediaType(string mediaType) =>
        mediaType is "image/jpeg" or "image/png" or "image/webp" or "image/heic" or "image/heif";
}

public sealed record AnalysisSource(Guid Id, Guid LibraryId, string Subject, string MediaType, long Size, string Sha256);
public sealed record EnqueueRequest(Guid AssetId, string Subject);
public sealed record DeleteAssetRequest(string Subject);
public sealed record NameRequest(string? Name, string[]? Aliases);
public sealed record MergeRequest(Guid TargetId);
public sealed record AssignmentRequest(Guid? PersonId, bool NewPerson = false);
public sealed record NegativeRequest(Guid OtherId);
public sealed record Person(Guid Id, string? Name, string[] Aliases, Guid? RedirectId);
public sealed record Face(Guid Id, Guid AssetId, Guid? PersonId, double X, double Y, double Width, double Height,
    string Quality, string SourceSha256, string ModelVersion, string PreprocessVersion, int ImageWidth, int ImageHeight,
    double QualityScore = 0, double? EmbeddingNorm = null, double? PoseScore = null);
public sealed record FaceJob(Guid Id, string Owner, Guid AssetId, string SourceSha256, string PipelineVersion,
    string Status, int Attempts, string? Error, Guid? LeaseToken);
public sealed record Detection(double X, double Y, double Width, double Height, double Confidence, string Quality,
    float[]? Embedding, double QualityScore = 0, double? EmbeddingNorm = null, double? PoseScore = null);
public sealed record InferenceResult(string ModelVersion, string PreprocessVersion, string SourceSha256,
    int Width, int Height, string CoordinateSpace, Detection[] Faces);
public sealed record Page<T>(IReadOnlyList<T> Items, Guid? Next);
public sealed record Correction(Guid Id, string Kind, Guid SubjectId, Guid? TargetId, DateTimeOffset CreatedAt);
public sealed record ClusterSummary(int PeopleCreated, int ObservationsAssigned, int UnclusteredCount);
public sealed class FaceAssetDeletedException() : Exception("Face analysis has been removed for this media.");

public interface IFaceRepository
{
    Task DeleteAssetAsync(string owner, Guid assetId, CancellationToken ct);
    Task<FaceJob> EnqueueAsync(string owner, AnalysisSource source, CancellationToken ct);
    Task<FaceJob?> ClaimAsync(CancellationToken ct);
    Task<bool> CompleteAsync(FaceJob job, InferenceResult result, CancellationToken ct);
    Task<ClusterSummary> ReclusterOwnerAsync(string owner, CancellationToken ct);
    Task FailAsync(FaceJob job, string errorCode, bool permanent, CancellationToken ct);
    Task<IReadOnlyList<FaceJob>> JobsAsync(string owner, Guid? after, int limit, CancellationToken ct);
    Task<FaceJob?> JobAsync(string owner, Guid id, CancellationToken ct);
    Task<bool> RetryAsync(string owner, Guid id, CancellationToken ct);
    Task<IReadOnlyList<Person>> PeopleAsync(string owner, Guid? after, int limit, string? name, CancellationToken ct);
    Task<Person?> PersonAsync(string owner, Guid id, CancellationToken ct);
    Task<bool> NameAsync(string owner, Guid id, NameRequest request, CancellationToken ct);
    Task<bool> MergeAsync(string owner, Guid source, Guid? target, CancellationToken ct);
    Task<bool> AssignAsync(string owner, Guid faceId, AssignmentRequest request, CancellationToken ct);
    Task<bool> NegativeAsync(string owner, Guid personId, Guid otherId, CancellationToken ct);
    Task<bool> RemoveNegativeAsync(string owner, Guid personId, Guid otherId, CancellationToken ct);
    Task<IReadOnlyList<Face>> FacesAsync(string owner, Guid? assetId, Guid? personId, Guid? after, int limit,
        CancellationToken ct, bool? unclustered = null);
    Task<IReadOnlyList<Guid>> AssetsAsync(string owner, Guid personId, Guid? after, int limit, CancellationToken ct);
    Task<IReadOnlyList<Correction>> CorrectionsAsync(string owner, Guid? after, int limit, CancellationToken ct);
}
