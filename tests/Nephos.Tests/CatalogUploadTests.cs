using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nephos.Library.Api.Assets;
using Nephos.Library.Api.Uploads;
using Nephos.ObjectStorage;
using Npgsql;

namespace Nephos.Tests;

public sealed class CatalogS3FactAttribute : FactAttribute
{
    public CatalogS3FactAttribute()
    {
        if (Environment.GetEnvironmentVariable("S3_TEST_ENDPOINT") is null ||
            Environment.GetEnvironmentVariable("LIBRARY_TEST_CONNECTION") is null)
            Skip = "Requires the disposable S3 and migrated Catalog fixtures.";
    }
}

[Collection("trash-database")]
public sealed class CatalogUploadTests
{
    [CatalogS3Fact]
    public async Task Negotiated_parts_survive_restart_and_configuration_changes_and_publish_exact_original()
    {
        await using var fixture = await Fixture.CreateAsync();
        var bytes = RandomNumberGenerator.GetBytes(UploadSizing.MinimumPartBytes + 19);
        var intent = fixture.Intent(bytes);
        using var service = fixture.Service();
        var session = await service.PrepareAsync(await fixture.Uploads.CreateAsync(intent, fixture.Owner, default), default);
        Assert.Equal(UploadSizing.MinimumPartBytes, session.ChunkSize);
        await Assert.ThrowsAsync<UploadConflictException>(() => service.RetryAsync(session, default));
        await service.PutAsync(session, 1, new MemoryStream(bytes[session.ChunkSize..]), 19, default);
        await service.PutAsync(session, 0, new MemoryStream(bytes[..session.ChunkSize]), session.ChunkSize, default);
        await service.PutAsync(session, 0, new MemoryStream(bytes[..session.ChunkSize]), session.ChunkSize, default);
        var different = bytes[..session.ChunkSize];
        different[0] ^= 1;
        await Assert.ThrowsAsync<UploadConflictException>(() =>
            service.PutAsync(session, 0, new MemoryStream(different), session.ChunkSize, default));

        var restarted = new PostgresUploadRepository(fixture.Runtime, new UploadSizing(6 * 1024 * 1024));
        var resumed = await restarted.CreateAsync(intent, fixture.Owner, default);
        Assert.Equal(session.ChunkSize, resumed.ChunkSize);
        Assert.Equal(session.MultipartId, resumed.MultipartId);
        Assert.Collection((await service.StatusAsync(resumed, default)).ReceivedParts,
            part => Assert.Equal(0, part), part => Assert.Equal(1, part));
        var next = await restarted.CreateAsync(fixture.Intent([1, 2, 3]), fixture.Owner, default);
        Assert.Equal(6 * 1024 * 1024, next.ChunkSize);
        await restarted.CancelAsync(next.Id, default);

        await fixture.VerifyAsync(session);
        Assert.Equal("ready", (await fixture.Uploads.FindAsync(session.Id, default))!.State);
        var asset = await fixture.Assets.FindAsync(fixture.Owner, session.Id, default);
        Assert.NotNull(asset);
        var blob = await fixture.Blobs.ForAssetAsync(session.Id, default);
        Assert.NotNull(blob);
        using var original = await fixture.Store.ReadAsync(blob.ObjectKey, null, default);
        Assert.Equal(intent.Sha256, Convert.ToHexStringLower(await SHA256.HashDataAsync(original.Content)));
    }

    [CatalogS3Fact]
    public async Task Reupload_during_gc_does_not_block_deletion_or_resurrect_the_old_object()
    {
        await using var fixture = await Fixture.CreateAsync();
        var bytes = RandomNumberGenerator.GetBytes(19);
        var first = await fixture.UploadAsync(fixture.Intent(bytes), fixture.Owner, bytes);
        var old = (await fixture.Blobs.ForAssetAsync(first.Id, default))!;
        await fixture.PurgeAsync(first.Id, fixture.Owner);
        var claimed = await fixture.Blobs.ClaimGarbageAsync(default);
        Assert.NotNull(claimed);
        Assert.Equal(old.Id, claimed.Id);

        using var service = fixture.Service();
        var next = await service.PrepareAsync(await fixture.Uploads.CreateAsync(fixture.Intent(bytes), fixture.Owner, default), default);
        await service.PutAsync(next, 0, new MemoryStream(bytes), bytes.Length, default);
        await fixture.VerifyAsync(next);
        Assert.Equal("verifying", (await fixture.Uploads.FindAsync(next.Id, default))!.State);
        await fixture.Media.CollectAsync(default);
        Assert.Null(await fixture.Store.HeadAsync(old.ObjectKey, default));
        await fixture.ExecuteAsync("UPDATE catalog_uploads SET next_attempt_at=now() WHERE id=$1", next.Id);
        await fixture.VerifyAsync(next);
        var replacement = await fixture.Blobs.ForAssetAsync(next.Id, default);
        Assert.NotNull(replacement);
        Assert.NotEqual(old.Id, replacement.Id);
        Assert.NotEqual(old.ObjectKey, replacement.ObjectKey);
        Assert.Equal("ready", (await fixture.Uploads.FindAsync(next.Id, default))!.State);
    }

