using System.Formats.Tar;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Plugins;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginPackaging;
using Reeve.Plugins.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginEntrySignatureRevalidationTests : IAsyncLifetime
{
    private const string Dll = "Plugin.dll";
    private static readonly int RuntimeMajor = HostRuntimeVersion.Current.Major;

    private readonly TestPluginArtifactStore store = new();
    private readonly MLDsa key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
    private readonly PluginRepository repository;
    private readonly ServiceProvider services;
    private readonly PluginBuilds builds;
    private ReeveDbContext db = null!;

    public PluginEntrySignatureRevalidationTests()
    {
        var repositoryId = Guid.NewGuid();
        repository = new PluginRepository(repositoryId, $"registry.example/revalidate-{repositoryId:N}",
            "Revalidate", null, true, PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        repository.SetSigningKey(Convert.ToBase64String(key.ExportMLDsaPublicKey()), null);
        services = new ServiceCollection()
            .AddScoped<IPluginArtifactStore>(_ => store)
            .AddScoped<IRecordedRelease, NoRelease>()
            .BuildServiceProvider();
        builds = new PluginBuilds(
            services.GetRequiredService<IServiceScopeFactory>(),
            new PluginAssemblyHashes(NullLogger<PluginAssemblyHashes>.Instance),
            new PluginFileLists(NullLogger<PluginFileLists>.Instance, new PluginFileHashCache()),
            Options.Create(new PluginsOptions()),
            TimeProvider.System,
            NullLogger<PluginBuilds>.Instance);
    }

    public async ValueTask InitializeAsync()
    {
        db = await TestDbContextFactory.CreateAsync();
        db.PluginRepositories.Add(repository);
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await db.DisposeAsync();
        builds.Dispose();
        await services.DisposeAsync();
        key.Dispose();
    }

    [Fact]
    public async Task Every_installed_build_that_opens_is_judged_against_the_keys_and_the_others_keep_their_status()
    {
        await InstallAsync("intact", RuntimeMajor);
        await InstallAsync("enlarged", RuntimeMajor, addedAfterSigning: "net" + RuntimeMajor + ".0/Extra.dll");
        await InstallAsync("future", RuntimeMajor + 1);
        await store.DeleteAsync(await InstallAsync("lost", RuntimeMajor));
        await InstallFlatAsync("flat");

        var revalidated = await RevalidateAsync();

        revalidated.Should().Be(new RevalidatedSignatures(Changed: 3, Unopened: 1));
        db.ChangeTracker.Clear();
        (await db.PluginInstallations.AsNoTracking().ToDictionaryAsync(row => row.PluginTypeId, row => row.SignatureStatus))
            .Should().BeEquivalentTo(new Dictionary<string, SignatureStatus>
            {
                ["intact"] = SignatureStatus.Verified,
                ["enlarged"] = SignatureStatus.VerificationFailed,
                ["future"] = SignatureStatus.Unknown,
                ["lost"] = SignatureStatus.Unknown,
                ["flat"] = SignatureStatus.Unsigned,
            });
        (await RevalidateAsync()).Changed.Should().Be(0);
    }

    private Task<RevalidatedSignatures> RevalidateAsync() =>
        new InstalledSignatureRevalidation(db, builds, HostRuntimeVersion.Current, NullLogger<InstalledSignatureRevalidation>.Instance)
            .RevalidateAsync(TrustedKeysConfig.Empty, CancellationToken.None);

    private async Task<string> InstallAsync(string typeId, int major, string? addedAfterSigning = null)
    {
        var framework = $"net{major}.0";
        var assembly = ManagedAssembly(typeId, major);
        var unsigned = $$"""{"pluginTypeId":"{{typeId}}","version":"1.0.0","displayName":"{{typeId}}","dllAssetName":"{{Dll}}","builds":[{"targetFramework":"{{framework}}","sha256":"{{Sha256(assembly)}}","minSdkVersion":"1.4.0"}]}""";
        var manifest = JsonNode.Parse(unsigned)!.AsObject();
        manifest["builds"]![0]!["signature"] = Sign(unsigned, framework, assembly);
        List<(string, byte[])> files = [($"{framework}/{Dll}", assembly)];
        if (addedAfterSigning is not null)
        {
            files.Add((addedAfterSigning, ManagedAssembly("Added", major)));
        }

        return await RecordAsync(typeId, manifest.ToJsonString(), Tar(files));
    }

    private Task<string> InstallFlatAsync(string typeId)
    {
        var assembly = ManagedAssembly(typeId, RuntimeMajor);
        return RecordAsync(
            typeId,
            $$"""{"pluginTypeId":"{{typeId}}","version":"1.0.0","displayName":"{{typeId}}","sha256":"{{Sha256(assembly)}}","minSdkVersion":"1.4.0","dllAssetName":"{{Dll}}"}""",
            assembly);
    }

    private async Task<string> RecordAsync(string typeId, string manifest, byte[] artifact)
    {
        await store.PutAsync(Sha256(artifact), artifact);
        var installation = new PluginInstallation(repository.Id, typeId, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        installation.SetArtifactSnapshot(Sha256(artifact), manifest);
        db.PluginInstallations.Add(installation);
        await db.SaveChangesAsync();
        return Sha256(artifact);
    }

    private string Sign(string manifest, string framework, byte[] assembly)
    {
        var directory = Directory.CreateTempSubdirectory("reeve-signed-build-");
        try
        {
            File.WriteAllBytes(Path.Combine(directory.FullName, Dll), assembly);
            return Convert.ToBase64String(key.SignData(PluginBuildDigest.Payload(
                PluginBuildDigest.Compute(directory.FullName, Dll).Digest, PluginManifestDigest.Compute(manifest, framework))));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static byte[] Tar(IEnumerable<(string Path, byte[] Content)> files)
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

    private static byte[] ManagedAssembly(string name, int major)
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        builder.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(TargetFrameworkAttribute).GetConstructor([typeof(string)])!, [$".NETCoreApp,Version=v{major}.0"]));
        builder.DefineDynamicModule("main");
        using var stream = new MemoryStream();
        builder.Save(stream);
        return stream.ToArray();
    }

    private sealed class NoRelease : IRecordedRelease
    {
        public Task<byte[]> DownloadAsync(PluginBuildRef.Artifact artifact, CancellationToken cancellationToken) =>
            Task.FromException<byte[]>(new PluginInstallFailedException("release_not_found", "The release is gone."));
    }
}
