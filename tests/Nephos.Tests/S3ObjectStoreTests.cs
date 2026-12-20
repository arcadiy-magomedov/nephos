using System.Security.Cryptography;
using Nephos.ObjectStorage;

namespace Nephos.Tests;

public sealed class S3FactAttribute : FactAttribute
{
    public S3FactAttribute()
    {
        if (Environment.GetEnvironmentVariable("S3_TEST_ENDPOINT") is null)
            Skip = "Requires the disposable S3 contract fixture.";
    }
}

public sealed class S3ObjectStoreTests
{
    [S3Fact]
    public async Task Multipart_retries_out_of_order_completion_ranges_and_integrity_work_against_provider()
    {
        using var store = new S3ObjectStore(new(Environment.GetEnvironmentVariable("S3_TEST_ENDPOINT")!),
            "us-east-1", "nephos-tests", "test-only-s3-key", "test-only-s3-secret-not-for-production");
        var key = "qualification/" + Guid.NewGuid().ToString("N");
        await store.CheckAsync(TestContextToken);
        var uploadId = await store.InitiateAsync(key, TestContextToken);
        var first = RandomNumberGenerator.GetBytes(5 * 1024 * 1024);
        byte[] last = [7, 8, 9];
        try
        {
            Assert.Null(await store.HeadAsync(key, TestContextToken));
            var lastETag = await store.UploadPartAsync(key, uploadId, 2, last, Hash(last), TestContextToken);
            var firstETag = await store.UploadPartAsync(key, uploadId, 1, first, Hash(first), TestContextToken);
            Assert.Equal(firstETag, await store.UploadPartAsync(key, uploadId, 1, first, Hash(first), TestContextToken));
            var pending = new List<PendingMultipart>();
            await foreach (var entry in store.PendingAsync(TestContextToken)) pending.Add(entry);
            Assert.Contains(pending, entry => entry.Key == key && entry.UploadId == uploadId);
            await store.CompleteAsync(key, uploadId, [new(1, firstETag, Hash(first)), new(2, lastETag, Hash(last))], TestContextToken);
            Assert.Equal(first.LongLength + last.Length, (await store.HeadAsync(key, TestContextToken))!.Size);
            using (var read = await store.ReadAsync(key, null, TestContextToken))
            using (var output = new MemoryStream())
            {
                await read.Content.CopyToAsync(output, TestContextToken);
                Assert.Equal(Hash([.. first, .. last]), Hash(output.ToArray()));
            }
            using (var read = await store.ReadAsync(key, "bytes=3-11", TestContextToken))
            using (var output = new MemoryStream())
            {
                await read.Content.CopyToAsync(output, TestContextToken);
                Assert.Equal(first[3..12], output.ToArray());
                Assert.Equal(9, read.Length);
                Assert.StartsWith("bytes 3-11/", read.ContentRange);
            }
            await store.DeleteAsync(key, TestContextToken);
            Assert.Null(await store.HeadAsync(key, TestContextToken));
        }
        finally
        {
            await store.AbortAsync(key, uploadId, TestContextToken);
            await store.DeleteAsync(key, TestContextToken);
        }
    }

    [S3Fact]
    public async Task Provider_rejects_a_part_whose_bytes_do_not_match_its_checksum()
    {
        using var store = new S3ObjectStore(new(Environment.GetEnvironmentVariable("S3_TEST_ENDPOINT")!),
            "us-east-1", "nephos-tests", "test-only-s3-key", "test-only-s3-secret-not-for-production");
        var key = "qualification/" + Guid.NewGuid().ToString("N");
        var uploadId = await store.InitiateAsync(key, TestContextToken);
        try
        {
            await Assert.ThrowsAsync<ObjectStoreException>(() =>
                store.UploadPartAsync(key, uploadId, 1, [1, 2, 3], new string('0', 64), TestContextToken));
            Assert.Null(await store.HeadAsync(key, TestContextToken));
        }
        finally { await store.AbortAsync(key, uploadId, TestContextToken); }
    }

    private static CancellationToken TestContextToken => CancellationToken.None;
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
