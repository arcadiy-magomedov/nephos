using System.Security.Cryptography;
using Microsoft.Net.Http.Headers;
using Nephos.Library.Api.Uploads;
using Nephos.ObjectStorage;
using Nephos.ServiceDefaults;

namespace Nephos.Library.Api.Assets;

public sealed class ObjectMediaService(IBlobRepository repository, IObjectStore objects, PreviewService previews)
{
    public static string PreviewKey(Guid id, int size) => $"previews/{id:N}/{size}.jpg";

    public async Task ServeAsync(HttpContext context, Asset asset, bool preview, int size, bool cachePreview, CancellationToken token)
    {
        var blob = await RequiredAsync(asset.Id, token);
        var key = preview ? PreviewKey(blob.Id, size) : blob.ObjectKey;
        if (preview && await objects.HeadAsync(key, token) is null && !await previews.EnsureAsync(blob, asset.MediaType, size, token))
            throw new IOException("Preview is unavailable. The original has not been modified.");
        var metadata = await objects.HeadAsync(key, token) ?? throw new IOException("Original storage is unavailable.");
        if (!preview && metadata.Size != blob.Size) throw new IOException("Original storage length changed.");
        var etag = $"\"{blob.Sha256}-{(preview ? size.ToString(System.Globalization.CultureInfo.InvariantCulture) : "original")}\"";
        context.Response.Headers.CacheControl = preview && cachePreview ? "private, no-cache" : "private, no-store";
        context.Response.Headers.ETag = etag;
        context.Response.Headers.AcceptRanges = "bytes";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        if (context.Request.GetTypedHeaders().IfNoneMatch?.Any(value => value.ToString() == etag || value.ToString() == "*") == true)
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        context.Response.ContentType = preview ? "image/jpeg" : asset.MediaType;
        if (!preview)
        {
            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(asset.FileName);
            context.Response.Headers.ContentDisposition = disposition.ToString();
        }
        if (HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.ContentLength = metadata.Size;
            return;
        }
        string? range = null;
        if ((!context.Request.Headers.ContainsKey(HeaderNames.IfRange) || context.Request.Headers.IfRange == etag) &&
            RangeHeaderValue.TryParse(context.Request.Headers.Range.ToString(), out var requested) &&
            requested.Unit == "bytes" && requested.Ranges.Count == 1)
        {
            var part = requested.Ranges.First();
            var start = part.From ?? Math.Max(0, metadata.Size - part.To!.Value);
            var end = part.From is null ? metadata.Size - 1 : Math.Min(part.To ?? metadata.Size - 1, metadata.Size - 1);
            if (start >= metadata.Size || end < start)
            {
                context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                context.Response.Headers.ContentRange = $"bytes */{metadata.Size}";
                return;
            }
            range = $"bytes={start}-{end}";
        }
        using var original = await objects.ReadAsync(key, range, token);
        context.Response.ContentLength = original.Length;
        if (original.ContentRange is not null)
        {
            context.Response.StatusCode = StatusCodes.Status206PartialContent;
            context.Response.Headers.ContentRange = original.ContentRange;
        }
        await original.Content.CopyToAsync(context.Response.Body, token);
    }

    public async Task<object> BackupAsync(Guid id, CancellationToken token)
    {
        var blob = await RequiredAsync(id, token);
        if ((await objects.HeadAsync(blob.ObjectKey, token))?.Size != blob.Size)
            throw new IOException("Original storage is unavailable.");
        return new { id, blob.Sha256, blob.Size, available = true };
    }

    public async Task<RetainedResource?> RetainAsync(string subject, Guid id, CancellationToken token)
    {
        var blob = await RequiredAsync(id, token);
        using var original = await objects.ReadAsync(blob.ObjectKey, null, token);
        if (original.Length != blob.Size ||
            Convert.ToHexStringLower(await SHA256.HashDataAsync(original.Content, token)) != blob.Sha256)
            throw new IOException("Original failed retention integrity verification.");
        return await repository.RetainAsync(subject, id, blob, token);
    }

    public async Task<int> CollectAsync(CancellationToken token)
    {
        var count = 0;
        while (count < 100 && await repository.ClaimGarbageAsync(token) is { } blob)
        {
            foreach (var size in PreviewSizes.All)
                await objects.DeleteAsync(PreviewKey(blob.Id, size), token);
            await objects.DeleteAsync(blob.ObjectKey, token);
            await repository.ForgetAsync(blob.Id, token);
            count++;
        }
        while (count < 100 && await repository.OrphanAsync(token) is string key)
        {
            await objects.DeleteAsync(key, token);
            await repository.ForgetOrphanAsync(key, token);
            count++;
        }
        return count;
    }

    private async Task<CatalogBlob> RequiredAsync(Guid id, CancellationToken token) =>
        await repository.ForAssetAsync(id, token) ?? throw new IOException("Original has no available object-store reference.");
}
