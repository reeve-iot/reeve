using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage;

internal sealed class FilesystemObjectStorageBackend : IObjectStorageBackend
{
    internal const string SidecarSuffix = ".meta.json";

    private const string TempFileSuffix = ".tmp";

    private static readonly JsonSerializerOptions SidecarJson = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { },
    };

    private readonly FilesystemBackendConfigReader _configReader;
    private readonly ObjectStorageEncryptor _encryptor;
    private readonly BackendCapReader _capReader;
    private readonly ILogger<FilesystemObjectStorageBackend> _logger;
    private readonly TimeProvider _timeProvider;

    public FilesystemObjectStorageBackend(
        FilesystemBackendConfigReader configReader,
        ObjectStorageEncryptor encryptor,
        BackendCapReader capReader,
        ILogger<FilesystemObjectStorageBackend> logger,
        TimeProvider? timeProvider = null,
        string name = ObjectStorageProviderNames.Filesystem)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        _configReader = configReader ?? throw new ArgumentNullException(nameof(configReader));
        _encryptor = encryptor ?? throw new ArgumentNullException(nameof(encryptor));
        _capReader = capReader ?? throw new ArgumentNullException(nameof(capReader));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string Name { get; }

    public long MaxObjectSizeBytes => _capReader.GetCap(Name, ObjectStorageLimitDefaults.DefaultFsMaxObjectSizeBytes);

    private string RootPath => _configReader.GetRootPath();

    public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);

        var (_, sidecarPath) = BuildPaths(ns, key);
        var sidecar = ReadSidecar(sidecarPath);
        return Task.FromResult<ObjectMetadata?>(sidecar is null
            ? null
            : new ObjectMetadata(key, sidecar.SizeBytes, sidecar.CreatedUtc, sidecar.UpdatedUtc));
    }

    public async Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);

        var (payloadPath, sidecarPath) = BuildPaths(ns, key);
        var sidecar = ReadSidecar(sidecarPath);
        if (sidecar is null)
        {
            return null;
        }

        FileStream payload;
        try
        {
            payload = new FileStream(
                payloadPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                useAsync: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        if (!sidecar.Sensitive)
        {
            return payload;
        }

        byte[] ciphertext;
        await using (payload.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            await payload.CopyToAsync(buffer, ct).ConfigureAwait(false);
            ciphertext = buffer.ToArray();
        }
        var plaintext = _encryptor.Decrypt(ciphertext);
        return new MemoryStream(plaintext, writable: false);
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

        var (payloadPath, sidecarPath) = BuildPaths(ns, key);
        var directory = Path.GetDirectoryName(payloadPath)
            ?? throw new InvalidOperationException("FS backend: derived payload path has no directory.");
        Directory.CreateDirectory(directory);

        CleanupOrphanedTempFiles(directory, payloadPath);
        CleanupOrphanedTempFiles(directory, sidecarPath);

        var tempPayload = MakeTempPath(payloadPath);
        var tempSidecar = MakeTempPath(sidecarPath);
        long writtenSize;
        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset createdUtc;

        SidecarMetadata? existingSidecar;
        try
        {
            existingSidecar = ReadSidecar(sidecarPath);
        }
        catch (InvalidDataException ex)
        {
            _logger.LogWarning(ex, "FS backend: overwriting the unreadable sidecar at {Path}.", sidecarPath);
            existingSidecar = null;
        }
        createdUtc = existingSidecar?.CreatedUtc ?? now;

        try
        {
            if (sensitive)
            {
                var plaintext = await ReadCappedAsync(data, size, cap, ct).ConfigureAwait(false);
                writtenSize = plaintext.Length;
                var ciphertext = _encryptor.Encrypt(plaintext);
                await File.WriteAllBytesAsync(tempPayload, ciphertext, ct).ConfigureAwait(false);
            }
            else
            {
                writtenSize = await CopyCappedAsync(data, tempPayload, size, cap, ct).ConfigureAwait(false);
            }

            var sidecarPayload = new SidecarMetadata(
                Key: key,
                SizeBytes: writtenSize,
                Sensitive: sensitive,
                CreatedUtc: createdUtc,
                UpdatedUtc: now);
            var sidecarBytes = JsonSerializer.SerializeToUtf8Bytes(sidecarPayload, SidecarJson);
            await File.WriteAllBytesAsync(tempSidecar, sidecarBytes, ct).ConfigureAwait(false);

            File.Move(tempPayload, payloadPath, overwrite: true);
            File.Move(tempSidecar, sidecarPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPayload);
            TryDelete(tempSidecar);
            throw;
        }
    }

    public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);

        var (payloadPath, sidecarPath) = BuildPaths(ns, key);
        var existed = File.Exists(payloadPath) || File.Exists(sidecarPath);

        TryDelete(payloadPath);
        TryDelete(sidecarPath);

        return Task.FromResult(existed);
    }

    public async IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
        string? ns = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (ns is not null)
        {
            ObjectStorageKeyValidator.ValidateNamespace(ns);
        }

        var root = RootPath;
        if (!Directory.Exists(root))
        {
            yield break;
        }

        IEnumerable<string> namespaceDirs;
        if (ns is not null)
        {
            var p = Path.Combine(root, ns);
            namespaceDirs = Directory.Exists(p) ? new[] { p } : Array.Empty<string>();
        }
        else
        {
            namespaceDirs = Directory.EnumerateDirectories(root);
        }

        foreach (var nsDir in namespaceDirs.OrderBy(d => d, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var nsName = Path.GetFileName(nsDir);
            if (string.IsNullOrEmpty(nsName))
            {
                continue;
            }

            foreach (var sidecar in Directory.EnumerateFiles(nsDir, "*" + SidecarSuffix, SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var meta = ReadSidecar(sidecar);
                if (meta is null)
                {
                    continue;
                }

                yield return (nsName, meta.Key, meta.SizeBytes, meta.Sensitive);
            }

            await Task.Yield();
        }
    }

    internal (string PayloadPath, string SidecarPath) BuildPaths(string ns, string key)
    {
        var hash = HashKey(key);
        var prefix = hash[..2];
        var rootPath = RootPath;
        var basePath = Path.Combine(rootPath, ns, prefix, hash);
        return (basePath, basePath + SidecarSuffix);
    }

    internal static string HashKey(string key)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }

    private static async Task<long> CopyCappedAsync(Stream source, string targetPath, long? sizeHint, long cap, CancellationToken ct)
    {
        const int BufferSize = 81920;

        await using var output = new FileStream(
            targetPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: BufferSize,
            useAsync: true);

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        long total = 0;
        try
        {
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

                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return total;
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

    private static SidecarMetadata? ReadSidecar(string sidecarPath)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(
                sidecarPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                useAsync: false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        using (stream)
        {
            try
            {
                return JsonSerializer.Deserialize<SidecarMetadata>(stream, SidecarJson)
                    ?? throw new InvalidDataException($"FS backend: the sidecar at {sidecarPath} holds no metadata.");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"FS backend: the sidecar at {sidecarPath} is not valid metadata.", ex);
            }
        }
    }

    private static string MakeTempPath(string finalPath)
        => string.Concat(finalPath, TempFileSuffix, ".", Guid.NewGuid().ToString("N"));

    private static void CleanupOrphanedTempFiles(string directory, string finalPath)
    {
        try
        {
            var prefix = Path.GetFileName(finalPath) + TempFileSuffix;
            foreach (var temp in Directory.EnumerateFiles(directory, prefix + "*", SearchOption.TopDirectoryOnly))
            {
                TryDelete(temp);
            }
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (IOException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    internal sealed record SidecarMetadata(
        [property: JsonPropertyName("key")] string Key,
        [property: JsonPropertyName("sizeBytes")] long SizeBytes,
        [property: JsonPropertyName("sensitive")] bool Sensitive,
        [property: JsonPropertyName("createdUtc")] DateTimeOffset CreatedUtc,
        [property: JsonPropertyName("updatedUtc")] DateTimeOffset UpdatedUtc);
}
