using System.Diagnostics.Metrics;
using Nephos.Library.Api.Assets;

namespace Nephos.Library.Api.Uploads;

public sealed class UploadTelemetry(IBlobRepository repository, ILogger<UploadTelemetry> logger) : BackgroundService
{
    private CatalogStorageSummary? snapshot;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var meter = new Meter("Nephos.Library");
        meter.CreateObservableGauge("nephos.catalog.sampled_at", () => Measure(value => value.CheckedAt.ToUnixTimeSeconds()));
        meter.CreateObservableGauge("nephos.catalog.uploading", () => Measure(value => value.Uploading));
        meter.CreateObservableGauge("nephos.catalog.verifying", () => Measure(value => value.Verifying));
        meter.CreateObservableGauge("nephos.catalog.failed", () => Measure(value => value.FailedLastDay));
        meter.CreateObservableGauge("nephos.catalog.verification_age", () => Measure(value => value.VerificationAgeSeconds));
        meter.CreateObservableGauge("nephos.catalog.blob_bytes", () => Measure(value => value.BlobBytes));
        while (!stoppingToken.IsCancellationRequested)
        {
            try { Volatile.Write(ref snapshot, await repository.SummaryAsync(stoppingToken)); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { UploadLog.WorkerFailed(logger, exception); }
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }
    }

    private IEnumerable<Measurement<double>> Measure(Func<CatalogStorageSummary, double> select)
    {
        var current = Volatile.Read(ref snapshot);
        return current is null ? [] : [new(select(current))];
    }
}
