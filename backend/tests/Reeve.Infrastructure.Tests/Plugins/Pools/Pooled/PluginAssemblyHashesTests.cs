using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PluginAssemblyHashesTests : IDisposable
{
    private static readonly DateTime FirstWrite = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private readonly string directory = Path.Combine(Path.GetTempPath(), "assembly-hashes-" + Guid.NewGuid().ToString("N"));
    private int computations;

    public PluginAssemblyHashesTests() => Directory.CreateDirectory(directory);

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public async Task An_unchanged_file_is_hashed_once()
    {
        var path = Write("plugin.dll", [1, 2, 3, 4], FirstWrite);
        var hashes = Counting();

        var first = await hashes.OfAsync(path, CancellationToken.None);
        var second = await hashes.OfAsync(path, CancellationToken.None);

        computations.Should().Be(1);
        first.Should().Be(Convert.ToHexString(SHA256.HashData([1, 2, 3, 4])).ToLowerInvariant());
        second.Should().Be(first);
    }

    [Fact]
    public async Task A_rewritten_file_gets_a_new_hash()
    {
        var path = Write("plugin.dll", [1, 2, 3, 4], FirstWrite);
        var hashes = Counting();
        var before = await hashes.OfAsync(path, CancellationToken.None);

        Write("plugin.dll", [4, 3, 2, 1], FirstWrite.AddSeconds(1));
        var after = await hashes.OfAsync(path, CancellationToken.None);

        computations.Should().Be(2);
        after.Should().NotBe(before);
        after.Should().Be(Convert.ToHexString(SHA256.HashData([4, 3, 2, 1])).ToLowerInvariant());
    }

    [Fact]
    public async Task A_file_of_another_length_gets_a_new_hash_whatever_its_write_time()
    {
        var path = Write("plugin.dll", [1, 2, 3, 4], FirstWrite);
        var hashes = Counting();
        var before = await hashes.OfAsync(path, CancellationToken.None);

        Write("plugin.dll", [1, 2, 3, 4, 5], FirstWrite);
        var after = await hashes.OfAsync(path, CancellationToken.None);

        after.Should().NotBe(before);
        computations.Should().Be(2);
    }

    [Fact]
    public async Task An_unreadable_file_names_the_file_and_no_directory()
    {
        var hashes = Counting();
        var missing = Path.Combine(directory, "missing.dll");

        var act = () => hashes.OfAsync(missing, CancellationToken.None).AsTask();

        var refused = (await act.Should().ThrowAsync<PooledPluginCallException>()).Which;
        refused.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        refused.Message.Should().Be("The assembly 'missing.dll' of the plugin cannot be read.");
        refused.Message.Should().NotContain(directory);
        computations.Should().Be(0);
    }

    private PluginAssemblyHashes Counting() =>
        new(
            NullLogger<PluginAssemblyHashes>.Instance,
            (path, cancellationToken) =>
            {
                computations++;
                return PluginAssemblyShaHasher.ComputeAsync(path, cancellationToken);
            });

    private string Write(string name, byte[] content, DateTime written)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, content);
        File.SetLastWriteTimeUtc(path, written);
        return path;
    }
}
