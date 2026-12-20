using Nephos.Library.Api.Assets;

namespace Nephos.Library.Api.Uploads;

public static class UploadEndpoints
{
    public static void MapUploads(this WebApplication app)
    {
        var group = app.MapGroup("/v1/uploads").RequireAuthorization();
        group.MapPost("", async (UploadIntent intent, HttpContext context, IUploadRepository repository,
            IAssetRepository assets, UploadService uploads, CancellationToken token) =>
        {
            if (!intent.IsValid()) return Results.Problem(statusCode: 400, title: "Invalid upload intent or unsupported media type.");
            var subject = context.User.FindFirst("sub")?.Value;
            if (subject is null || !await assets.CanUploadAsync(subject, intent.LibraryId, token)) return Results.Forbid();
            var upload = await uploads.PrepareAsync(await repository.CreateAsync(intent, subject, token), token);
            if (upload.State == "ready" && await assets.FindAsync(subject, upload.Id, token, owned: true) is null)
                return Results.Problem(statusCode: 409, title: "The original was deleted. Restore it before reusing this upload ID.");
            return Results.Ok(await uploads.StatusAsync(upload, token));
        });
        group.MapGet("/{id:guid}", async (Guid id, HttpContext context, IUploadRepository repository,
            IAssetRepository assets, UploadService uploads, CancellationToken token) =>
        {
            var upload = await AuthorizedAsync(id, context, repository, assets, token);
            return upload is null ? Results.NotFound() : Results.Ok(await uploads.StatusAsync(upload, token));
        });
        group.MapPut("/{id:guid}/parts/{part:int}", async (Guid id, int part, HttpContext context,
            IUploadRepository repository, IAssetRepository assets, UploadService uploads, CancellationToken token) =>
        {
            var upload = await AuthorizedAsync(id, context, repository, assets, token);
            if (upload is null) return Results.NotFound();
            await uploads.PutAsync(upload, part, context.Request.Body, context.Request.ContentLength, token);
            return Results.NoContent();
        });
        group.MapPost("/{id:guid}/complete", async (Guid id, HttpContext context, IUploadRepository repository,
            IAssetRepository assets, UploadService uploads, CancellationToken token) =>
        {
            var upload = await AuthorizedAsync(id, context, repository, assets, token);
            if (upload is null) return Results.NotFound();
            await repository.SealAsync(upload, token);
            return Results.Json(await uploads.StatusAsync((await repository.FindAsync(id, token))!, token), statusCode: 202);
        });
        group.MapPost("/{id:guid}/retry", async (Guid id, HttpContext context, IUploadRepository repository,
            IAssetRepository assets, UploadService uploads, CancellationToken token) =>
        {
            var upload = await AuthorizedAsync(id, context, repository, assets, token);
            if (upload is null) return Results.NotFound();
            await uploads.RetryAsync(upload, token);
            var prepared = await uploads.PrepareAsync((await repository.FindAsync(id, token))!, token);
            return Results.Ok(await uploads.StatusAsync(prepared, token));
        });
        group.MapDelete("/{id:guid}", async (Guid id, HttpContext context, IUploadRepository repository,
            IAssetRepository assets, UploadService uploads, CancellationToken token) =>
        {
            var upload = await AuthorizedAsync(id, context, repository, assets, token);
            if (upload is null) return Results.NotFound();
            await uploads.CancelAsync(upload, token);
            return Results.NoContent();
        });
    }

    private static async Task<UploadSession?> AuthorizedAsync(Guid id, HttpContext context, IUploadRepository repository,
        IAssetRepository assets, CancellationToken token)
    {
        var upload = await repository.FindAsync(id, token);
        var subject = context.User.FindFirst("sub")?.Value;
        if (upload is null || subject != upload.Subject || !await assets.CanUploadAsync(subject, upload.LibraryId, token))
            return null;
        if (upload.State == "ready" && await assets.FindAsync(subject, id, token, owned: true) is null) return null;
        return upload;
    }
}