    [CatalogS3Fact]
    public async Task Cross_owner_dedup_never_shortcuts_authorization_and_last_release_respects_holds()
    {
        await using var fixture = await Fixture.CreateAsync();
        var bytes = RandomNumberGenerator.GetBytes(32);
        var alice = await fixture.UploadAsync(fixture.Intent(bytes), fixture.Owner, bytes);
        var aliceBlob = await fixture.Blobs.ForAssetAsync(alice.Id, default);
        Assert.NotNull(aliceBlob);
        var bob = Guid.NewGuid().ToString();
        var otherLibrary = Guid.NewGuid();
        await fixture.ExecuteAsync("INSERT INTO principals(subject,enabled) VALUES($1,true)", bob);
        await fixture.ExecuteAsync("INSERT INTO libraries(id,name) VALUES($1,'Other owner')", otherLibrary);
        await fixture.ExecuteAsync("INSERT INTO library_members(subject,library_id) VALUES($1,$2)", bob, otherLibrary);
        var bobIntent = fixture.Intent(bytes) with { LibraryId = otherLibrary };
        using var service = fixture.Service();
        var bobUpload = await service.PrepareAsync(await fixture.Uploads.CreateAsync(bobIntent, bob, default), default);
        Assert.Equal("uploading", bobUpload.State);
        Assert.NotNull(bobUpload.MultipartId);
        Assert.Null(await fixture.Assets.FindAsync(bob, alice.Id, default));
        await service.PutAsync(bobUpload, 0, new MemoryStream(bytes), bytes.Length, default);
        await fixture.VerifyAsync(bobUpload);
        Assert.Equal(aliceBlob.Id, (await fixture.Blobs.ForAssetAsync(bobUpload.Id, default))!.Id);
        Assert.Null(await fixture.Assets.FindAsync(bob, alice.Id, default));
        Assert.NotNull(await fixture.Media.RetainAsync(fixture.Owner, alice.Id, default));
        await fixture.PurgeAsync(alice.Id, fixture.Owner);
        await fixture.Media.CollectAsync(default);
        Assert.NotNull(await fixture.Store.HeadAsync(aliceBlob.ObjectKey, default));
        await fixture.PurgeAsync(bobUpload.Id, bob);
        await fixture.Media.CollectAsync(default);
        Assert.NotNull(await fixture.Store.HeadAsync(aliceBlob.ObjectKey, default));
        await fixture.ExecuteAsync("UPDATE catalog_retention_holds SET retained_until=now()-interval '1 second' WHERE asset_id=$1", alice.Id);
        await fixture.Media.CollectAsync(default);
        Assert.Null(await fixture.Store.HeadAsync(aliceBlob.ObjectKey, default));
    }

