using System.Net;
using System.Runtime.CompilerServices;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Nephos.ObjectStorage;

public sealed class S3ObjectStore : IObjectStore, IDisposable
{
    private readonly AmazonS3Client client;
    private readonly string bucket;

    public S3ObjectStore(Uri endpoint, string region, string bucket, string accessKey, string secretKey)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Query) ||
            !string.IsNullOrEmpty(endpoint.Fragment))
            throw new ArgumentException("An absolute HTTP(S) object-store endpoint is required.", nameof(endpoint));
        ArgumentException.ThrowIfNullOrWhiteSpace(region);
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(secretKey);
        this.bucket = bucket;
        client = new(new BasicAWSCredentials(accessKey, secretKey), new AmazonS3Config
        {
            ServiceURL = endpoint.AbsoluteUri,
            AuthenticationRegion = region,
            ForcePathStyle = true,
            MaxErrorRetry = 2
        });
    }

    public async Task<string> InitiateAsync(string key, CancellationToken token)
    {
        var result = await SendAsync(() => client.InitiateMultipartUploadAsync(new()
        {
            BucketName = bucket,
            Key = key,
            ChecksumAlgorithm = ChecksumAlgorithm.SHA256
        }, token));
        return result.UploadId ?? throw new InvalidDataException("Object store omitted the multipart upload ID.");
    }

    public async Task CheckAsync(CancellationToken token) =>
        await SendAsync(() => client.GetBucketLocationAsync(new GetBucketLocationRequest { BucketName = bucket }, token));

    public async Task<string> UploadPartAsync(
        string key, string uploadId, int number, byte[] bytes, string sha256, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        using var stream = new MemoryStream(bytes, writable: false);
        var result = await SendAsync(() => client.UploadPartAsync(new()
        {
            BucketName = bucket,
            Key = key,
            UploadId = uploadId,
            PartNumber = number,
            InputStream = stream,
            PartSize = bytes.LongLength,
            UseChunkEncoding = false,
            ChecksumSHA256 = Convert.ToBase64String(Convert.FromHexString(sha256))
        }, token));
        return result.ETag ?? throw new InvalidDataException("Object store omitted the part receipt.");
    }

    public async Task CompleteAsync(string key, string uploadId, IReadOnlyList<ObjectPart> parts, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(parts);
        await SendAsync(() => client.CompleteMultipartUploadAsync(new()
        {
            BucketName = bucket,
            Key = key,
            UploadId = uploadId,
            PartETags = parts.Select(part => new PartETag(part.Number, part.ETag)
            {
                ChecksumSHA256 = Convert.ToBase64String(Convert.FromHexString(part.Sha256))
            }).ToList()
        }, token));
    }

    public async Task AbortAsync(string key, string uploadId, CancellationToken token)
    {
        try
        {
            await SendAsync(() => client.AbortMultipartUploadAsync(new()
            {
                BucketName = bucket,
                Key = key,
                UploadId = uploadId
            }, token));
        }
        catch (ObjectStoreException error) when (error.Code == "NoSuchUpload") { }
    }

    public async Task<ObjectMetadata?> HeadAsync(string key, CancellationToken token)
    {
        try
        {
            var response = await SendAsync(() => client.GetObjectMetadataAsync(new()
            {
                BucketName = bucket,
                Key = key
            }, token));
            return new(response.ContentLength);
        }
        catch (ObjectStoreException error) when (error.StatusCode == (int)HttpStatusCode.NotFound) { return null; }
    }

    public async Task<ObjectRead> ReadAsync(string key, string? range, CancellationToken token)
    {
        var response = await SendAsync(() => client.GetObjectAsync(new GetObjectRequest
        {
            BucketName = bucket,
            Key = key,
            ByteRange = range is null ? null : new ByteRange(range)
        }, token));
        return new(response.ResponseStream, response.ContentLength, response.ContentRange, response);
    }

    public async Task PutAsync(string key, byte[] bytes, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        using var stream = new MemoryStream(bytes, writable: false);
        await SendAsync(() => client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            InputStream = stream,
            UseChunkEncoding = false
        }, token));
    }

    public async Task DeleteAsync(string key, CancellationToken token) =>
        await SendAsync(() => client.DeleteObjectAsync(bucket, key, token));

    public async IAsyncEnumerable<PendingMultipart> PendingAsync([EnumeratorCancellation] CancellationToken token)
    {
        var request = new ListMultipartUploadsRequest { BucketName = bucket };
        while (true)
        {
            var response = await SendAsync(() => client.ListMultipartUploadsAsync(request, token));
            foreach (var upload in response.MultipartUploads ?? [])
            {
                if (upload.Key is null || upload.UploadId is null || upload.Initiated is null)
                    throw new InvalidDataException("Object store returned an incomplete multipart entry.");
                yield return new(upload.Key, upload.UploadId, upload.Initiated.Value.ToUniversalTime());
            }
            if (response.IsTruncated != true) yield break;
            if (response.NextKeyMarker == request.KeyMarker && response.NextUploadIdMarker == request.UploadIdMarker)
                throw new InvalidDataException("Object store repeated its multipart cursor.");
            request.KeyMarker = response.NextKeyMarker;
            request.UploadIdMarker = response.NextUploadIdMarker;
        }
    }

    private static async Task<T> SendAsync<T>(Func<Task<T>> request)
    {
        try { return await request(); }
        catch (AmazonS3Exception error)
        {
            throw new ObjectStoreException(error.ErrorCode ?? "s3_error", (int)error.StatusCode, error);
        }
    }

    public void Dispose() => client.Dispose();
}
