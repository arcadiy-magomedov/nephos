using Nephos.Library.Api.Uploads;
using Nephos.ObjectStorage;

namespace Nephos.Tests;

public sealed class UploadSessionTests
{
    [Theory]
    [InlineData("../escape.jpg", 4, "image/jpeg", true)]
    [InlineData("valid.jpg", 0, "image/jpeg", true)]
    [InlineData("valid.jpg", 8589934593, "image/jpeg", true)]
    [InlineData("valid.html", 4, "text/html", true)]
    [InlineData("valid.jpg", 4, "image/jpeg", false)]
    [InlineData("vector.svg", 4, "image/svg+xml", true)]
    public void Invalid_domain_intents_are_rejected(string name, long size, string mediaType, bool validHash)
    {
        Assert.False(new UploadIntent(Guid.NewGuid(), Guid.NewGuid(), name, mediaType, size,
            validHash ? new string('a', 64) : "invalid").IsValid());
    }

    [Theory]
    [InlineData("photo.heic", "image/heic")]
    [InlineData("book.pdf", "application/pdf")]
    [InlineData("book.epub", "application/epub+zip")]
    [InlineData("movie.mkv", "video/x-matroska")]
    [InlineData("album.flac", "audio/flac")]
    public void Domain_policy_accepts_supported_media(string name, string mediaType)
    {
        Assert.True(new UploadIntent(Guid.NewGuid(), Guid.NewGuid(), name, mediaType, 7, new string('a', 64)).IsValid());
    }

    [Fact]
    public void Negotiation_respects_provider_limits_server_preference_and_client_capacity()
    {
        var sizing = new UploadSizing(8 * 1024 * 1024);
        Assert.Equal(6 * 1024 * 1024, sizing.Select(8L * 1024 * 1024 * 1024, 6 * 1024 * 1024));
        Assert.Equal(8 * 1024 * 1024, sizing.Select(7));
        Assert.Throws<UploadConflictException>(() => sizing.Select(7, 4 * 1024 * 1024));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UploadSizing(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UploadSizing(UploadSizing.MaximumPartBytes + 1));
    }

    [Fact]
    public void Object_adapter_has_no_dependency_on_catalog_or_other_application_services()
    {
        Assert.DoesNotContain(typeof(S3ObjectStore).Assembly.GetReferencedAssemblies(),
            reference => reference.Name?.StartsWith("Nephos.", StringComparison.Ordinal) == true);
    }
}
