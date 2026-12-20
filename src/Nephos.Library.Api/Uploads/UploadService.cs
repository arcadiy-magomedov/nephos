using System.Security.Cryptography;
using Nephos.ObjectStorage;

namespace Nephos.Library.Api.Uploads;

public sealed class UploadService(IUploadRepository repository, IObjectStore objects) : IDisposable
{
    private readonly SemaphoreSlim transfers = new(2);

    public async Task<UploadSession> PrepareAsync(UploadSession upload, CancellationToken token)
    {
        if (upload.State != "creating") return upload;
        var reuse = await repository.ReusableAsync(upload, token);
        if (reuse is not null)
        {
            var existing = await objects.HeadAsync(reuse.ObjectKey, token);
            if (existing?.Size != upload.Size) throw new IOException("Previously verified original is unavailable.");
            if (!await repository.PublishAsync(upload, reuse, token))
                throw new UploadConflictException("Upload changed before authorized reuse.");
        }
        else
        {
            var multipart = await objects.InitiateAsync(upload.ObjectKey, token);
            if (!await repository.AssignMultipartAsync(upload, multipart, token))
                await objects.AbortAsync(upload.ObjectKey, multipart, token);
        }
        return await repository.FindAsync(upload.Id, token) ?? throw new UploadConflictException("Upload no longer exists.");
    }

    public async Task PutAsync(UploadSession upload, int part, Stream input, long? length, CancellationToken token)
    {
        var expected = UploadSizing.PartLength(upload, part);
        if (length != expected) throw new UploadConflictException("Part length does not match the negotiated session.");
        if (upload.MultipartId is null) throw new UploadConflictException("Upload session has not been initialized.");
        await transfers.WaitAsync(token);
        try
        {
            var bytes = new byte[expected];
            try { await input.ReadExactlyAsync(bytes, token); }
            catch (EndOfStreamException) { throw new UploadConflictException("Part body is shorter than its declared length."); }
            if (await input.ReadAsync(new byte[1], token) != 0)
                throw new UploadConflictException("Part body exceeds its declared length.");
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var lease = await repository.BeginPartAsync(upload, part, hash, token);
            if (lease.Id is not Guid leaseId) return;
            string etag;
            try { etag = await objects.UploadPartAsync(upload.ObjectKey, upload.MultipartId, part + 1, bytes, hash, token); }
            catch (Exception exception) when (exception is IOException or HttpRequestException or OperationCanceledException)
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await repository.FinishPartAsync(upload.Id, part, leaseId, null, release.Token);
                throw;
            }
            await repository.FinishPartAsync(upload.Id, part, leaseId, etag, token);
        }
        finally { transfers.Release(); }
    }

    public async Task<UploadStatus> StatusAsync(UploadSession upload, CancellationToken token)
    {
        var parts = await repository.PartsAsync(upload.Id, token);
        return new(upload.Id, upload.State == "creating" ? "uploading" : upload.State, upload.ChunkSize,
            parts.Select(part => part.Number - 1).ToArray(), upload.State == "ready" ? upload.Id : null, upload.Error);
    }

    public async Task RetryAsync(UploadSession upload, CancellationToken token)
    {
        if (upload.State is not ("failed" or "cancelled"))
            throw new UploadConflictException("Only failed or cancelled uploads can be retried.");
        if (upload.MultipartId is not null) await objects.AbortAsync(upload.ObjectKey, upload.MultipartId, token);
        await repository.RetryAsync(upload.Id, token);
    }

    public async Task CancelAsync(UploadSession upload, CancellationToken token)
    {
        await repository.CancelAsync(upload.Id, token);
        if (upload.MultipartId is not null) await objects.AbortAsync(upload.ObjectKey, upload.MultipartId, token);
    }

    public void Dispose() => transfers.Dispose();
}
