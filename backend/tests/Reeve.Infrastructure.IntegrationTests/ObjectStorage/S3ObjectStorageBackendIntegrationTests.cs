using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.ObjectStorage;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Storage;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

public sealed class S3ObjectStorageBackendIntegrationTests : IAsyncLifetime
{
    private readonly MinioContainerFixture _minio = new();
    private S3ObjectStorageBackend? _backend;
    private string _bucket = string.Empty;

    public async ValueTask InitializeAsync()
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

    public async ValueTask DisposeAsync()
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

    [Fact]
    public async Task An_upload_aborted_after_its_last_byte_and_before_the_source_ends_leaves_the_old_object()
    {
        _minio.SkipIfUnavailable();
        var old = await SeedAsync("blob/aborted");
        var payload = Encoding.UTF8.GetBytes("the last byte is written, the end never comes");
        var storage = new BackendUploadStorage(_backend!, Namespace, payload.Length);
        var upload = PooledUpload.Create(storage, "blob/aborted", payload.Length, new PutOptions());
        upload.Start();

        await upload.WriteAsync(payload, CancellationToken.None).WaitAsync(Guard);
        await storage.AllBytesRead.WaitAsync(Guard);
        await upload.DisposeAsync().AsTask().WaitAsync(Guard);

        await AssertUnchangedAsync("blob/aborted", old);
    }

    [Fact]
    public async Task An_upload_that_reaches_its_lifetime_after_its_last_byte_leaves_the_old_object()
    {
        _minio.SkipIfUnavailable();
        var old = await SeedAsync("blob/expired");
        var payload = Encoding.UTF8.GetBytes("all bytes written, then the lifetime ends");
        var storage = new BackendUploadStorage(_backend!, Namespace, payload.Length);
        var clock = new FakeTimeProvider();
        await using var handles = new PooledHandles(clock, NullLogger<PooledHandles>.Instance);
        var binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), PoolReplicaId.New(), Substitute.For<IPluginHostServices>());
        var upload = PooledUpload.Create(storage, "blob/expired", payload.Length, new PutOptions());
        var handleId = handles.Open(binding, upload, closeWhenIdle: false, lifetime: PooledHandleLimits.UploadLifetime);
        upload.Start();

        using (var use = handles.Use<PooledUpload>(binding, handleId))
        {
            await use.Resource.WriteAsync(payload, CancellationToken.None).WaitAsync(Guard);
        }

        await storage.AllBytesRead.WaitAsync(Guard);
        clock.Advance(PooledHandleLimits.UploadLifetime);
        await storage.WriteEnded.WaitAsync(Guard);

        await AssertUnchangedAsync("blob/expired", old);
    }

    [Fact]
    public async Task A_zero_hint_stores_the_source_at_its_real_length_after_it_ended()
    {
        _minio.SkipIfUnavailable();
        var payload = Encoding.UTF8.GetBytes("longer than its zero hint");
        await using (var source = new MemoryStream(payload, writable: false))
        {
            await _backend!.WriteAsync(Namespace, "blob/zero-hint", source, 0, sensitive: false, CancellationToken.None).WaitAsync(Guard);
        }

        await AssertUnchangedAsync("blob/zero-hint", payload);
    }

    [Fact]
    public async Task A_source_shorter_than_its_hint_fails_the_put_with_an_argument_exception_and_stores_nothing()
    {
        _minio.SkipIfUnavailable();
        var old = await SeedAsync("blob/mismatch");
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes("short"), writable: false);

        var write = async () => await _backend!.WriteAsync(Namespace, "blob/mismatch", source, 50, sensitive: false, CancellationToken.None).WaitAsync(Guard);

        await write.Should().ThrowAsync<ArgumentException>();
        await AssertUnchangedAsync("blob/mismatch", old);
    }

    [Fact]
    public async Task A_source_longer_than_its_hint_fails_the_put_with_an_argument_exception_and_stores_nothing()
    {
        _minio.SkipIfUnavailable();
        var old = await SeedAsync("blob/overlong");
        await using var source = new MemoryStream(new byte[200], writable: false);

        var write = async () => await _backend!.WriteAsync(Namespace, "blob/overlong", source, 50, sensitive: false, CancellationToken.None).WaitAsync(Guard);

        await write.Should().ThrowAsync<ArgumentException>();
        await AssertUnchangedAsync("blob/overlong", old);
    }

    private const string Namespace = "pooled";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private async Task<byte[]> SeedAsync(string key)
    {
        var old = Encoding.UTF8.GetBytes("the object that was there before");
        await using var source = new MemoryStream(old, writable: false);
        await _backend!.WriteAsync(Namespace, key, source, old.Length, sensitive: false, CancellationToken.None).WaitAsync(Guard);
        return old;
    }

    private async Task AssertUnchangedAsync(string key, byte[] old)
    {
        var metadata = await _backend!.GetMetadataAsync(Namespace, key, CancellationToken.None).WaitAsync(Guard);
        metadata.Should().NotBeNull();
        metadata!.SizeBytes.Should().Be(old.Length);
        await using var read = await _backend.OpenReadAsync(Namespace, key, CancellationToken.None).WaitAsync(Guard);
        read.Should().NotBeNull();
        using var copy = new MemoryStream();
        await read!.CopyToAsync(copy).WaitAsync(Guard);
        copy.ToArray().Should().Equal(old);
    }

    private sealed class BackendUploadStorage(S3ObjectStorageBackend backend, string ns, long expectedBytes) : IObjectStorage
    {
        private readonly TaskCompletionSource allBytesRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource writeEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task AllBytesRead => allBytesRead.Task;

        public Task WriteEnded => writeEnded.Task;

        public ObjectStorageLimits Limits => throw new NotSupportedException();

        public async Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default)
        {
            try
            {
                await backend.WriteAsync(ns, key, new CountingStream(source, expectedBytes, allBytesRead), sizeHint, options?.Sensitive ?? false, ct).ConfigureAwait(false);
            }
            finally
            {
                writeEnded.TrySetResult();
            }
        }

        public Task<bool> ExistsAsync(string key, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<ObjectMetadata?> GetMetadataAsync(string key, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default) => throw new NotSupportedException();

        public Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => throw new NotSupportedException();

        public IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class CountingStream(Stream inner, long expectedBytes, TaskCompletionSource reached) : Stream
    {
        private long total;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            total += read;
            if (total >= expectedBytes)
            {
                reached.TrySetResult();
            }

            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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
