using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nephos.Renderer;
using Nephos.ServiceDefaults;

const int maxBytes = 20 * 1024 * 1024;
if (args is ["--worker", var length] && int.TryParse(length, out var count) && count is > 0 and <= maxBytes)
{
    var input = new byte[count];
    await Console.OpenStandardInput().ReadExactlyAsync(input);
    try
    {
        var previews = Render.Create(input);
        await previews.WriteAsync(Console.OpenStandardOutput(), CancellationToken.None);
        return 0;
    }
    catch (Exception error) when (error is InvalidDataException or NetVips.VipsException)
    {
        Console.Error.WriteLine($"Preview rejected: {error.GetType().Name}");
        return 1;
    }
}

var key = Environment.GetEnvironmentVariable("DERIVATIVE_KEY");
if (key is not { Length: >= 32 }) throw new InvalidOperationException("DERIVATIVE_KEY must contain at least 32 characters.");
var expected = SHA256.HashData(Encoding.UTF8.GetBytes(key));
var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenAnyIP(8091);
    options.Limits.MaxRequestBodySize = maxBytes;
});
var app = builder.Build();
using var slot = new SemaphoreSlim(1, 1);
app.MapGet("/health", () => Results.Text("{}", "application/json"));
app.MapPost("/v1/render", HandleAsync);
app.MapPost("/render", HandleAsync);
app.MapPost("/{**path}", () => Results.Text("{}", "application/json", statusCode: StatusCodes.Status403Forbidden));
await app.RunAsync();
return 0;

async Task HandleAsync(HttpContext context)
{
    var request = context.Request;
    var response = context.Response;
    var supplied = request.Headers["X-Nephos-Service-Key"].ToString();
    if (supplied.Length > 512 || !CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(supplied))))
    {
        response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    if (request.ContentLength is not (> 0 and <= maxBytes) || request.Headers.ContainsKey("Transfer-Encoding"))
    {
        response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        return;
    }
    if (!await slot.WaitAsync(0, context.RequestAborted))
    {
        response.StatusCode = StatusCodes.Status429TooManyRequests;
        return;
    }
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, app.Lifetime.ApplicationStopping);
    try
    {
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var source = new byte[(int)request.ContentLength.Value];
        try
        {
            await request.Body.ReadExactlyAsync(source, deadline.Token);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var result = await RunWorkerAsync(source, deadline.Token);
        if (request.Headers.Accept.ToString() == PreviewBundle.MediaType)
        {
            response.ContentType = PreviewBundle.MediaType;
            response.ContentLength = result.Length;
            await result.WriteAsync(response.Body, deadline.Token);
        }
        else
        {
            // The existing v1 and /render callers default to JSON.
            response.ContentType = "application/json";
            await using var writer = new Utf8JsonWriter(response.BodyWriter);
            writer.WriteStartObject();
            writer.WriteString("sourceSha256", Convert.ToHexStringLower(result.Hash));
            writer.WriteNumber("width", result.Width);
            writer.WriteNumber("height", result.Height);
            writer.WriteStartObject("variants");
            for (var i = 0; i < PreviewSizes.All.Length; i++)
                writer.WriteBase64String(PreviewSizes.All[i].ToString(System.Globalization.CultureInfo.InvariantCulture), result.Variants[i]);
            writer.WriteEndObject();
            writer.WriteEndObject();
            await writer.FlushAsync(deadline.Token);
        }
    }
    catch (Exception error) when (!response.HasStarted && error is IOException or OperationCanceledException)
    {
        response.StatusCode = StatusCodes.Status422UnprocessableEntity;
        response.ContentType = "application/json";
        await response.WriteAsync(error is OperationCanceledException ? """{"error":"render_timeout"}""" : """{"error":"render_rejected"}""",
            context.RequestAborted);
    }
    finally { slot.Release(); }
}

static async Task<PreviewBundle> RunWorkerAsync(byte[] source, CancellationToken token)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!)
    {
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        UseShellExecute = false
    };
    start.ArgumentList.Add("--worker");
    start.ArgumentList.Add(source.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
    start.Environment.Remove("DERIVATIVE_KEY");
    using var worker = Process.Start(start) ?? throw new IOException("Could not start renderer.");
    try
    {
        await worker.StandardInput.BaseStream.WriteAsync(source, token);
        worker.StandardInput.Close();
        var previews = await PreviewBundle.ReadAsync(worker.StandardOutput.BaseStream, null, token);
        await worker.WaitForExitAsync(token);
        if (worker.ExitCode != 0) throw new IOException("Renderer failed.");
        return previews;
    }
    finally
    {
        if (!worker.HasExited)
        {
            worker.Kill();
            await worker.WaitForExitAsync(CancellationToken.None);
        }
    }
}
