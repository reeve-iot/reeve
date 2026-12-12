using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Text;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Reeve.Egress;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage;

internal sealed class S3ObjectStorageBackend : IObjectStorageBackend, IDisposable
{
    internal const string MetadataOriginalKey = "x-amz-meta-reeve-key";
    internal const string MetadataSensitive = "x-amz-meta-reeve-sensitive";
    internal const string MetadataSizeBytes = "x-amz-meta-reeve-size-bytes";
    internal const string MetadataCreatedUtc = "x-amz-meta-reeve-created-utc";
    internal const string MetadataUpdatedUtc = "x-amz-meta-reeve-updated-utc";

    private const string ShortKeyOriginalKey = "reeve-key";
    private const string ShortKeySensitive = "reeve-sensitive";
    private const string ShortKeySizeBytes = "reeve-size-bytes";
    private const string ShortKeyCreatedUtc = "reeve-created-utc";
    private const string ShortKeyUpdatedUtc = "reeve-updated-utc";

    private readonly S3BackendConfigReader _configReader;
    private readonly ObjectStorageEncryptor _encryptor;
    private readonly BackendCapReader _capReader;
    private readonly ILogger<S3ObjectStorageBackend> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly IS3ClientFactory _clientFactory;

    private readonly Lock _clientGate = new();
    private S3ConnectionConfig? _activeConfig;
    private IAmazonS3? _client;

