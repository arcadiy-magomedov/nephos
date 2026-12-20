using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Tokens;
using Nephos.Library.Api.Assets;
using Nephos.Library.Api.Libraries;
using Nephos.Library.Api.Analysis;
using Nephos.ObjectStorage;
using Npgsql;

namespace Nephos.Tests;

public sealed class LibraryApiTests
{
    [Fact]
    public async Task Catalog_health_checks_persistence_without_constructing_an_object_store()
    {
        await using var factory = new ApiFactory();
        var persistenceChecks = 0;
        var storageCreations = 0;
        using var scoped = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.Configure<HealthCheckServiceOptions>(options =>
            {
                var registration = options.Registrations.Single(check => check.Name == "postgresql");
                options.Registrations.Remove(registration);
                options.Registrations.Add(new HealthCheckRegistration(registration.Name,
                    _ => new PersistenceProbe(() => Interlocked.Increment(ref persistenceChecks)),
                    registration.FailureStatus, registration.Tags));
            });
            services.RemoveAll<IObjectStore>();
            services.AddSingleton<IObjectStore>(_ =>
            {
                Interlocked.Increment(ref storageCreations);
                throw new InvalidOperationException("Identity qualification has no object-store configuration.");
            });
        }));
        using var client = scoped.CreateClient();

        var response = await client.GetAsync("/health/catalog");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, persistenceChecks);
        Assert.Equal(0, storageCreations);
    }

    private sealed class PersistenceProbe(Action observe) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            observe();
            return Task.FromResult(HealthCheckResult.Healthy());
        }
    }

    [Fact]
    public async Task Anonymous_requests_are_rejected()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/v1/libraries")).StatusCode);
        Assert.Equal(0, factory.Repository.Calls);
    }

    [Theory]
    [InlineData("https://wrong.example", "nephos-api", false)]
    [InlineData(ApiFactory.Issuer, "wrong-audience", false)]
    [InlineData(ApiFactory.Issuer, "nephos-api", true)]
    public async Task Invalid_tokens_are_rejected(string issuer, string audience, bool expired)
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", factory.Token("known", issuer, audience, expired));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/v1/libraries")).StatusCode);
        Assert.Equal(0, factory.Repository.Calls);
    }

    [Fact]
    public async Task Forged_signature_is_rejected()
    {
        await using var factory = new ApiFactory();
        await using var attacker = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", attacker.Token("known"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/v1/libraries")).StatusCode);
    }

    [Fact]
    public async Task Disabled_or_unknown_members_cannot_read_libraries()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("unknown"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/v1/libraries")).StatusCode);
    }

    [Fact]
    public async Task Revoked_sessions_are_rejected_before_application_access()
    {
        await using var factory = new ApiFactory { IntrospectionActive = false };
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("known"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/v1/libraries")).StatusCode);
        Assert.Equal(0, factory.Repository.Calls);
    }

    [Fact]
    public async Task Identity_outage_is_retryable_and_does_not_run_authorized_handlers()
    {
        await using var factory = new ApiFactory { IntrospectionUnavailable = true };
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("known"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/v1/libraries")).StatusCode);
        Assert.Equal(0, factory.Repository.Calls);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"active\":\"true\"}")]
    [InlineData("{")]
    public async Task Malformed_introspection_is_unavailable_not_a_revoked_session(string response)
    {
        await using var factory = new ApiFactory { IntrospectionResponse = response };
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("known"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/v1/libraries")).StatusCode);
        Assert.Equal(0, factory.Repository.Calls);
    }

    [Fact]
    public async Task Pages_are_bounded_and_use_an_explicit_continuation()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("known"));
        var page = await client.GetFromJsonAsync<LibraryPage>("/v1/libraries?limit=1");
        Assert.NotNull(page);
        Assert.Single(page.Items);
        Assert.Equal(page.Items[0].Id, page.NextCursor);
        Assert.Equal(2, factory.Repository.RequestedLimit);
    }

    [Theory]
    [InlineData("limit=0")]
    [InlineData("limit=101")]
    [InlineData("after=invalid")]
    public async Task Invalid_pagination_is_rejected(string query)
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("known"));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/v1/libraries?{query}")).StatusCode);
    }

    [Fact]
    public async Task Persistence_outage_is_not_an_empty_success()
    {
        await using var factory = new ApiFactory();
        factory.Repository.Unavailable = true;
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("known"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/v1/libraries")).StatusCode);
    }

    [Fact]
    public async Task Asset_delete_requires_authentication_and_repository_ownership()
    {
        await using var factory = new ApiFactory();
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.DeleteAsync($"/v1/assets/{factory.Assets.AssetId}")).StatusCode);
        Assert.Equal(0, factory.Assets.DeleteCalls);

        using var owner = factory.CreateClient();
        owner.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("known"));
        Assert.Equal(HttpStatusCode.NoContent,
            (await owner.DeleteAsync($"/v1/assets/{factory.Assets.AssetId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await owner.DeleteAsync($"/v1/assets/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(2, factory.Assets.DeleteCalls);
    }

    [Fact]
    public async Task Concurrent_requests_with_same_token_coalesce_introspection_without_caching_revocation()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var factory = new ApiFactory { IntrospectionGate = gate };
        var token = factory.Token("known");
        using var first = factory.CreateClient();
        using var second = factory.CreateClient();
        using var third = factory.CreateClient();
        foreach (var client in new[] { first, second, third })
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);

        using var cancelled = new CancellationTokenSource();
        var t1 = first.GetAsync("/v1/libraries", cancelled.Token);
        var t2 = second.GetAsync("/v1/libraries");
        var t3 = third.GetAsync("/v1/libraries");
        await factory.IntrospectionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Cancelling one waiter must not cancel the shared introspection for concurrent callers.
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t1);
        gate.TrySetResult();
        var responses = await Task.WhenAll(t2, t3);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(1, factory.IntrospectionCalls);

        // Immediately after revocation, the next request must re-introspect and reject with 401.
        factory.IntrospectionActive = false;
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/v1/libraries")).StatusCode);
        Assert.Equal(2, factory.IntrospectionCalls);
    }

    [Fact]
    public async Task Retired_storage_authorization_and_readiness_callbacks_are_not_exposed()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        var libraryId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync($"/internal/v1/storage/access/{libraryId}?subject=known&upload=true")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync($"/internal/v1/storage/published/{factory.Assets.AssetId}?subject=known")).StatusCode);

        client.DefaultRequestHeaders.Add("X-Nephos-Service-Key", ApiFactory.InternalKey);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync($"/internal/v1/storage/access/{libraryId}?subject=known&upload=true")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync($"/internal/v1/storage/published/{factory.Assets.AssetId}?subject=known")).StatusCode);
        Assert.Equal(0, factory.IntrospectionCalls);
    }
}

