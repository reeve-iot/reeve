using System.Net;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

[Collection(ProcessGcStateCollection.Name)]
public sealed class OciBlobPullMemoryTests
{
    private const string Reference = "localhost:5000/acme/plugin:1.0.0";

    private sealed class BlobHandler(byte[] content, long? declaredLength) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = new ByteArrayContent(content);
            body.Headers.ContentLength = declaredLength ?? content.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
        }
    }

    private sealed class FixedClock : Reeve.Application.Abstractions.ISystemClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private static OciArtifactClient Client(byte[] content, long? declaredLength = null) =>
        new(new HttpClient(new BlobHandler(content, declaredLength)),
            new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions())),
            new OciRegistryTokenCache(new FixedClock()),
            NullLogger<OciArtifactClient>.Instance);

    private static (byte[] Content, string Digest) Blob(int size)
    {
        var content = new byte[size];
        new Random(7).NextBytes(content);
        return (content, "sha256:" + Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant());
    }

    [Fact]
    public async Task Pulling_a_blob_of_declared_length_allocates_about_one_copy_of_it()
    {
        var (content, digest) = Blob(16 * 1024 * 1024);
        var client = Client(content);
        await client.PullBlobAsync(Reference, digest, token: null);

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var pulled = await client.PullBlobAsync(Reference, digest, token: null);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        pulled.Should().Equal(content);
        allocated.Should().BeLessThan(content.Length * 2,
            "growing a buffer and copying it out holds several times the blob on the large-object heap");
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(-1000)]
    [InlineData(-300_000)]
    public async Task A_declared_length_that_is_wrong_does_not_change_what_is_pulled(int delta)
    {
        var (content, digest) = Blob(300_000);
        var declared = content.Length + delta;

        var pulled = await Client(content, declared).PullBlobAsync(Reference, digest, token: null);

        pulled.Should().Equal(content);
    }

    [Fact]
    public async Task A_huge_declared_length_does_not_allocate_it_before_the_body_arrives()
    {
        var (content, digest) = Blob(300_000);
        var client = Client(content, declaredLength: 1L << 30);

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var pulled = await client.PullBlobAsync(Reference, digest, token: null, maxBytes: long.MaxValue);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        pulled.Should().Equal(content);
        allocated.Should().BeLessThan(256L * 1024 * 1024);
    }

    [Fact]
    public async Task A_declared_length_no_array_can_hold_is_refused_as_too_large()
    {
        var (content, digest) = Blob(1000);
        var client = Client(content, declaredLength: 4L << 30);

        var pull = () => client.PullBlobAsync(Reference, digest, token: null, maxBytes: long.MaxValue);

        await pull.Should().ThrowAsync<Reeve.Application.Repositories.OciBlobTooLargeException>();
    }

    [Fact]
    public async Task A_body_longer_than_the_cap_is_refused_whatever_it_declared()
    {
        var (content, digest) = Blob(300_000);
        var client = Client(content, declaredLength: 10);

        var pull = () => client.PullBlobAsync(Reference, digest, token: null, maxBytes: 100_000);

        await pull.Should().ThrowAsync<Reeve.Application.Repositories.OciBlobTooLargeException>();
    }
}
