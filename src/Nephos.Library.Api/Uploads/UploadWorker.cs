using System.Diagnostics;
using System.Security.Cryptography;
using Nephos.Library.Api.Assets;
using Nephos.ObjectStorage;
using Nephos.ServiceDefaults;

namespace Nephos.Library.Api.Uploads;

public sealed class UploadWorker(IUploadRepository repository, IObjectStore objects, ILogger<UploadWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextMaintenance = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var upload = await repository.ClaimAsync(stoppingToken);
                if (upload is not null) await VerifyAsync(upload, stoppingToken);
                if (DateTimeOffset.UtcNow >= nextMaintenance)
                {
                    await repository.ExpireAsync(stoppingToken);
                    await foreach (var pending in objects.PendingAsync(stoppingToken))
                        if (pending.Key.StartsWith("objects/", StringComparison.Ordinal) &&
                            pending.InitiatedAt < DateTimeOffset.UtcNow.AddHours(-24) &&
                            !await repository.IsActiveMultipartAsync(pending.Key, pending.UploadId, stoppingToken))
                            await objects.AbortAsync(pending.Key, pending.UploadId, stoppingToken);
                    nextMaintenance = DateTimeOffset.UtcNow.AddMinutes(5);
                }
                if (upload is null) await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                UploadLog.WorkerFailed(logger, exception);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    public async Task VerifyAsync(UploadSession upload, CancellationToken stoppingToken)
    {
        ActivityContext.TryParse(upload.TraceParent, null, out var parent);
        using var activity = MediaProtocol.Activities.StartActivity("verify and publish original", ActivityKind.Consumer, parent);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var token = timeout.Token;
        try
        {
            if (upload.MultipartId is null) throw new InvalidDataException("Missing provider upload identity.");
            if (await objects.HeadAsync(upload.ObjectKey, token) is null)
            {
                try
                {
                    await objects.CompleteAsync(upload.ObjectKey, upload.MultipartId, await repository.PartsAsync(upload.Id, token), token);
                }
                catch (ObjectStoreException exception) when (exception.Code == "NoSuchUpload")
                {
                    if (await objects.HeadAsync(upload.ObjectKey, token) is null)
                        throw new InvalidDataException("Provider upload is missing; the original must be uploaded again.", exception);
                }
            }
            using var original = await objects.ReadAsync(upload.ObjectKey, null, token);
            if (original.Length != upload.Size) throw new InvalidDataException("Original length does not match the intent.");
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(original.Content, token));
            if (hash != upload.Sha256) throw new InvalidDataException("Original checksum does not match the intent.");
            if (await repository.PublishAsync(upload, null, token)) UploadLog.Published(logger);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            var permanent = exception is InvalidDataException or GalleryAccessException;
            await repository.FailAsync(upload, permanent ? "invalid_original_or_access" : "dependency_unavailable", permanent, stoppingToken);
            UploadLog.VerificationFailed(logger, exception.GetType().Name, permanent);
        }
    }
}

internal static partial class UploadLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "Upload worker failed; durable work will retry")]
    internal static partial void WorkerFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Upload verification failed ({ErrorType}, permanent: {Permanent})")]
    internal static partial void VerificationFailed(ILogger logger, string errorType, bool permanent);

    [LoggerMessage(Level = LogLevel.Information, Message = "Verified original published in Catalog")]
    internal static partial void Published(ILogger logger);
}