internal sealed class ApiFactory : WebApplicationFactory<Program>
{
    public const string Issuer = "https://identity.example/realms/nephos";
    public const string InternalKey = "test-only-analysis-service-key-32-characters";
    private readonly RSA rsa = RSA.Create(2048);
    public FakeRepository Repository { get; } = new();
    public FakeAnalysisRepository Analysis { get; } = new();
    public FakeAssetRepository Assets { get; } = new();
    public bool IntrospectionActive { get; set; } = true;
    public bool IntrospectionUnavailable { get; set; }
    public string? IntrospectionResponse { get; set; }
    public TaskCompletionSource? IntrospectionGate { get; set; }
    public TaskCompletionSource IntrospectionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int introspectionCalls;
    public int IntrospectionCalls => Volatile.Read(ref introspectionCalls);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:Authority"] = Issuer,
            ["Authentication:Audience"] = "nephos-api",
            ["Authentication:IntrospectionEndpoint"] = "http://identity.test/realms/nephos/protocol/openid-connect/token/introspect",
            ["Authentication:IntrospectionClientId"] = "nephos-api-introspection",
            ["Authentication:IntrospectionClientSecret"] = new string('i', 48),
            ["ConnectionStrings:Library"] = "Host=localhost;Database=unused;Username=unused",
            ["ObjectStorage:Endpoint"] = "http://objects.invalid",
            ["ObjectStorage:Bucket"] = "test-only",
            ["ObjectStorage:AccessKey"] = "test-only-key",
            ["ObjectStorage:SecretKey"] = "test-only-secret",
            ["Services:Key"] = InternalKey
        }));
        builder.ConfigureServices(services =>
        {
            services.AddHttpClient("keycloak-introspection")
                .ConfigurePrimaryHttpMessageHandler(() => new IntrospectionHandler(this));
            services.RemoveAll<ILibraryRepository>();
            services.AddSingleton<ILibraryRepository>(Repository);
            services.RemoveAll<IAnalysisRepository>();
            services.AddSingleton<IAnalysisRepository>(Analysis);
            services.RemoveAll<IAssetRepository>();
            services.AddSingleton<IAssetRepository>(Assets);
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.Configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
                options.Configuration.SigningKeys.Add(new RsaSecurityKey(rsa) { KeyId = "tests" });
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(options.Configuration);
            });
        });
    }

    public string Token(string subject, string issuer = Issuer, string audience = "nephos-api", bool expired = false)
    {
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(issuer, audience, [new Claim("sub", subject)],
            now.AddHours(-1), expired ? now.AddMinutes(-5) : now.AddMinutes(5),
            new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "tests" }, SecurityAlgorithms.RsaSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        rsa.Dispose();
    }

    private sealed class IntrospectionHandler(ApiFactory factory) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("http://identity.test/realms/nephos/protocol/openid-connect/token/introspect", request.RequestUri?.ToString());
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            Interlocked.Increment(ref factory.introspectionCalls);
            factory.IntrospectionStarted.TrySetResult();
            if (factory.IntrospectionGate is { } gate) await gate.Task.WaitAsync(cancellationToken);
            if (factory.IntrospectionUnavailable) throw new HttpRequestException("Synthetic identity outage.");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    factory.IntrospectionResponse ?? $"{{\"active\":{factory.IntrospectionActive.ToString().ToLowerInvariant()}}}", Encoding.UTF8, "application/json")
            };
        }
    }
}

