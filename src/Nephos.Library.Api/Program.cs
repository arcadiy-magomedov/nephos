using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Nephos.Library.Api;
using Nephos.Library.Api.Libraries;
using Nephos.Library.Api.Assets;
using Nephos.Library.Api.Administration;
using Nephos.ServiceDefaults;
using Nephos.Library.Api.Sharing;
using Nephos.Library.Api.Analysis;
using Nephos.Library.Api.Uploads;
using Nephos.ObjectStorage;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("nephos-library");
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
    builder.Configuration.GetConnectionString("Library")
    ?? throw new InvalidOperationException("ConnectionStrings:Library is required.")));
builder.Services.AddSingleton<ILibraryRepository, PostgresLibraryRepository>();
builder.Services.AddExceptionHandler<PersistenceExceptionHandler>();
builder.Services.AddHealthChecks().AddCheck<PersistenceHealthCheck>("postgresql", tags: ["catalog"]);
builder.Services.AddHealthChecks().AddCheck<ObjectStorageHealthCheck>("objects", tags: ["objects"]);
builder.Services.AddSingleton<IAssetRepository, PostgresAssetRepository>();
builder.Services.AddSingleton(_ => new UploadSizing(builder.Configuration.GetValue("Upload:PartBytes", UploadSizing.MinimumPartBytes)));
builder.Services.AddSingleton<IObjectStore>(_ => new S3ObjectStore(
    new Uri(builder.Configuration["ObjectStorage:Endpoint"] ?? throw new InvalidOperationException("ObjectStorage:Endpoint is required.")),
    builder.Configuration["ObjectStorage:Region"] ?? "us-east-1",
    builder.Configuration["ObjectStorage:Bucket"] ?? throw new InvalidOperationException("ObjectStorage:Bucket is required."),
    builder.Configuration["ObjectStorage:AccessKey"] ?? throw new InvalidOperationException("ObjectStorage:AccessKey is required."),
    builder.Configuration["ObjectStorage:SecretKey"] ?? throw new InvalidOperationException("ObjectStorage:SecretKey is required.")));
builder.Services.AddSingleton<IUploadRepository, PostgresUploadRepository>();
builder.Services.AddSingleton<IBlobRepository, PostgresBlobRepository>();
builder.Services.AddSingleton<UploadService>();
builder.Services.AddSingleton<ObjectMediaService>();
builder.Services.AddSingleton<PreviewService>();
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = UploadSizing.MaximumPartBytes);
builder.Services.AddSingleton<ITrashRepository, PostgresTrashRepository>();
builder.Services.AddSingleton<IGalleryRepository, PostgresGalleryRepository>();
builder.Services.AddSingleton<IResourceSetRepository, PostgresResourceSetRepository>();
builder.Services.AddSingleton<ISharingRepository, PostgresSharingRepository>();
builder.Services.AddSingleton<IAnalysisRepository, PostgresAnalysisRepository>();
builder.Services.AddSingleton<IAdministrationRepository, PostgresAdministrationRepository>();
if (builder.Configuration.GetValue<bool>("Administration:Enabled") &&
    !string.IsNullOrWhiteSpace(builder.Configuration["Administration:IdentityUrl"]))
{
    if (string.IsNullOrWhiteSpace(builder.Configuration["Administration:IdentityKey"]))
        throw new InvalidOperationException("Administration:IdentityKey is required for administration reconciliation.");
    builder.Services.AddHttpClient("administration-identity", client => client.Timeout = TimeSpan.FromSeconds(20))
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddHostedService<AdministrationWorker>();
    builder.Services.AddHostedService<IdentityProjectionWorker>();
}
builder.Services.AddHttpClient("derivatives", client => client.Timeout = TimeSpan.FromSeconds(55))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
if (builder.Configuration.GetValue<bool>("Worker:Enabled"))
{
    builder.Services.AddHostedService<UploadWorker>();
    builder.Services.AddHostedService<PreviewWorker>();
    builder.Services.AddHostedService<UploadTelemetry>();
}
if (builder.Configuration.GetValue<bool>("Analysis:Enabled"))
{
    builder.Services.AddHttpClient("faces", client => client.Timeout = TimeSpan.FromSeconds(30))
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddHostedService<FacePublicationWorker>();
}

var app = builder.Build();
app.UseExceptionHandler();
app.UseAuthentication();
app.UseActiveTokenStatus();
app.UseAuthorization();
app.MapServiceHealth();
app.MapHealthChecks("/health/catalog", new HealthCheckOptions { Predicate = check => check.Tags.Contains("catalog") });
app.MapHealthChecks("/health/objects", new HealthCheckOptions { Predicate = check => check.Tags.Contains("objects") });
app.MapAssets();
app.MapUploads();
app.MapTrash();
app.MapGallery();
app.MapResourceSets();
app.MapSharing();
app.MapAnalysis();
if (builder.Configuration.GetValue<bool>("Administration:Enabled"))
{
    app.MapAdministration();
    app.MapInternalV1("/admin/storage", ["GET"], async (HttpContext context, IConfiguration configuration,
        IBlobRepository repository, CancellationToken token) =>
    {
        if (!MediaProtocol.IsInternal(context, configuration, "Administration:Key")) return Results.Unauthorized();
        return Results.Ok(await repository.SummaryAsync(token));
    });
}

using var meter = new Meter("Nephos.Library");
var requests = meter.CreateCounter<long>("nephos.library.list.requests");
app.MapGet("/v1/libraries", async (
    HttpContext context, ILibraryRepository repository, ILogger<Program> logger,
    int? limit, Guid? after, CancellationToken cancellationToken) =>
{
    var subject = context.User.FindFirst("sub")?.Value;
    if (string.IsNullOrWhiteSpace(subject))
    {
        return Results.Forbid();
    }
    var pageSize = limit ?? 50;
    if (pageSize is < 1 or > 100)
    {
        return Results.Problem(statusCode: 400, title: "Limit must be between 1 and 100.");
    }
    if (!await repository.IsEnabledAsync(subject, cancellationToken))
    {
        return Results.Forbid();
    }
    var rows = await repository.ListAsync(subject, after, pageSize + 1, cancellationToken);
    var items = rows.Take(pageSize).ToArray();
    Guid? next = rows.Count > pageSize ? items[^1].Id : null;
    requests.Add(1);
    LibraryLog.PageServed(logger, items.Length);
    return Results.Ok(new LibraryPage(items, next));
}).RequireAuthorization();

app.Run();

public partial class Program;
