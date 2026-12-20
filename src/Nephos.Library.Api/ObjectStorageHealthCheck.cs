using Microsoft.Extensions.Diagnostics.HealthChecks;
using Nephos.ObjectStorage;

namespace Nephos.Library.Api;

public sealed class ObjectStorageHealthCheck(IObjectStore objects) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await objects.CheckAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Object storage bucket is unavailable.", exception);
        }
    }
}