    [CatalogS3Fact]
    public async Task Corrupt_original_or_revoked_membership_cannot_publish_and_retry_keeps_session_part_size()
    {
        await using var fixture = await Fixture.CreateAsync();
        byte[] bytes = [8, 3, 5];
        using var service = fixture.Service();
        var session = await service.PrepareAsync(await fixture.Uploads.CreateAsync(
            fixture.Intent(bytes) with { Sha256 = new string('0', 64) }, fixture.Owner, default), default);
        await service.PutAsync(session, 0, new MemoryStream(bytes), bytes.Length, default);
        await fixture.VerifyAsync(session);
        Assert.Equal("failed", (await fixture.Uploads.FindAsync(session.Id, default))!.State);
        Assert.Null(await fixture.Assets.FindAsync(fixture.Owner, session.Id, default));
        await fixture.Uploads.RetryAsync(session.Id, default);
        var retried = (await fixture.Uploads.FindAsync(session.Id, default))!;
        Assert.Equal(session.ChunkSize, retried.ChunkSize);
        Assert.NotEqual(session.ObjectKey, retried.ObjectKey);
        await fixture.Uploads.CancelAsync(session.Id, default);

        var revoked = await service.PrepareAsync(await fixture.Uploads.CreateAsync(fixture.Intent(bytes), fixture.Owner, default), default);
        await service.PutAsync(revoked, 0, new MemoryStream(bytes), bytes.Length, default);
        await fixture.ExecuteAsync("UPDATE principals SET enabled=false WHERE subject=$1", fixture.Owner);
        await fixture.VerifyAsync(revoked);
        Assert.Equal("failed", (await fixture.Uploads.FindAsync(revoked.Id, default))!.State);
        Assert.Null(await fixture.Blobs.ForAssetAsync(revoked.Id, default));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly NpgsqlDataSource admin;
        public NpgsqlDataSource Runtime { get; }
        public S3ObjectStore Store { get; }
        public PostgresUploadRepository Uploads { get; }
        public PostgresAssetRepository Assets { get; }
        public PostgresBlobRepository Blobs { get; }
        public ObjectMediaService Media { get; }
        public string Owner { get; } = Guid.NewGuid().ToString();
        public Guid Library { get; } = Guid.NewGuid();

        private Fixture()
        {
            var connection = Environment.GetEnvironmentVariable("LIBRARY_TEST_CONNECTION")!;
            admin = NpgsqlDataSource.Create(connection);
            Runtime = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connection) { Options = "-c role=library_app" }.ConnectionString);
            Store = new(new(Environment.GetEnvironmentVariable("S3_TEST_ENDPOINT")!), "us-east-1",
                "nephos-tests", "test-only-s3-key", "test-only-s3-secret-not-for-production");
            Uploads = new(Runtime, new UploadSizing());
            Assets = new(Runtime);
            Blobs = new(Runtime);
            Media = new(Blobs, Store, new PreviewService(Blobs, Store, new Clients(),
                new ConfigurationBuilder().Build(), NullLogger<PreviewService>.Instance));
        }

        public static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture();
            await fixture.ExecuteAsync("INSERT INTO principals(subject,enabled) VALUES($1,true)", fixture.Owner);
            await fixture.ExecuteAsync("INSERT INTO libraries(id,name) VALUES($1,'S3 contract')", fixture.Library);
            await fixture.ExecuteAsync("INSERT INTO library_members(subject,library_id) VALUES($1,$2)", fixture.Owner, fixture.Library);
            return fixture;
        }

        public UploadService Service() => new(Uploads, Store);
        public UploadIntent Intent(byte[] bytes) => new(Guid.NewGuid(), Library, "original.bin", "application/octet-stream",
            bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), DateTimeOffset.UtcNow);

        public async Task<UploadSession> UploadAsync(UploadIntent intent, string subject, byte[] bytes)
        {
            using var service = Service();
            var upload = await service.PrepareAsync(await Uploads.CreateAsync(intent, subject, default), default);
            await service.PutAsync(upload, 0, new MemoryStream(bytes), bytes.Length, default);
            await VerifyAsync(upload);
            return upload;
        }

        public async Task VerifyAsync(UploadSession upload)
        {
            await Uploads.SealAsync(upload, default);
            var claimed = await Uploads.ClaimAsync(default);
            Assert.NotNull(claimed);
            Assert.Equal(upload.Id, claimed.Id);
            using var worker = new UploadWorker(Uploads, Store, NullLogger<UploadWorker>.Instance);
            await worker.VerifyAsync(claimed, default);
        }

        public async Task PurgeAsync(Guid id, string subject)
        {
            Assert.True(await Assets.DeleteAsync(subject, id, default));
            var lease = Guid.NewGuid();
            await ExecuteAsync("""
                UPDATE assets SET deleted_at=now()-interval '31 days',purge_started_at=now(),
                    purge_lease_id=$2,purge_lease_until=now()+interval '10 minutes' WHERE id=$1
                """, id, lease);
            Assert.True(await new PostgresTrashRepository(Runtime).CompleteAsync(id, lease, default));
        }

        public async Task ExecuteAsync(string sql, params object[] values)
        {
            await using var command = admin.CreateCommand(sql);
            foreach (var value in values) command.Parameters.AddWithValue(value);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Store.Dispose();
            await Runtime.DisposeAsync();
            await admin.DisposeAsync();
        }

        private sealed class Clients : IHttpClientFactory
        {
            public HttpClient CreateClient(string name) => throw new InvalidOperationException("These tests do not render media.");
        }
    }
}
