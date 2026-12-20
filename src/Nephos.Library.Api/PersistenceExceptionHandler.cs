using Microsoft.AspNetCore.Diagnostics;
using Npgsql;
using Nephos.Library.Api.Assets;
using Nephos.Library.Api.Uploads;

namespace Nephos.Library.Api;

public sealed class PersistenceExceptionHandler(ILogger<PersistenceExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
    HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is UploadConflictException or UploadBusyException or UploadQuotaException)
        {
            var status = exception is UploadBusyException ? 425 : exception is UploadQuotaException ? 507 : 409;
            LibraryLog.OperationRejected(logger, exception.GetType().Name);
            await Results.Problem(statusCode: status, title: exception.Message).ExecuteAsync(httpContext);
            return true;
        }
        if (exception is GalleryExpiredException or GalleryAccessException or ResourceConflictException or Administration.AdministrationConflictException
            || exception is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            var code = exception is GalleryExpiredException ? 410 : exception is GalleryAccessException ? 404 : 409;
            LibraryLog.OperationRejected(logger, exception.GetType().Name);
            await Results.Problem(statusCode: code, title: exception is PostgresException ? "Conflicting administration metadata." : exception.Message).ExecuteAsync(httpContext);
            return true;
        }
        if (exception is not NpgsqlException and not TimeoutException and not HttpRequestException and not IOException)
        {
            return false;
        }
        LibraryLog.PersistenceFailed(logger, exception.GetType().Name);
        await Results.Problem(statusCode: 503, title: "Catalog or object storage is unavailable. Retry the operation.").ExecuteAsync(httpContext);
        return true;
    }
}
