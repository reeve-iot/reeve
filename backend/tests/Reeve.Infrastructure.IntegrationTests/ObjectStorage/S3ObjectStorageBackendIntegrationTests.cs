using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

public sealed class S3ObjectStorageBackendIntegrationTests : IAsyncLifetime
{
    private readonly MinioContainerFixture _minio = new();
    private S3ObjectStorageBackend? _backend;
    private string _bucket = string.Empty;

    public async Task InitializeAsync()
    {
        await _minio.InitializeAsync().ConfigureAwait(false);
        if (!_minio.Started)
        {
            return;
        }

        _bucket = $"{MinioContainerFixture.DefaultBucket}-{Guid.NewGuid():N}".ToLowerInvariant();
        await S3TestHelpers.EnsureBucketAsync(_minio.Endpoint, MinioContainerFixture.AccessKey, MinioContainerFixture.SecretKey, _bucket).ConfigureAwait(false);

        _backend = S3TestHelpers.BuildBackend(_minio.Endpoint, MinioContainerFixture.AccessKey, MinioContainerFixture.SecretKey, _bucket, prefix: "reeve");
    }

    public async Task DisposeAsync()
    {
        if (_minio.Started)
        {
            try
            {
                await S3TestHelpers.PurgeBucketAsync(_minio.Endpoint, MinioContainerFixture.AccessKey, MinioContainerFixture.SecretKey, _bucket).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        await _minio.DisposeAsync().ConfigureAwait(false);
    }

    [SkippableFact]
    public async Task Round_trip_plain_payload()
    {
        _minio.SkipIfUnavailable();
        var backend = _backend!;

        var payload = Encoding.UTF8.GetBytes("hello s3 backend");
        await using (var src = new MemoryStream(payload, writable: false))
        {
            await backend.WriteAsync("p1", "blob/a", src, payload.Length, sensitive: false, CancellationToken.None);
        }

        await using var read = await backend.OpenReadAsync("p1", "blob/a", CancellationToken.None);
        read.Should().NotBeNull();
        using var ms = new MemoryStream();
        await read!.CopyToAsync(ms);
        ms.ToArray().Should().Equal(payload);

        var rawOnS3 = await S3TestHelpers.GetRawObjectAsync(_minio.Endpoint, MinioContainerFixture.AccessKey, MinioContainerFixture.SecretKey, _bucket, S3ObjectStorageBackend.BuildObjectKey("reeve", "p1", "blob/a"));
        rawOnS3.Should().Equal(payload);
    }

    [SkippableFact]
    public async Task Round_trip_sensitive_payload_stores_ciphertext_on_S3()
    {
        _minio.SkipIfUnavailable();
        var backend = _backend!;

        var payload = Encoding.UTF8.GetBytes("super-secret-fabric-key");
        await using (var src = new MemoryStream(payload, writable: false))
        {
            await backend.WriteAsync("matter-plugin", "fabric/abc", src, payload.Length, sensitive: true, CancellationToken.None);
        }

        await using var read = await backend.OpenReadAsync("matter-plugin", "fabric/abc", CancellationToken.None);
        read.Should().NotBeNull();
        using var ms = new MemoryStream();
        await read!.CopyToAsync(ms);
        ms.ToArray().Should().Equal(payload);

        var rawOnS3 = await S3TestHelpers.GetRawObjectAsync(_minio.Endpoint, MinioContainerFixture.AccessKey, MinioContainerFixture.SecretKey, _bucket, S3ObjectStorageBackend.BuildObjectKey("reeve", "matter-plugin", "fabric/abc"));
        rawOnS3.Should().NotEqual(payload, "sensitive payload must not land in S3 as plaintext");
        rawOnS3.Length.Should().BeGreaterThan(payload.Length, "data-protection framing adds a few bytes");
    }

    [SkippableFact]
    public async Task EnumerateAsync_filters_by_namespace_and_surfaces_sensitive_flag()
    {
        _minio.SkipIfUnavailable();
        var backend = _backend!;

        await using (var src1 = new MemoryStream(Encoding.UTF8.GetBytes("plain"), writable: false))
        {
            await backend.WriteAsync("matter-plugin", "config", src1, 5, sensitive: false, CancellationToken.None);
        }
        await using (var src2 = new MemoryStream(Encoding.UTF8.GetBytes("secret"), writable: false))
        {
            await backend.WriteAsync("matter-plugin", "fabric/x", src2, 6, sensitive: true, CancellationToken.None);
        }
        await using (var src3 = new MemoryStream(Encoding.UTF8.GetBytes("other"), writable: false))
        {
            await backend.WriteAsync("other-plugin", "config", src3, 5, sensitive: false, CancellationToken.None);
        }

        var matterEntries = new List<(string Ns, string Key, long Size, bool Sensitive)>();
        await foreach (var entry in backend.EnumerateAsync("matter-plugin", CancellationToken.None))
        {
            matterEntries.Add(entry);
        }
        matterEntries.Should().HaveCount(2);
        matterEntries.Should().Contain(e => e.Ns == "matter-plugin" && e.Key == "config" && !e.Sensitive);
        matterEntries.Should().Contain(e => e.Ns == "matter-plugin" && e.Key == "fabric/x" && e.Sensitive);

        var allEntries = new List<(string Ns, string Key, long Size, bool Sensitive)>();
        await foreach (var entry in backend.EnumerateAsync(ns: null, CancellationToken.None))
        {
            allEntries.Add(entry);
        }
        allEntries.Should().HaveCount(3);
    }

    [SkippableFact]
    public async Task Delete_returns_false_for_absent_object_and_true_when_present()
    {
        _minio.SkipIfUnavailable();
        var backend = _backend!;

        (await backend.DeleteAsync("p1", "never-existed", CancellationToken.None)).Should().BeFalse();

        await using (var src = new MemoryStream(Encoding.UTF8.GetBytes("x"), writable: false))
        {
            await backend.WriteAsync("p1", "to-delete", src, 1, sensitive: false, CancellationToken.None);
        }

        (await backend.DeleteAsync("p1", "to-delete", CancellationToken.None)).Should().BeTrue();
        (await backend.DeleteAsync("p1", "to-delete", CancellationToken.None)).Should().BeFalse();
    }

    [SkippableFact]
    public async Task GetMetadata_returns_null_for_missing_object()
    {
        _minio.SkipIfUnavailable();
        var backend = _backend!;
        var meta = await backend.GetMetadataAsync("p1", "missing", CancellationToken.None);
        meta.Should().BeNull();
    }
}

internal static class S3TestHelpers
{
    public static S3ObjectStorageBackend BuildBackend(string endpoint, string accessKey, string secretKey, string bucket, string prefix)
    {
        var dpp = new EphemeralDataProtectionProvider();
        var encryptor = new ObjectStorageEncryptor(dpp);
        var capReader = BackendCapReader.CreateForTests();
        var config = new S3ConnectionConfig(
            Endpoint: endpoint,
            Region: "us-east-1",
            Bucket: bucket,
            AccessKey: accessKey,
            SecretKey: secretKey,
            Prefix: prefix,
            ForcePathStyle: true);
        var configReader = new S3BackendConfigReader(config);
        return new S3ObjectStorageBackend(
            configReader,
            encryptor,
            capReader,
            NullLogger<S3ObjectStorageBackend>.Instance,
            new DefaultS3ClientFactory(Reeve.Infrastructure.Security.HostTlsTrust.None));
    }

    public static async Task EnsureBucketAsync(string endpoint, string accessKey, string secretKey, string bucket)
    {
        using var client = BuildRawClient(endpoint, accessKey, secretKey);
        try
        {
            await client.PutBucketAsync(new Amazon.S3.Model.PutBucketRequest
            {
                BucketName = bucket,
            }).ConfigureAwait(false);
        }
        catch (Amazon.S3.AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict
                                                     || ex.ErrorCode == "BucketAlreadyOwnedByYou"
                                                     || ex.ErrorCode == "BucketAlreadyExists")
        {
        }
    }

    public static async Task PurgeBucketAsync(string endpoint, string accessKey, string secretKey, string bucket)
    {
        using var client = BuildRawClient(endpoint, accessKey, secretKey);
        string? token = null;
        do
        {
            var list = await client.ListObjectsV2Async(new Amazon.S3.Model.ListObjectsV2Request
            {
                BucketName = bucket,
                ContinuationToken = token,
            }).ConfigureAwait(false);

            foreach (var obj in list.S3Objects ?? Enumerable.Empty<Amazon.S3.Model.S3Object>())
            {
                await client.DeleteObjectAsync(new Amazon.S3.Model.DeleteObjectRequest
                {
                    BucketName = bucket,
                    Key = obj.Key,
                }).ConfigureAwait(false);
            }
            token = list.IsTruncated == true ? list.NextContinuationToken : null;
        }
        while (token is not null);

        try
        {
            await client.DeleteBucketAsync(new Amazon.S3.Model.DeleteBucketRequest { BucketName = bucket }).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public static async Task<byte[]> GetRawObjectAsync(string endpoint, string accessKey, string secretKey, string bucket, string objectKey)
    {
        using var client = BuildRawClient(endpoint, accessKey, secretKey);
        using var resp = await client.GetObjectAsync(new Amazon.S3.Model.GetObjectRequest
        {
            BucketName = bucket,
            Key = objectKey,
        }).ConfigureAwait(false);
        using var ms = new MemoryStream();
        await resp.ResponseStream.CopyToAsync(ms).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static Amazon.S3.AmazonS3Client BuildRawClient(string endpoint, string accessKey, string secretKey)
    {
        var cfg = new Amazon.S3.AmazonS3Config
        {
            ServiceURL = endpoint,
            ForcePathStyle = true,
            AuthenticationRegion = "us-east-1",
        };
        return new Amazon.S3.AmazonS3Client(new Amazon.Runtime.BasicAWSCredentials(accessKey, secretKey), cfg);
    }
}
