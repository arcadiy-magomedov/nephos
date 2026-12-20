namespace Nephos.ObjectStorage;

public sealed record ObjectPart(int Number, string ETag, string Sha256);
public sealed record ObjectMetadata(long Size);
public sealed record PendingMultipart(string Key, string UploadId, DateTimeOffset InitiatedAt);

public sealed class ObjectRead(Stream content, long length, string? contentRange, IDisposable response) : IDisposable
{
    public Stream Content { get; } = content;
    public long Length { get; } = length;
    public string? ContentRange { get; } = contentRange;
    public void Dispose() => response.Dispose();
}

public sealed class ObjectStoreException(string code, int statusCode, Exception inner) : IOException(code, inner)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public interface IObjectStore
{
    Task CheckAsync(CancellationToken token);
    Task<string> InitiateAsync(string key, CancellationToken token);
    Task<string> UploadPartAsync(string key, string uploadId, int number, byte[] bytes, string sha256, CancellationToken token);
    Task CompleteAsync(string key, string uploadId, IReadOnlyList<ObjectPart> parts, CancellationToken token);
    Task AbortAsync(string key, string uploadId, CancellationToken token);
    Task<ObjectMetadata?> HeadAsync(string key, CancellationToken token);
    Task<ObjectRead> ReadAsync(string key, string? range, CancellationToken token);
    Task PutAsync(string key, byte[] bytes, CancellationToken token);
    Task DeleteAsync(string key, CancellationToken token);
    IAsyncEnumerable<PendingMultipart> PendingAsync(CancellationToken token);
}
