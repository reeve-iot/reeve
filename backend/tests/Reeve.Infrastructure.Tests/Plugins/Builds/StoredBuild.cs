using System.Formats.Tar;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Plugins.Testing;

namespace Reeve.Infrastructure.Tests.Plugins;

internal sealed class StoredBuild : IAsyncDisposable
{
    public const string TypeId = "acme.stored";
    public const string Entry = "Acme.dll";
    public const string Dependency = "lib/Dep.dll";

    private readonly ServiceProvider services;

    public StoredBuild(long maxAssetSizeBytes = 1024 * 1024, params (string Path, byte[] Content)[] files)
    {
        (string Path, byte[] Content)[] packed = files.Length > 0 ? files : [(Entry, EntryBytes), (Dependency, "dependency"u8.ToArray())];
        Layer = Tar(packed);
        Artifact = new PluginBuildRef.Artifact(TypeId, Sha256(Layer), Guid.NewGuid(), "1.2.0", Entry, Sha256(EntryBytes));
        Store.PutAsync(Artifact.ArtifactSha256, Layer);
        services = new ServiceCollection()
            .AddScoped<IPluginArtifactStore>(_ => Store)
            .AddScoped<IRecordedRelease>(_ => Release)
            .BuildServiceProvider();
        Lists = new PluginFileLists(NullLogger<PluginFileLists>.Instance, new PluginFileHashCache());
        Builds = new PluginBuilds(
            services.GetRequiredService<IServiceScopeFactory>(),
            new PluginAssemblyHashes(NullLogger<PluginAssemblyHashes>.Instance),
            Lists,
            Options.Create(new PluginsOptions { MaxAssetSizeBytes = maxAssetSizeBytes }),
            Time,
            NullLogger<PluginBuilds>.Instance);
    }

    public byte[] EntryBytes { get; } = "the entry assembly"u8.ToArray();

    public byte[] Layer { get; }

    public PluginBuildRef.Artifact Artifact { get; }

    public CountingStore Store { get; } = new();

    public ScriptedRelease Release { get; } = new();

    public FakeTimeProvider Time { get; } = new();

    public PluginFileLists Lists { get; }

    public PluginBuilds Builds { get; }

    public static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    public static byte[] Tar(params (string Path, byte[] Content)[] files)
    {
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path) { DataStream = new MemoryStream(content, writable: false) });
            }
        }

        return output.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        Builds.Dispose();
        await services.DisposeAsync();
    }
}

internal sealed class CountingStore : IPluginArtifactStore
{
    private readonly TestPluginArtifactStore inner = new();
    private int reads;

    public int Reads => Volatile.Read(ref reads);

    public Task Hold { get; set; } = Task.CompletedTask;

    public byte[]? Corrupted { get; set; }

    public byte[]? WrittenBeforeFailing { get; set; }

    public Exception? CopyFailure { get; set; }

    public int Puts { get; private set; }

    public long MaxArtifactBytes => inner.MaxArtifactBytes;

    public Task PutAsync(string digest, byte[] content, CancellationToken cancellationToken = default)
    {
        Puts++;
        return inner.PutAsync(digest, content, cancellationToken);
    }

    public async Task<bool> CopyToAsync(string digest, Stream destination, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref reads);
        await Hold.WaitAsync(cancellationToken);
        if (CopyFailure is { } failure)
        {
            throw failure;
        }

        if (WrittenBeforeFailing is { } partial)
        {
            await destination.WriteAsync(partial, cancellationToken);
            throw new IOException("The connection to the store broke.");
        }

        if (Corrupted is { } corrupted)
        {
            await destination.WriteAsync(corrupted, cancellationToken);
            return true;
        }

        return await inner.CopyToAsync(digest, destination, cancellationToken);
    }

    public Task<DateTimeOffset?> GetLastWrittenUtcAsync(string digest, CancellationToken cancellationToken = default) =>
        inner.GetLastWrittenUtcAsync(digest, cancellationToken);

    public Task<bool> DeleteAsync(string digest, CancellationToken cancellationToken = default) => inner.DeleteAsync(digest, cancellationToken);
}

internal sealed class ScriptedRelease : IRecordedRelease
{
    public byte[]? Content { get; set; }

    public int Downloads { get; private set; }

    public Task<byte[]> DownloadAsync(PluginBuildRef.Artifact artifact, CancellationToken cancellationToken)
    {
        Downloads++;
        return Content is { } content
            ? Task.FromResult(content)
            : Task.FromException<byte[]>(new PluginInstallFailedException("release_not_found", "The release is gone."));
    }
}
