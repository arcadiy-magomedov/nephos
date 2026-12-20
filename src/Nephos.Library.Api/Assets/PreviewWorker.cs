using Nephos.Library.Api.Uploads;

namespace Nephos.Library.Api.Assets;

public sealed class PreviewWorker(IBlobRepository repository, PreviewService previews, ILogger<PreviewWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var candidate = await repository.PendingPreviewAsync(stoppingToken);
                if (candidate is not null && !await previews.EnsureAsync(candidate.Blob, candidate.MediaType, 512, stoppingToken))
                    PreviewLog.Failed(logger, "unsupported_preview");
                if (candidate is null) await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                if (exception is not UploadBusyException) PreviewLog.Failed(logger, exception.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }
}
