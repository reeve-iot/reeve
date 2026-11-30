using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginAssemblyShaHasherTests
{
    [Fact]
    public async Task ComputeAsync_returns_lowercase_hex_with_no_separator_or_prefix()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });

            var sha = await PluginAssemblyShaHasher.ComputeAsync(path, CancellationToken.None);

            sha.Should().MatchRegex("^[0-9a-f]{64}$",
                "output must be 64 lower-case hex chars, no separators, no prefix");
            sha.Should().NotStartWith("0x", "no prefix");
            sha.Should().NotContain("-", "no separator");
            sha.Should().NotContain(":", "no separator");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ComputeAsync_matches_dotnet_reference_SHA256_for_known_input()
    {
        var content = Encoding.UTF8.GetBytes("known fixture content");
        var expected = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, content);

            var actual = await PluginAssemblyShaHasher.ComputeAsync(path, CancellationToken.None);

            actual.Should().Be(expected,
                "helper must produce the canonical SHA-256 digest as .NET's SHA256.HashData");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ComputeAsync_returns_known_SHA_of_empty_bytes_for_empty_file()
    {
        const string sha256OfEmpty = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, Array.Empty<byte>());

            var sha = await PluginAssemblyShaHasher.ComputeAsync(path, CancellationToken.None);

            sha.Should().Be(sha256OfEmpty, "empty file must hash to the canonical SHA-256 of empty bytes");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task TryComputeAsync_returns_null_when_file_is_missing()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"probe-missing-{Guid.NewGuid():N}.dll");
        File.Exists(missing).Should().BeFalse("precondition: fixture file does not exist");

        var sha = await PluginAssemblyShaHasher.TryComputeAsync(missing, CancellationToken.None);

        sha.Should().BeNull("TryComputeAsync swallows I/O failures and returns null");
    }

    [Fact]
    public async Task ComputeAsync_throws_when_file_is_missing()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"probe-missing-{Guid.NewGuid():N}.dll");
        File.Exists(missing).Should().BeFalse("precondition: fixture file does not exist");

        var act = async () => await PluginAssemblyShaHasher.ComputeAsync(missing, CancellationToken.None);

        await act.Should().ThrowAsync<IOException>(
            "ComputeAsync must surface I/O failures (this is the load-time variant that callers want to log/abort on)");
    }

    [Fact]
    public async Task ComputeAsync_honours_cancellation_when_token_is_already_cancelled()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, new byte[1024 * 1024]);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var act = async () => await PluginAssemblyShaHasher.ComputeAsync(path, cts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>(
                "ComputeAsync must propagate a pre-cancelled token");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task TryComputeAsync_returns_null_when_token_is_already_cancelled()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, new byte[1024 * 1024]);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var sha = await PluginAssemblyShaHasher.TryComputeAsync(path, cts.Token);

            sha.Should().BeNull("TryComputeAsync swallows OperationCanceledException same as any other failure");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ComputeAsync_opens_with_FileShare_Read_so_a_second_reader_can_open_concurrently()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("share-read-fixture"));

            using var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

            var sha = await PluginAssemblyShaHasher.ComputeAsync(path, CancellationToken.None);

            sha.Should().MatchRegex("^[0-9a-f]{64}$",
                "helper must open the file with FileShare.Read (does not block other readers)");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Helper_and_PluginAssemblyWatcher_wrapper_produce_byte_identical_hex_T_61()
    {
        var content = new byte[4096];
        Random.Shared.NextBytes(content);
        var expected = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, content);

            var viaHelper = await PluginAssemblyShaHasher.ComputeAsync(path, CancellationToken.None);
            var viaHelperTry = await PluginAssemblyShaHasher.TryComputeAsync(path, CancellationToken.None);
            var viaWatcher = await PluginAssemblyWatcher.ComputeSha256Async(path, CancellationToken.None);

            viaHelper.Should().Be(expected, "helper ComputeAsync must match the .NET reference SHA-256");
            viaHelperTry.Should().Be(expected, "helper TryComputeAsync must match the .NET reference SHA-256");
            viaWatcher.Should().Be(expected, "watcher's ComputeSha256Async wrapper must match the reference SHA-256");
            viaHelper.Should().Be(viaWatcher, "helper and watcher entry points must be byte-equal (no format divergence)");
        }
        finally
        {
            File.Delete(path);
        }
    }
}
