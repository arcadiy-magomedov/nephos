using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Nephos.Library.Api.Uploads;
using Nephos.ObjectStorage;
using Nephos.ServiceDefaults;

namespace Nephos.Library.Api.Assets;

public sealed class PreviewService(IBlobRepository repository, IObjectStore objects, IHttpClientFactory clients,
    IConfiguration configuration, ILogger<PreviewService> logger)
{
    private sealed record Derivatives(string SourceSha256, int Width, int Height, Dictionary<string, byte[]> Variants);

    public async Task<bool> EnsureAsync(CatalogBlob blob, string mediaType, int size, CancellationToken stoppingToken)
    {
        if (await objects.HeadAsync(ObjectMediaService.PreviewKey(blob.Id, size), stoppingToken) is not null)
        {
            await repository.MarkPreviewAsync(blob.Id, stoppingToken);
            return true;
        }
        var image = mediaType is "image/jpeg" or "image/png" or "image/webp" or "image/heic" or "image/heif";
        var lease = await repository.ClaimPreviewAsync(blob.Id, stoppingToken);
        if (lease is null) throw new UploadBusyException("Preview generation is already in progress.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        try
        {
            if (!image && mediaType is not ("video/mp4" or "video/quicktime" or "video/x-matroska" or "video/webm" or "image/gif"))
                return false;
            if (image)
            {
                if (blob.Size > 20 * 1024 * 1024) return false;
                await ImagesAsync(blob, timeout.Token);
            }
            else await VideoAsync(blob, size, timeout.Token);
            await repository.MarkPreviewAsync(blob.Id, timeout.Token);
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or HttpRequestException or JsonException or OperationCanceledException)
        {
            PreviewLog.Failed(logger, exception.GetType().Name);
            throw new IOException("Preview generation unavailable; the original is preserved.", exception);
        }
        finally
        {
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await repository.FinishPreviewAsync(blob.Id, lease.Value, release.Token);
        }
    }

    private async Task ImagesAsync(CatalogBlob blob, CancellationToken token)
    {
        var root = configuration["Services:Derivatives"] ?? throw new IOException("Image rendering is not configured.");
        using var original = await objects.ReadAsync(blob.ObjectKey, null, token);
        using var request = new HttpRequestMessage(HttpMethod.Post, root.TrimEnd('/') + "/v1/render");
        request.Headers.Add("X-Nephos-Service-Key", configuration["Services:Key"]);
        request.Content = new StreamContent(original.Content);
        request.Content.Headers.ContentLength = original.Length;
        request.Content.Headers.ContentType = new("application/octet-stream");
        using var response = await clients.CreateClient("derivatives").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.RequestEntityTooLarge)
            throw new IOException("Image rendering rejected the source.");
        response.EnsureSuccessStatusCode();
        const int maximum = 12 * 1024 * 1024;
        if (response.Content.Headers.ContentLength > maximum) throw new IOException("Derivative response exceeds budget.");
        await using var body = await response.Content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        var block = new byte[65536];
        int read;
        while ((read = await body.ReadAsync(block, token)) > 0)
        {
            if (buffer.Length + read > maximum) throw new IOException("Derivative response exceeds budget.");
            buffer.Write(block, 0, read);
        }
        var result = JsonSerializer.Deserialize<Derivatives>(buffer.ToArray(), JsonSerializerOptions.Web);
        if (result is null || result.SourceSha256 != blob.Sha256 || result.Width <= 0 || result.Height <= 0 ||
            (long)result.Width * result.Height > 64_000_000 || result.Variants is null ||
            result.Variants.Count != PreviewSizes.All.Length ||
            PreviewSizes.All.Any(side => !result.Variants.TryGetValue(side.ToString(System.Globalization.CultureInfo.InvariantCulture), out var bytes) ||
                bytes is not { Length: >= 4 and <= 8 * 1024 * 1024 } || bytes[0] != 0xff || bytes[1] != 0xd8))
            throw new IOException("Invalid derivative provenance or variants.");
        foreach (var side in PreviewSizes.All)
            await objects.PutAsync(ObjectMediaService.PreviewKey(blob.Id, side),
                result.Variants[side.ToString(System.Globalization.CultureInfo.InvariantCulture)], token);
    }

    private async Task VideoAsync(CatalogBlob blob, int size, CancellationToken token)
    {
        var workRoot = configuration["Media:WorkRoot"] ?? Path.GetTempPath();
        Directory.CreateDirectory(workRoot);
        if (new DriveInfo(Path.GetFullPath(workRoot)).AvailableFreeSpace < blob.Size + 1024L * 1024 * 1024)
            throw new IOException("Insufficient temporary space to render the video.");
        var input = Path.Combine(workRoot, "nephos-preview-" + Guid.NewGuid().ToString("N"));
        var output = input + ".jpg";
        try
        {
            using (var original = await objects.ReadAsync(blob.ObjectKey, null, token))
            await using (var file = new FileStream(input, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                if (original.Length != blob.Size) throw new IOException("Video source length changed.");
                await original.Content.CopyToAsync(file, token);
            }
            using var process = new Process
            {
                StartInfo = new("ffmpeg") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true }
            };
            var path = Environment.GetEnvironmentVariable("PATH");
            process.StartInfo.Environment.Clear();
            if (path is not null) process.StartInfo.Environment["PATH"] = path;
            foreach (var argument in new[] { "-nostdin", "-v", "error", "-protocol_whitelist", "file,pipe",
                "-format_whitelist", "mov,matroska,webm,gif", "-threads", "1", "-i", input,
                "-frames:v", "1", "-vf", $"scale={size}:{size}:force_original_aspect_ratio=decrease",
                "-threads", "1", "-y", output })
                process.StartInfo.ArgumentList.Add(argument);
            process.Start();
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
            using var decode = CancellationTokenSource.CreateLinkedTokenSource(token);
            decode.CancelAfter(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(decode.Token); }
            catch (OperationCanceledException)
            {
                process.Kill(true);
                await process.WaitForExitAsync(CancellationToken.None);
                throw;
            }
            await Task.WhenAll(stderr, stdout);
            var info = new FileInfo(output);
            if (process.ExitCode != 0 || !info.Exists || info.Length is < 4 or > 8 * 1024 * 1024)
                throw new IOException("Video preview is unsupported or invalid.");
            await objects.PutAsync(ObjectMediaService.PreviewKey(blob.Id, size), await File.ReadAllBytesAsync(output, token), token);
        }
        finally
        {
            File.Delete(input);
            File.Delete(output);
        }
    }
}

internal static partial class PreviewLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Media preview unavailable ({ErrorType})")]
    internal static partial void Failed(ILogger logger, string errorType);
}
