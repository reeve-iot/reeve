using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class S3EnumerationTests
{
    private const string Bucket = "bucket";
    private readonly IAmazonS3 _client = Substitute.For<IAmazonS3>();

    [Fact]
    public async Task Enumeration_reports_the_namespace_original_key_size_and_sensitivity_of_each_object()
    {
        ListsLastPage("reeve/plugin-a/k1", "reeve/plugin%3Ab/k2");
        HeadReturns("reeve/plugin-a/k1", Head("k1", contentLength: 10, sensitive: false, declaredSize: 99));
        HeadReturns("reeve/plugin%3Ab/k2", Head("k2", contentLength: 7, sensitive: true));

        var entries = await Collect(Backend("reeve"));

        entries.Should().Equal(("plugin-a", "k1", 99L, false), ("plugin:b", "k2", 7L, true));
    }

    [Fact]
    public async Task Enumeration_of_one_namespace_lists_under_its_prefix_and_reports_that_namespace()
    {
        ListsLastPage("reeve/plugin-a/k1");
        HeadReturns("reeve/plugin-a/k1", Head("k1", contentLength: 3));

        var entries = await Collect(Backend("reeve"), ns: "plugin-a");

        entries.Should().Equal(("plugin-a", "k1", 3L, false));
        await _client.Received(1).ListObjectsV2Async(
            Arg.Is<ListObjectsV2Request>(request => request.Prefix == "reeve/plugin-a/"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Enumeration_follows_the_continuation_token_across_pages()
    {
        ListsPage(continuation: null, nextToken: "page-2", "p/ns1/a");
        ListsPage(continuation: "page-2", nextToken: null, "p/ns2/b");
        HeadReturns("p/ns1/a", Head("a", contentLength: 1));
        HeadReturns("p/ns2/b", Head("b", contentLength: 2));

        var entries = await Collect(Backend("p"));

        entries.Select(entry => (entry.Namespace, entry.Key)).Should().Equal(("ns1", "a"), ("ns2", "b"));
    }

    [Fact]
    public async Task Enumeration_skips_objects_that_vanished_lack_the_key_header_or_sit_outside_the_prefix()
    {
        ListsLastPage("p/ns/gone", "p/ns/headerless", "other/ns/foreign", "p/loose", "p/ns/kept");
        HeadThrowsNotFound("p/ns/gone");
        HeadReturns("p/ns/headerless", new GetObjectMetadataResponse { ContentLength = 5 });
        HeadReturns("other/ns/foreign", Head("foreign", contentLength: 5));
        HeadReturns("p/loose", Head("loose", contentLength: 5));
        HeadReturns("p/ns/kept", Head("kept", contentLength: 5));

        var entries = await Collect(Backend("p"));

        entries.Should().Equal(("ns", "kept", 5L, false));
    }

    private static GetObjectMetadataResponse Head(string originalKey, long contentLength, bool sensitive = false, long? declaredSize = null)
    {
        var response = new GetObjectMetadataResponse { ContentLength = contentLength };
        response.Metadata["reeve-key"] = originalKey;
        response.Metadata["reeve-sensitive"] = sensitive ? "true" : "false";
        if (declaredSize is { } size)
        {
            response.Metadata["reeve-size-bytes"] = size.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return response;
    }

    private void ListsLastPage(params string[] keys) => ListsPage(null, null, keys);

    private void ListsPage(string? continuation, string? nextToken, params string[] keys) =>
        _client.ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(request => request.ContinuationToken == continuation),
                Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response
            {
                S3Objects = keys.Select(key => new S3Object { Key = key }).ToList(),
                IsTruncated = nextToken is not null,
                NextContinuationToken = nextToken,
            });

    private void HeadReturns(string key, GetObjectMetadataResponse response) =>
        _client.GetObjectMetadataAsync(Arg.Is<GetObjectMetadataRequest>(request => request.Key == key), Arg.Any<CancellationToken>())
            .Returns(response);

    private void HeadThrowsNotFound(string key) =>
        _client.GetObjectMetadataAsync(Arg.Is<GetObjectMetadataRequest>(request => request.Key == key), Arg.Any<CancellationToken>())
            .Returns<GetObjectMetadataResponse>(_ => throw new AmazonS3Exception("missing") { StatusCode = HttpStatusCode.NotFound });

    private S3ObjectStorageBackend Backend(string prefix) => new(
        new S3BackendConfigReader(new S3ConnectionConfig(null, "us-east-1", Bucket, "ak", "sk", prefix, false)),
        new ObjectStorageEncryptor(new EphemeralDataProtectionProvider()),
        BackendCapReader.CreateForTests(),
        NullLogger<S3ObjectStorageBackend>.Instance,
        timeProvider: TimeProvider.System,
        clientFactory: new FixedClientFactory(_client));

    private static async Task<List<(string Namespace, string Key, long Size, bool Sensitive)>> Collect(
        S3ObjectStorageBackend backend, string? ns = null)
    {
        var entries = new List<(string Namespace, string Key, long Size, bool Sensitive)>();
        await foreach (var entry in backend.EnumerateAsync(ns, CancellationToken.None))
        {
            entries.Add(entry);
        }

        return entries;
    }

    private sealed class FixedClientFactory(IAmazonS3 client) : IS3ClientFactory
    {
        public IAmazonS3 Create(S3ConnectionConfig config) => client;
    }
}
