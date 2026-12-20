using Nephos.ServiceDefaults;

namespace Nephos.Library.Api.Assets;

public sealed record CompletePurgeRequest(Guid LeaseId);

public static class TrashEndpoints
{
    public static void MapTrash(this WebApplication app)
    {
        app.MapGet("/v1/trash", async (int? limit, DateTimeOffset? before, Guid? beforeId,
            HttpContext context, ITrashRepository repository, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            var size = limit ?? 50;
            if (size is < 1 or > 100 || before.HasValue != beforeId.HasValue)
                return Results.Problem(statusCode: 400, title: "Invalid trash page size or cursor.");
            var subject = context.User.FindFirst("sub")?.Value;
            return subject is null ? Results.Forbid() : Results.Ok(await repository.ListAsync(subject,
                before is null ? null : new(before.Value.ToUniversalTime(), beforeId!.Value), size, token));
        }).RequireAuthorization();

        app.MapPost("/v1/assets/{id:guid}/restore", async (Guid id, HttpContext context,
            ITrashRepository repository, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            var subject = context.User.FindFirst("sub")?.Value;
            if (subject is null) return Results.Forbid();
            return await repository.RestoreAsync(subject, id, token) switch
            {
                RestoreResult.Restored => Results.NoContent(),
                RestoreResult.Expired => Results.Problem(statusCode: 409, title: "The resource's recovery period has expired."),
                _ => Results.NotFound()
            };
        }).RequireAuthorization();

        app.MapGet("/v1/trash/{id:guid}/preview", async (Guid id, int? size, HttpContext context,
            ITrashRepository repository, ObjectMediaService media, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            if (!PreviewSizes.Supports(size ?? 512))
            {
                await Results.Problem(statusCode: 400, title: "Preview size must be 512, 1280 or 2560.").ExecuteAsync(context);
                return;
            }
            var subject = context.User.FindFirst("sub")?.Value;
            var asset = subject is null ? null : await repository.FindAsync(subject, id, token);
            if (asset is null) { context.Response.StatusCode = 404; return; }
            await media.ServeAsync(context, asset, true, size ?? 512, false, token);
        }).RequireAuthorization();

        app.MapInternalV1("/cleanup/claim", ["POST"], async (HttpContext context, IConfiguration configuration,
            ITrashRepository repository, CancellationToken token) =>
        {
            if (!MediaProtocol.IsInternal(context, configuration)) return Results.Unauthorized();
            var claim = await repository.ClaimAsync(token);
            return claim is null ? Results.NoContent() : Results.Ok(claim);
        });
        app.MapInternalV1("/cleanup/{assetId:guid}/complete", ["POST"], async (Guid assetId,
            CompletePurgeRequest request, HttpContext context, IConfiguration configuration,
            ITrashRepository repository, CancellationToken token) =>
        {
            if (!MediaProtocol.IsInternal(context, configuration)) return Results.Unauthorized();
            return await repository.CompleteAsync(assetId, request.LeaseId, token)
                ? Results.NoContent() : Results.Conflict();
        });
        app.MapInternalV1("/cleanup/compact-history", ["POST"], async (HttpContext context,
            IConfiguration configuration, IGalleryRepository gallery, CancellationToken token) =>
        {
            if (!MediaProtocol.IsInternal(context, configuration)) return Results.Unauthorized();
            return Results.Ok(await gallery.CompactHistoryAsync(token));
        });
        app.MapInternalV1("/cleanup/gc", ["POST"], async (HttpContext context,
            IConfiguration configuration, ObjectMediaService media, CancellationToken token) =>
        {
            if (!MediaProtocol.IsInternal(context, configuration)) return Results.Unauthorized();
            return Results.Ok(new { collected = await media.CollectAsync(token) });
        });
    }
}
