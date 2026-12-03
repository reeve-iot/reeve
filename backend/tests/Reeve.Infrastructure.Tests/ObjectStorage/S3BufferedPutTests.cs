using System.Globalization;
using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class S3BufferedPutTests
{
    private const long Cap = 64;
    private const string Namespace = "pooled";
    private const string Key = "blob/buffered";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private readonly IAmazonS3 client = Substitute.For<IAmazonS3>();
    private readonly List<PutCapture> puts = [];

    public S3BufferedPutTests()
    {
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<GetObjectMetadataResponse>(_ => throw new AmazonS3Exception("missing") { StatusCode = HttpStatusCode.NotFound });
        client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var request = call.Arg<PutObjectRequest>();
                using var body = new MemoryStream();
                await request.InputStream.CopyToAsync(body);
                puts.Add(new PutCapture(
                    body.ToArray(),
                    request.Headers.ContentLength,
                    request.Metadata["reeve-size-bytes"],
                    request.Metadata["reeve-sensitive"]));
                return new PutObjectResponse();
            });
    }

    [Fact]
    public async Task A_zero_hint_stores_the_source_at_its_real_length()
    {
        var payload = Enumerable.Range(0, 40).Select(index => (byte)index).ToArray();
        using var backend = BuildBackend();
        await using var source = new MemoryStream(payload, writable: false);

        await backend.WriteAsync(Namespace, Key, source, 0, sensitive: false, CancellationToken.None).WaitAsync(Guard);

        var put = puts.Should().ContainSingle().Which;
        put.Body.Should().Equal(payload);
        put.ContentLength.Should().Be(payload.Length);
        put.SizeMetadata.Should().Be(payload.Length.ToString(CultureInfo.InvariantCulture));
        put.SensitiveMetadata.Should().Be("false");
    }

    [Fact]
    public async Task A_source_over_the_cap_is_refused_on_the_buffered_path_and_nothing_is_put()
    {
        using var backend = BuildBackend();
        await using var source = new MemoryStream(new byte[Cap + 1], writable: false);

        var write = async () => await backend.WriteAsync(Namespace, Key, source, 0, sensitive: false, CancellationToken.None).WaitAsync(Guard);

        await write.Should().ThrowAsync<ArgumentOutOfRangeException>();
        puts.Should().BeEmpty();
        await client.DidNotReceiveWithAnyArgs().PutObjectAsync(default!, default);
    }

    [Fact]
    public async Task A_sensitive_put_whose_hint_does_not_match_the_source_is_stored_at_its_real_length()
    {
        var payload = Enumerable.Range(0, 20).Select(index => (byte)(index + 1)).ToArray();
        using var backend = BuildBackend();
        await using var source = new MemoryStream(payload, writable: false);

        await backend.WriteAsync(Namespace, Key, source, 50, sensitive: true, CancellationToken.None).WaitAsync(Guard);

        var put = puts.Should().ContainSingle().Which;
        put.SizeMetadata.Should().Be(payload.Length.ToString(CultureInfo.InvariantCulture));
        put.SensitiveMetadata.Should().Be("true");
        put.Body.Should().NotEqual(payload, "a sensitive object is stored encrypted");
        put.ContentLength.Should().Be(put.Body.Length);
    }

    private S3ObjectStorageBackend BuildBackend() => new(
        new S3BackendConfigReader(new S3ConnectionConfig(
            Endpoint: null, Region: "us-east-1", Bucket: "bucket", AccessKey: "ak", SecretKey: "sk", Prefix: "reeve", ForcePathStyle: false)),
        new ObjectStorageEncryptor(new EphemeralDataProtectionProvider()),
        BackendCapReader.CreateForTests(new Dictionary<string, long> { [ObjectStorageProviderNames.S3] = Cap }),
        NullLogger<S3ObjectStorageBackend>.Instance,
        new SubstituteClientFactory(client));

    private sealed record PutCapture(byte[] Body, long ContentLength, string? SizeMetadata, string? SensitiveMetadata);

    private sealed class SubstituteClientFactory(IAmazonS3 client) : IS3ClientFactory
    {
        public IAmazonS3 Create(S3ConnectionConfig config) => client;
    }
}