    public S3ObjectStorageBackend(
        S3BackendConfigReader configReader,
        ObjectStorageEncryptor encryptor,
        BackendCapReader capReader,
        ILogger<S3ObjectStorageBackend> logger,
        IS3ClientFactory clientFactory,
        TimeProvider? timeProvider = null,
        string name = ObjectStorageProviderNames.S3)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        _configReader = configReader ?? throw new ArgumentNullException(nameof(configReader));
        _encryptor = encryptor ?? throw new ArgumentNullException(nameof(encryptor));
        _capReader = capReader ?? throw new ArgumentNullException(nameof(capReader));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
    }

    public string Name { get; }

    public long MaxObjectSizeBytes => _capReader.GetCap(Name, ObjectStorageLimitDefaults.DefaultS3MaxObjectSizeBytes);

    public async Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);

        var (client, cfg) = await GetClientAsync().ConfigureAwait(false);
        try
        {
            var resp = await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = cfg.Bucket,
                Key = BuildObjectKey(cfg.Prefix, ns, key),
            }, ct).ConfigureAwait(false);

            var (sizeBytes, _, createdUtc, updatedUtc) = ReadMetadata(resp.Metadata, key, resp.ContentLength, resp.LastModified ?? _timeProvider.GetUtcNow().UtcDateTime);
            return new ObjectMetadata(key, sizeBytes, createdUtc, updatedUtc);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);

        var (client, cfg) = await GetClientAsync().ConfigureAwait(false);
        GetObjectResponse resp;
        try
        {
            resp = await client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = cfg.Bucket,
                Key = BuildObjectKey(cfg.Prefix, ns, key),
            }, ct).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var body = new IdleTimeoutReadStream(resp.ResponseStream, ReadIdleTimeout);
        var sensitive = TryGetBoolMetadata(resp.Metadata, ShortKeySensitive);
        if (!sensitive)
        {
            return body;
        }

        await using (body)
        {
            using var ms = new MemoryStream();
            await body.CopyToAsync(ms, ct).ConfigureAwait(false);
            var ciphertext = ms.ToArray();
            var plaintext = _encryptor.Decrypt(ciphertext);
            return new MemoryStream(plaintext, writable: false);
        }
    }

    public async Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);
        ArgumentNullException.ThrowIfNull(data);

        var cap = MaxObjectSizeBytes;
        if (size is { } hint)
        {
            ObjectStorageKeyValidator.ValidateSize(hint, cap, nameof(size));
        }

        var (client, cfg) = await GetClientAsync().ConfigureAwait(false);
        var objectKey = BuildObjectKey(cfg.Prefix, ns, key);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset createdUtc = now;
        try
        {
            var existing = await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = cfg.Bucket,
                Key = objectKey,
            }, ct).ConfigureAwait(false);
            if (existing.Metadata[ShortKeyCreatedUtc] is { Length: > 0 } prevCreated
                && DateTimeOffset.TryParse(prevCreated, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            {
                createdUtc = parsed;
            }
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
        }

        long writtenSize;
        Stream uploadStream;
        bool ownUploadStream = false;
        if (sensitive)
        {
            var plaintext = await ReadCappedAsync(data, size, cap, ct).ConfigureAwait(false);
            writtenSize = plaintext.Length;
            var ciphertext = _encryptor.Encrypt(plaintext);
            uploadStream = new MemoryStream(ciphertext, writable: false);
            ownUploadStream = true;
        }
        else if (size is { } hintForUpload && hintForUpload > 0 && hintForUpload <= cap)
        {
            uploadStream = new HintedUploadStream(data, cap, hintForUpload);
            writtenSize = hintForUpload;
        }
        else
        {
            var buffered = await ReadCappedAsync(data, size, cap, ct).ConfigureAwait(false);
            writtenSize = buffered.Length;
            uploadStream = new MemoryStream(buffered, writable: false);
            ownUploadStream = true;
        }

        var putRequest = new PutObjectRequest
        {
            BucketName = cfg.Bucket,
            Key = objectKey,
            InputStream = uploadStream,
            AutoCloseStream = false,
            DisablePayloadSigning = false,
            DisableDefaultChecksumValidation = false,
        };

        putRequest.Metadata.Add(ShortKeyOriginalKey, key);
        putRequest.Metadata.Add(ShortKeySensitive, sensitive ? "true" : "false");
        putRequest.Metadata.Add(ShortKeySizeBytes, writtenSize.ToString(CultureInfo.InvariantCulture));
        putRequest.Metadata.Add(ShortKeyCreatedUtc, createdUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        putRequest.Metadata.Add(ShortKeyUpdatedUtc, now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));

        if (ownUploadStream)
        {
            putRequest.Headers.ContentLength = uploadStream.Length;
        }
        else
        {
            putRequest.Headers.ContentLength = writtenSize;
        }

        await client.PutObjectAsync(putRequest, ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string ns, string key, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);

        var (client, cfg) = await GetClientAsync().ConfigureAwait(false);
        var objectKey = BuildObjectKey(cfg.Prefix, ns, key);

        bool existed;
        try
        {
            await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = cfg.Bucket,
                Key = objectKey,
            }, ct).ConfigureAwait(false);
            existed = true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            existed = false;
        }

        await client.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = cfg.Bucket,
            Key = objectKey,
        }, ct).ConfigureAwait(false);

        return existed;
    }

    public async IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
        string? ns = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (ns is not null)
        {
            ObjectStorageKeyValidator.ValidateNamespace(ns);
        }

        var (client, cfg) = await GetClientAsync().ConfigureAwait(false);
        var listPrefix = ns is null
            ? BuildPathPrefix(cfg.Prefix)
            : BuildPathPrefix(cfg.Prefix) + Uri.EscapeDataString(ns) + "/";
        string? continuationToken = null;
        do
        {
            var listResp = await client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = cfg.Bucket,
                Prefix = listPrefix,
                ContinuationToken = continuationToken,
            }, ct).ConfigureAwait(false);

            foreach (var s3Obj in listResp.S3Objects ?? Enumerable.Empty<S3Object>())
            {
                ct.ThrowIfCancellationRequested();
                var headResp = await TryGetObjectMetadataAsync(client, cfg.Bucket, s3Obj.Key, ct).ConfigureAwait(false);
                if (headResp is null)
                {
                    continue;
                }

                var entry = ToEnumeratedEntry(headResp, s3Obj, ns, cfg);
                if (entry is null)
                {
                    continue;
                }

                yield return entry.Value;
            }

            continuationToken = listResp.IsTruncated == true ? listResp.NextContinuationToken : null;
        }
        while (continuationToken is not null);
    }

    private (string Namespace, string Key, long Size, bool Sensitive)? ToEnumeratedEntry(
        GetObjectMetadataResponse headResp,
        S3Object s3Obj,
        string? ns,
        S3ConnectionConfig cfg)
    {
        var originalKey = headResp.Metadata[ShortKeyOriginalKey];
        if (string.IsNullOrEmpty(originalKey))
        {
            _logger.LogWarning("S3 enumeration: object {Bucket}/{Key} is missing the {MetaKey} metadata header; skipping.",
                cfg.Bucket, s3Obj.Key, ShortKeyOriginalKey);
            return null;
        }

        var (sizeBytes, sensitive, _, _) = ReadMetadata(headResp.Metadata, originalKey, headResp.ContentLength, headResp.LastModified ?? _timeProvider.GetUtcNow().UtcDateTime);
        var nsOut = ns ?? ExtractNamespaceFromObjectKey(cfg.Prefix, s3Obj.Key);
        if (nsOut is null)
        {
            return null;
        }

        return (nsOut, originalKey, sizeBytes, sensitive);
    }

    private static async Task<GetObjectMetadataResponse?> TryGetObjectMetadataAsync(IAmazonS3 client, string bucket, string key, CancellationToken ct)
    {
        try
        {
            return await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = bucket,
                Key = key,
            }, ct).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    internal static string BuildObjectKey(string prefix, string ns, string key)
        => BuildPathPrefix(prefix) + Uri.EscapeDataString(ns) + "/" + Uri.EscapeDataString(key);

    private static string BuildPathPrefix(string prefix)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            return string.Empty;
        }
        var trimmed = prefix.TrimEnd('/');
        return trimmed.Length == 0 ? string.Empty : trimmed + "/";
    }

    private static string? ExtractNamespaceFromObjectKey(string prefix, string objectKey)
    {
        var pathPrefix = BuildPathPrefix(prefix);
        if (!string.IsNullOrEmpty(pathPrefix) && !objectKey.StartsWith(pathPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var remainder = pathPrefix.Length == 0 ? objectKey : objectKey[pathPrefix.Length..];
        var slash = remainder.IndexOf('/');
        if (slash <= 0)
        {
            return null;
        }
        try
        {
            return Uri.UnescapeDataString(remainder[..slash]);
        }
        catch
        {
            return null;
        }
    }

    private static (long Size, bool Sensitive, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc) ReadMetadata(
        MetadataCollection metadata, string fallbackKey, long contentLength, DateTime lastModifiedUtc)
    {
        long size = contentLength;
        if (metadata[ShortKeySizeBytes] is { Length: > 0 } sizeStr
            && long.TryParse(sizeStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSize))
        {
            size = parsedSize;
        }

        bool sensitive = TryGetBoolMetadata(metadata, ShortKeySensitive);

        DateTimeOffset created;
        var updated = new DateTimeOffset(DateTime.SpecifyKind(lastModifiedUtc, DateTimeKind.Utc));
        if (metadata[ShortKeyCreatedUtc] is { Length: > 0 } createdStr
            && DateTimeOffset.TryParse(createdStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedCreated))
        {
            created = parsedCreated;
        }
        else
        {
            created = updated;
        }
        if (metadata[ShortKeyUpdatedUtc] is { Length: > 0 } updatedStr
            && DateTimeOffset.TryParse(updatedStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedUpdated))
        {
            updated = parsedUpdated;
        }

        _ = fallbackKey;
        return (size, sensitive, created, updated);
    }

    private static bool TryGetBoolMetadata(MetadataCollection metadata, string key)
    {
        var v = metadata[key];
        return string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
    }

    private Task<(IAmazonS3 Client, S3ConnectionConfig Config)> GetClientAsync() =>
        Task.FromResult(GetClient());

    private (IAmazonS3 Client, S3ConnectionConfig Config) GetClient()
    {
        var cfg = _configReader.GetConfig();
        if (_client is { } existing && _activeConfig is { } prev && prev.Equals(cfg))
        {
            return (existing, cfg);
        }

        lock (_clientGate)
        {
            if (_client is not null && _activeConfig is { } prev2 && prev2.Equals(cfg))
            {
                return (_client, cfg);
            }

            (_client as IDisposable)?.Dispose();
            _client = _clientFactory.Create(cfg);
            _activeConfig = cfg;
            return (_client, cfg);
        }
    }

    private static async Task<byte[]> ReadCappedAsync(Stream source, long? sizeHint, long cap, CancellationToken ct)
    {
        const int BufferSize = 81920;
        var capacityHint = sizeHint is { } hint && hint <= cap
            ? (int)Math.Min(hint, int.MaxValue)
            : 0;
        using var output = new MemoryStream(capacityHint);

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long total = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }
                total += read;
                if (total > cap)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(source),
                        total,
                        $"Object payload exceeds the maximum of {cap} bytes.");
                }
                output.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return output.ToArray();
    }

    public void Dispose()
    {
        (_client as IDisposable)?.Dispose();
        _client = null;
    }

    internal static readonly TimeSpan ReadIdleTimeout = TimeSpan.FromMinutes(2);

    internal sealed class IdleTimeoutReadStream(Stream inner, TimeSpan idleTimeout) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            idle.CancelAfter(idleTimeout);
            try
            {
                return await inner.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The S3 response body sent no data for {idleTimeout.TotalSeconds:0} seconds.");
            }
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    internal sealed class HintedUploadStream(Stream inner, long cap, long hint) : Stream
    {
        private long _total;
        private byte _held;
        private bool _holding;
        private bool _ended;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.CanSeek ? inner.Length : throw new NotSupportedException();
        public override long Position
        {
            get => _total - (_holding ? 1 : 0);
            set => throw new NotSupportedException();
        }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
            {
                return 0;
            }

            while (!_ended)
            {
                var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    ThrowIfEndedBeforeHint();

                    _ended = true;
                    break;
                }

                _total += read;
                ThrowIfOverLimit(nameof(buffer));

                if (_total < hint)
                {
                    return read;
                }

                _held = buffer.Span[read - 1];
                _holding = true;
                if (read > 1)
                {
                    return read - 1;
                }
            }

            return ReleaseHeldByte(buffer);
        }

        private void ThrowIfEndedBeforeHint()
        {
            if (_total < hint)
            {
                throw new ArgumentException($"The object payload ended at {_total} bytes, before its size hint of {hint} bytes.");
            }
        }

        private void ThrowIfOverLimit(string paramName)
        {
            if (_total > cap || _total > hint)
            {
                throw new ArgumentOutOfRangeException(
                    paramName,
                    _total,
                    _total > cap
                        ? $"Object payload exceeds the maximum of {cap} bytes."
                        : $"Object payload exceeds its size hint of {hint} bytes.");
            }
        }

        private int ReleaseHeldByte(Memory<byte> buffer)
        {
            if (_holding)
            {
                _holding = false;
                buffer.Span[0] = _held;
                return 1;
            }

            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

internal interface IS3ClientFactory
{
    IAmazonS3 Create(S3ConnectionConfig config);
}

internal sealed class DefaultS3ClientFactory(IHostTlsTrust hostTlsTrust) : IS3ClientFactory
{
    public IAmazonS3 Create(S3ConnectionConfig config)
    {
        var awsConfig = new AmazonS3Config
        {
            ForcePathStyle = config.ForcePathStyle,
            HttpClientFactory = new HostTlsS3HttpClientFactory(hostTlsTrust),
            Timeout = HostTlsS3HttpClientFactory.RequestDeadline,
        };
        if (!string.IsNullOrWhiteSpace(config.Endpoint))
        {
            awsConfig.ServiceURL = config.Endpoint;
            awsConfig.AuthenticationRegion = config.Region;
        }
        else
        {
            awsConfig.RegionEndpoint = RegionEndpoint.GetBySystemName(config.Region);
        }

        var credentials = new BasicAWSCredentials(config.AccessKey, config.SecretKey);
        return new AmazonS3Client(credentials, awsConfig);
    }
}

internal sealed class HostTlsS3HttpClientFactory(IHostTlsTrust hostTlsTrust) : Amazon.Runtime.HttpClientFactory
{
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    internal static readonly TimeSpan RequestDeadline = TimeSpan.FromMinutes(30);

    public override HttpClient CreateHttpClient(IClientConfig clientConfig)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = ConnectTimeout,
            AllowAutoRedirect = false,
            UseCookies = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = hostTlsTrust.ValidationCallback,
            }.WithoutSessionResumption(),
        };
        if (clientConfig.GetWebProxy() is { } proxy)
        {
            handler.Proxy = proxy;
        }

        if (clientConfig.MaxConnectionsPerServer is { } maxConnections)
        {
            handler.MaxConnectionsPerServer = maxConnections;
        }

        return new HttpClient(handler, disposeHandler: true) { Timeout = RequestDeadline };
    }
}
