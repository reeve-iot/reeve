using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledPluginFilesSigningSourceTests : IDisposable
{
    private const string Framework = "net11.0";
    private static readonly TrustedKeysConfig NoTrust = TrustedKeysConfig.Empty;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "reeve-sigsource-" + Guid.NewGuid().ToString("N"));
    private readonly MlDsaTestKey _key = new();

    public void Dispose()
    {
        _key.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private string PublicKey => _key.PublicKeyBase64;

    private string Dll()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "Reeve.Plugins.Acme.dll");
        File.WriteAllText(path, "dll-content");
        return path;
    }

    private (string Manifest, PluginEntry.Resolved Entry) Signed(string dll)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(dll))).ToLowerInvariant();
        var unsigned = $$"""{"pluginTypeId":"acme","version":"1.0.0","dllAssetName":"Reeve.Plugins.Acme.dll","builds":[{"targetFramework":"{{Framework}}","sha256":"{{hash}}","minSdkVersion":"1.0.0"}]}""";
        var root = JsonNode.Parse(unsigned)!.AsObject();
        root["builds"]![0]!["signature"] = _key.SignBuild(unsigned, Framework, Path.GetDirectoryName(dll)!, Path.GetFileName(dll));
        var manifest = root.ToJsonString();
        var entry = new PluginEntry.Resolved(dll) { Build = Reeve.PluginPackaging.PluginBuildsReader.Read(manifest).Builds.Single() };
        return (manifest, entry);
    }

    private static string Flat(string signature) =>
        $$"""{"pluginTypeId":"acme","version":"1.0.0","dllAssetName":"Reeve.Plugins.Acme.dll","signature":"{{signature}}"}""";

    private static PluginInstallation Installed(string? manifest, string? verifyingKey)
    {
        var installation = new PluginInstallation(Guid.NewGuid(), "acme", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        installation.SetSignature(verifyingKey is null ? SignatureStatus.Unsigned : SignatureStatus.Verified, verifyingKey);
        installation.SetArtifactSnapshot(new string('a', 64), manifest);
        return installation;
    }

    private static PluginRepository Repository(string? pinnedKey)
    {
        var repository = new PluginRepository(
            Guid.NewGuid(), "acme", "Acme", null, true, PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        repository.SetSigningKey(pinnedKey, null);
        return repository;
    }

    private static InstalledPluginFiles Loader() => new(
        NullLogger<InstalledPluginFiles>.Instance, Substitute.For<IServiceScopeFactory>(),
        Options.Create(new PluginsOptions { RequireSignature = true }),
        HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<IServiceScopeFactory>()));

    private static Dictionary<string, InstalledPluginFiles.DllSigningInfo> Map(string dll, InstalledPluginFiles.DllSigningInfo? info) =>
        info is null ? [] : new() { [Path.GetFullPath(dll)] = info };

    private static PluginEntry.Resolved Entry(string dll) => new(dll);

    private sealed class WarningLog : ILogger<InstalledPluginFiles>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    [Fact]
    public void A_managed_source_read_before_its_lists_started_is_logged_and_yields_no_signing_information()
    {
        using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ReeveDbContext)).Returns(db);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(scope);
        var source = Substitute.For<ITrustedKeysSource>();
        source.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<TrustedKeysConfig>(new TrustedKeysNotReadException()));
        var log = new WarningLog();
        var loader = new InstalledPluginFiles(
            log, scopes, Options.Create(new PluginsOptions { RequireSignature = true }), HostRuntimeVersion.Current, trustedKeysSource: source);

        loader.LoadSigningInfo(_dir).Should().BeEmpty();

        log.Warnings.Should().ContainSingle().Which.Should().Contain("RequireSignature");
    }

    [Fact]
    public void With_the_repository_removed_the_plugin_still_loads_under_RequireSignature_on_the_key_that_verified_it()
    {
        var dll = Dll();
        var (manifest, entry) = Signed(dll);
        var installation = Installed(manifest, PublicKey);

        var info = InstalledPluginFiles.SigningInfoOf(installation, installation.ArtifactManifestJson, null, NoTrust, entry);

        Loader().VerifyAssemblySignature(dll, Map(dll, info), "acme", out var rejected).Should().BeTrue();
        rejected.Should().BeNull();
        info!.StoredStatus.Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public void With_the_repository_removed_a_dll_changed_since_install_is_still_refused()
    {
        var dll = Dll();
        var (manifest, entry) = Signed(dll);
        var installation = Installed(manifest, PublicKey);
        File.WriteAllText(dll, "replaced-after-install");

        var info = InstalledPluginFiles.SigningInfoOf(installation, installation.ArtifactManifestJson, null, NoTrust, entry);

        Loader().VerifyAssemblySignature(dll, Map(dll, info), "acme", out var rejected).Should().BeFalse();
        rejected.Should().NotBe(PluginSignatureVerifier.SigningInfoMissing);
    }

    [Fact]
    public void With_the_repository_removed_a_key_the_operator_has_since_revoked_no_longer_verifies()
    {
        var dll = Dll();
        var (manifest, entry) = Signed(dll);
        var installation = Installed(manifest, PublicKey);

        var info = InstalledPluginFiles.SigningInfoOf(
            installation, installation.ArtifactManifestJson, null, new TrustedKeysConfig([], [PublicKey]), entry);

        Loader().VerifyAssemblySignature(dll, Map(dll, info), "acme", out _).Should().BeFalse();
    }

    [Fact]
    public void A_repository_that_still_exists_decides_the_keys_and_the_stored_key_is_not_added_beside_its_pin()
    {
        var dll = Dll();
        var (manifest, entry) = Signed(dll);
        var installation = Installed(manifest, PublicKey);
        using var other = new MlDsaTestKey();
        var otherKey = other.PublicKeyBase64;

        var info = InstalledPluginFiles.SigningInfoOf(
            installation, installation.ArtifactManifestJson, Repository(otherKey), NoTrust, entry);

        info!.Candidates.Select(c => c.PublicKeyMlDsa65).Should().Equal(otherKey);
    }

    [Fact]
    public void The_signature_judged_is_the_one_stored_at_install_and_a_record_with_no_manifest_has_nothing_to_verify_against()
    {
        var dll = Dll();
        var installation = Installed(null, PublicKey);

        InstalledPluginFiles.SigningInfoOf(installation, installation.ArtifactManifestJson, null, NoTrust, Entry(dll))
            .Should().BeNull();
        InstalledPluginFiles.SigningInfoOf(installation, Flat("from-the-fallback-release"), null, NoTrust, Entry(dll))!
            .ManifestSignature.Should().Be("from-the-fallback-release");
    }
}