internal sealed class FakeAssetRepository : IAssetRepository
{
    public Guid AssetId { get; } = Guid.NewGuid();
    public int DeleteCalls { get; private set; }
    public Task<bool> CanAccessAsync(string subject, Guid library, CancellationToken token) => Task.FromResult(true);
    public Task<bool> CanUploadAsync(string subject, Guid library, CancellationToken token) => Task.FromResult(true);
    public Task<IReadOnlyList<Asset>> ListAsync(string subject, Guid library, AssetCursor? before, int limit, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<Asset>>([]);
    public Task<Asset?> FindAsync(string subject, Guid id, CancellationToken token, bool owned = false) =>
        Task.FromResult<Asset?>(null);
    public Task<bool> DeleteAsync(string subject, Guid id, CancellationToken token)
    {
        DeleteCalls++;
        return Task.FromResult(subject == "known" && id == AssetId);
    }
    public Task<bool> ProjectAsync(AssetMessage message, CancellationToken token) => Task.FromResult(true);
    public Task<IReadOnlyList<TimelineBucket>> TimelineAsync(string subject, Guid library, int? year, int? month, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<TimelineBucket>>([]);
}

internal sealed class FakeRepository : ILibraryRepository
{
    public int Calls { get; private set; }
    public int RequestedLimit { get; private set; }
    public bool Unavailable { get; set; }

    public Task<bool> IsEnabledAsync(string subject, CancellationToken cancellationToken)
    {
        Calls++;
        if (Unavailable)
        {
            throw new NpgsqlException("Synthetic outage");
        }
        return Task.FromResult(subject == "known");
    }

    public Task<IReadOnlyList<LibrarySummary>> ListAsync(string subject, Guid? after, int limit, CancellationToken cancellationToken)
    {
        RequestedLimit = limit;
        return Task.FromResult<IReadOnlyList<LibrarySummary>>([
            new(Guid.Parse("00000000-0000-0000-0000-000000000001"), "First"),
            new(Guid.Parse("00000000-0000-0000-0000-000000000002"), "Second")
        ]);
    }
}
