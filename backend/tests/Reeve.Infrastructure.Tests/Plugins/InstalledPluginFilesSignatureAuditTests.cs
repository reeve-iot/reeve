using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Tests.Shared;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledPluginFilesSignatureAuditTests : IDisposable
{
    private const string DllName = "acme.dll";

    private const string Framework = "net11.0";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "reeve-sigaudit-" + Guid.NewGuid().ToString("N"));
    private readonly IAuditWriter _auditWriter = Substitute.For<IAuditWriter>();
    private readonly IServiceScopeFactory _scopes = Substitute.For<IServiceScopeFactory>();
    private readonly MlDsaTestKey _key = new();

    public void Dispose()
    {
        _key.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private string DllPath => Path.Combine(_dir, DllName);

    private InstalledPluginFiles Loader()
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(IAuditWriter)).Returns(_auditWriter);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        _scopes.CreateScope().Returns(scope);

        return new InstalledPluginFiles(
            NullLogger<InstalledPluginFiles>.Instance, _scopes,
            Options.Create(new PluginsOptions()),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(_scopes));
    }

    private Dictionary<string, InstalledPluginFiles.DllSigningInfo> SignedDll(SignatureStatus stored)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(DllPath, "dll-content");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(DllPath))).ToLowerInvariant();
        var manifest = $$"""{"pluginTypeId":"acme","version":"1.0.0","dllAssetName":"{{Path.GetFileName(DllPath)}}","builds":[{"targetFramework":"{{Framework}}","sha256":"{{hash}}","minSdkVersion":"1.0.0"}]}""";
        var signature = _key.SignBuild(manifest, Framework, _dir, Path.GetFileName(DllPath));
        var publicKey = _key.PublicKeyBase64;

        return new Dictionary<string, InstalledPluginFiles.DllSigningInfo>
        {
            [Path.GetFullPath(DllPath)] = new(Guid.NewGuid(), stored, signature, "acme", [new SigningKeyCandidate(publicKey, "acme")])
            {
                ManifestJson = manifest,
                TargetFramework = Framework,
            },
        };
    }

    private bool Verify(Dictionary<string, InstalledPluginFiles.DllSigningInfo> info) =>
        Loader().VerifyAssemblySignature(DllPath, info, installedOwnerTypeId: null, out _);

    private static bool IsRow(AuditEntry entry, string action) => entry.Action == action;

    [Fact]
    public async Task A_load_that_finds_a_new_verified_status_writes_a_row()
    {
        Verify(SignedDll(SignatureStatus.Unsigned)).Should().BeTrue();

        await WaitUntilAsync(() => _auditWriter.ReceivedCalls().Count() == 1);
        await _auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => IsRow(e, "plugin.signature.verified")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_load_that_finds_a_verified_plugin_has_been_altered_writes_a_row_without_RequireSignature()
    {
        var info = SignedDll(SignatureStatus.Verified);
        File.WriteAllText(DllPath, "replaced-after-install");

        Verify(info).Should().BeTrue();

        await WaitUntilAsync(() => _auditWriter.ReceivedCalls().Count() == 1);
        await _auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => IsRow(e, "plugin.signature.rejected")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_dll_without_a_manifest_on_disk_is_keyed_and_verified_by_its_file_name()
    {
        var byPath = SignedDll(SignatureStatus.Verified);
        var key = InstalledPluginFiles.SigningKeyOf(
            manifestOnDisk: false, new Reeve.Application.Versioning.PluginEntry.Resolved(Path.Combine(_dir, "ACME.dll")));
        key.Should().Be(DllName, "an installed type with no manifest on disk is found by the entry's lower-cased file name");
        var info = new Dictionary<string, InstalledPluginFiles.DllSigningInfo>(StringComparer.OrdinalIgnoreCase)
        {
            [key] = byPath[Path.GetFullPath(DllPath)],
        };
        File.WriteAllText(DllPath, "replaced-after-install");

        Verify(info).Should().BeTrue();

        await WaitUntilAsync(() => _auditWriter.ReceivedCalls().Count() == 1);
        await _auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => IsRow(e, "plugin.signature.rejected")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void An_entry_beside_its_manifest_is_keyed_by_its_full_path()
    {
        InstalledPluginFiles.SigningKeyOf(manifestOnDisk: true, new Reeve.Application.Versioning.PluginEntry.Resolved(DllPath))
            .Should().Be(Path.GetFullPath(DllPath));
    }

    [Fact]
    public void A_load_that_confirms_the_stored_status_writes_no_row_and_opens_no_scope()
    {
        Verify(SignedDll(SignatureStatus.Verified)).Should().BeTrue();

        _scopes.DidNotReceive().CreateScope();
        _auditWriter.ReceivedCalls().Should().BeEmpty();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        await Spin.UntilAsync(condition);
    }
}
