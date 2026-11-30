using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class FilesystemObjectStorageBackendTests : IDisposable
{
    private readonly string _root;
    private readonly FilesystemObjectStorageBackend _backend;
    private readonly ObjectStorageEncryptor _encryptor;

    public FilesystemObjectStorageBackendTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "fs-backend-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var dpp = new EphemeralDataProtectionProvider();
        _encryptor = new ObjectStorageEncryptor(dpp);
        var capReader = BackendCapReader.CreateForTests();
        var configReader = new FilesystemBackendConfigReader(_root);
        _backend = new FilesystemObjectStorageBackend(
            configReader,
            _encryptor,
            capReader,
            NullLogger<FilesystemObjectStorageBackend>.Instance);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task Name_is_fs()
    {
        _backend.Name.Should().Be("fs");
        await Task.CompletedTask;
    }

    [Fact]
    public void MaxObjectSizeBytes_defaults_to_5GB()
    {
        _backend.MaxObjectSizeBytes.Should().Be(ObjectStorageLimitDefaults.DefaultFsMaxObjectSizeBytes);
    }

    [Fact]
    public async Task Round_trip_plain_payload()
    {
        var payload = Encoding.UTF8.GetBytes("hello fs backend");
        await using (var source = new MemoryStream(payload, writable: false))
        {
            await _backend.WriteAsync("p1", "blob/a", source, payload.Length, sensitive: false, CancellationToken.None);
        }

        var (payloadPath, sidecarPath) = _backend.BuildPaths("p1", "blob/a");
        File.Exists(payloadPath).Should().BeTrue();
        File.Exists(sidecarPath).Should().BeTrue();

        var onDisk = await File.ReadAllBytesAsync(payloadPath);
        onDisk.Should().Equal(payload);

        await using var read = await _backend.OpenReadAsync("p1", "blob/a", CancellationToken.None);
        read.Should().NotBeNull();
        using var ms = new MemoryStream();
        await read!.CopyToAsync(ms);
        ms.ToArray().Should().Equal(payload);
    }

    [Fact]
    public async Task Round_trip_sensitive_payload_encrypts_on_disk()
    {
        var plaintext = Encoding.UTF8.GetBytes("super-secret");
        await using (var source = new MemoryStream(plaintext, writable: false))
        {
            await _backend.WriteAsync("p1", "secret", source, plaintext.Length, sensitive: true, CancellationToken.None);
        }

        var (payloadPath, sidecarPath) = _backend.BuildPaths("p1", "secret");
        File.Exists(payloadPath).Should().BeTrue();
        File.Exists(sidecarPath).Should().BeTrue();

        var onDisk = await File.ReadAllBytesAsync(payloadPath);
        onDisk.Should().NotEqual(plaintext);
        onDisk.Length.Should().BeGreaterThan(plaintext.Length);

        await using var read = await _backend.OpenReadAsync("p1", "secret", CancellationToken.None);
        read.Should().NotBeNull();
        using var ms = new MemoryStream();
        await read!.CopyToAsync(ms);
        ms.ToArray().Should().Equal(plaintext);
    }

    [Fact]
    public async Task Sidecar_records_original_key_size_and_sensitive_flag()
    {
        var payload = Encoding.UTF8.GetBytes("sidecar-check");
        await using (var src = new MemoryStream(payload, writable: false))
        {
            await _backend.WriteAsync("p1", "fabric/abc", src, payload.Length, sensitive: true, CancellationToken.None);
        }

        var (_, sidecarPath) = _backend.BuildPaths("p1", "fabric/abc");
        var sidecarJson = await File.ReadAllTextAsync(sidecarPath);
        sidecarJson.Should().Contain("\"key\":\"fabric/abc\"");
        sidecarJson.Should().Contain("\"sensitive\":true");
        sidecarJson.Should().Contain("\"sizeBytes\":" + payload.Length);
    }

    [Fact]
    public async Task EnumerateAsync_surfaces_sensitive_flag()
    {
        await WriteAsync("p1", "k-plain", "abc", sensitive: false);
        await WriteAsync("p1", "k-sensitive", "xyz", sensitive: true);
        await WriteAsync("p2", "k-other", "qq", sensitive: false);

        var all = new List<(string Ns, string Key, long Size, bool Sensitive)>();
        await foreach (var row in _backend.EnumerateAsync("p1"))
        {
            all.Add(row);
        }

        all.Should().HaveCount(2);
        all.Should().ContainSingle(r => r.Key == "k-plain" && !r.Sensitive);
        all.Should().ContainSingle(r => r.Key == "k-sensitive" && r.Sensitive);
    }

    [Fact]
    public async Task EnumerateAsync_without_namespace_yields_all_namespaces()
    {
        await WriteAsync("p1", "k1", "a", false);
        await WriteAsync("p2", "k2", "b", true);

        var rows = new List<(string Ns, string Key, long Size, bool Sensitive)>();
        await foreach (var r in _backend.EnumerateAsync())
        {
            rows.Add(r);
        }

        rows.Select(r => r.Ns).Distinct().Should().BeEquivalentTo("p1", "p2");
    }

    [Fact]
    public async Task DeleteAsync_returns_false_for_missing_object()
    {
        var deleted = await _backend.DeleteAsync("p1", "nope", CancellationToken.None);
        deleted.Should().BeFalse();
    }

    [Fact]
    public async Task DeleteAsync_removes_payload_and_sidecar()
    {
        await WriteAsync("p1", "k", "v", sensitive: false);
        var (payloadPath, sidecarPath) = _backend.BuildPaths("p1", "k");
        File.Exists(payloadPath).Should().BeTrue();

        var deleted = await _backend.DeleteAsync("p1", "k", CancellationToken.None);
        deleted.Should().BeTrue();

        File.Exists(payloadPath).Should().BeFalse();
        File.Exists(sidecarPath).Should().BeFalse();
    }

    [Fact]
    public async Task Write_rejects_payload_over_cap_via_size_hint()
    {
        var capReader = BackendCapReader.CreateForTests(new Dictionary<string, long> { ["fs"] = 16 });
        var configReader = new FilesystemBackendConfigReader(_root);
        var smallBackend = new FilesystemObjectStorageBackend(
            configReader, _encryptor, capReader, NullLogger<FilesystemObjectStorageBackend>.Instance);

        await using var src = new MemoryStream(new byte[8]);
        var action = async () => await smallBackend.WriteAsync("p1", "k", src, size: 17, sensitive: false, CancellationToken.None);
        await action.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Write_rejects_streamed_payload_over_cap_during_copy_loop()
    {
        var capReader = BackendCapReader.CreateForTests(new Dictionary<string, long> { ["fs"] = 4 });
        var configReader = new FilesystemBackendConfigReader(_root);
        var smallBackend = new FilesystemObjectStorageBackend(
            configReader, _encryptor, capReader, NullLogger<FilesystemObjectStorageBackend>.Instance);

        await using var src = new MemoryStream(new byte[8]);
        var action = async () => await smallBackend.WriteAsync("p1", "k", src, size: null, sensitive: false, CancellationToken.None);
        await action.Should().ThrowAsync<ArgumentOutOfRangeException>();

        var dir = Path.GetDirectoryName(smallBackend.BuildPaths("p1", "k").PayloadPath);
        if (dir is not null && Directory.Exists(dir))
        {
            var residuals = Directory.EnumerateFiles(dir, "*.tmp.*").ToList();
            residuals.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Overwrite_preserves_created_utc_advances_updated_utc()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var backend = new FilesystemObjectStorageBackend(
            new FilesystemBackendConfigReader(_root), _encryptor, BackendCapReader.CreateForTests(),
            NullLogger<FilesystemObjectStorageBackend>.Instance, time);
        await WriteAsync(backend, "p1", "k", "first");
        var meta1 = await backend.GetMetadataAsync("p1", "k", CancellationToken.None);
        meta1.Should().NotBeNull();

        time.Advance(TimeSpan.FromSeconds(5));

        await WriteAsync(backend, "p1", "k", "second");
        var meta2 = await backend.GetMetadataAsync("p1", "k", CancellationToken.None);
        meta2.Should().NotBeNull();

        meta2!.CreatedUtc.Should().Be(meta1!.CreatedUtc);
        meta2.UpdatedUtc.Should().BeAfter(meta1.UpdatedUtc);
        meta2.SizeBytes.Should().Be(6);
    }

    [Fact]
    public async Task GetMetadata_returns_null_when_missing()
    {
        var meta = await _backend.GetMetadataAsync("p1", "nope", CancellationToken.None);
        meta.Should().BeNull();
    }

    [Fact]
    public async Task OpenRead_returns_null_when_missing()
    {
        var read = await _backend.OpenReadAsync("p1", "nope", CancellationToken.None);
        read.Should().BeNull();
    }

    [Fact]
    public void HashKey_is_lowercase_hex_sha256()
    {
        FilesystemObjectStorageBackend.HashKey("hello")
            .Should().Be("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824");
    }

    [Fact]
    public async Task Layout_uses_two_char_shard()
    {
        await WriteAsync("p1", "shard-check", "v", false);

        var (payloadPath, _) = _backend.BuildPaths("p1", "shard-check");
        var hash = FilesystemObjectStorageBackend.HashKey("shard-check");
        var expectedPath = Path.Combine(_root, "p1", hash[..2], hash);
        payloadPath.Should().Be(expectedPath);
        File.Exists(payloadPath).Should().BeTrue();
    }

    [Fact]
    public async Task Write_cleans_up_temp_files_after_successful_write()
    {
        await WriteAsync("p1", "k", "v", false);
        var dir = Path.GetDirectoryName(_backend.BuildPaths("p1", "k").PayloadPath)!;
        var residuals = Directory.EnumerateFiles(dir, "*.tmp.*").ToList();
        residuals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sidecar_that_cannot_be_opened_fails_the_read_instead_of_reporting_the_object_absent()
    {
        await WriteAsync("p1", "k", "v", false);
        var (_, sidecarPath) = _backend.BuildPaths("p1", "k");
        File.Delete(sidecarPath);
        Directory.CreateDirectory(sidecarPath);

        var metadata = () => _backend.GetMetadataAsync("p1", "k", CancellationToken.None);
        var read = () => _backend.OpenReadAsync("p1", "k", CancellationToken.None);

        (await metadata.Should().ThrowAsync<Exception>()).Which.Should().Match(e => e is IOException || e is UnauthorizedAccessException);
        (await read.Should().ThrowAsync<Exception>()).Which.Should().Match(e => e is IOException || e is UnauthorizedAccessException);
    }

    [Fact]
    public async Task A_corrupt_sidecar_fails_enumeration_so_a_migration_cannot_skip_the_object()
    {
        await WriteAsync("p1", "good", "v", false);
        await WriteAsync("p1", "corrupt", "v", false);
        await File.WriteAllTextAsync(_backend.BuildPaths("p1", "corrupt").SidecarPath, "{\"key\":");

        var enumerate = async () =>
        {
            await foreach (var _ in _backend.EnumerateAsync(ct: CancellationToken.None))
            {
            }
        };

        await enumerate.Should().ThrowAsync<InvalidDataException>();
        await ((Func<Task>)(() => _backend.OpenReadAsync("p1", "corrupt", CancellationToken.None))).Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Writing_over_a_corrupt_sidecar_repairs_the_object()
    {
        await WriteAsync("p1", "k", "old", false);
        await File.WriteAllTextAsync(_backend.BuildPaths("p1", "k").SidecarPath, "not json");

        await WriteAsync("p1", "k", "new", false);

        await using var read = await _backend.OpenReadAsync("p1", "k", CancellationToken.None);
        using var reader = new StreamReader(read!);
        (await reader.ReadToEndAsync()).Should().Be("new");
    }

    [Fact]
    public async Task A_sidecar_whose_payload_is_gone_reads_as_absent()
    {
        await WriteAsync("p1", "k", "v", false);
        File.Delete(_backend.BuildPaths("p1", "k").PayloadPath);

        (await _backend.OpenReadAsync("p1", "k", CancellationToken.None)).Should().BeNull();
    }

    private Task WriteAsync(string ns, string key, string payload, bool sensitive) => WriteAsync(_backend, ns, key, payload, sensitive);

    private static async Task WriteAsync(FilesystemObjectStorageBackend backend, string ns, string key, string payload, bool sensitive = false)
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        await using var src = new MemoryStream(bytes, writable: false);
        await backend.WriteAsync(ns, key, src, bytes.Length, sensitive, CancellationToken.None);
    }
}
