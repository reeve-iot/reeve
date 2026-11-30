using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSec.Cryptography;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmRegistrarSignatureTests : IDisposable
{
    private const string TypeId = "wasm-signed";
    private static readonly SignatureAlgorithm Ed25519 = SignatureAlgorithm.Ed25519;
    private readonly Key _key = Key.Create(Ed25519, new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "WasmRegistrarSignatureTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _key.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string PublicKey => Convert.ToBase64String(_key.PublicKey.Export(KeyBlobFormat.RawPublicKey));

    private InstalledPluginManifest SignedInstall(bool embedPublicKey)
    {
        Directory.CreateDirectory(_dir);
        var module = Path.Combine(_dir, "signed.wasm");
        File.WriteAllBytes(module, [0x00, 0x61, 0x73, 0x6D, 0x01]);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(module))).ToLowerInvariant();
        var signature = Convert.ToBase64String(Ed25519.Sign(_key, Encoding.UTF8.GetBytes(hash)));
        var publicKey = embedPublicKey ? $",\"publicKey\": \"{PublicKey}\"" : "";
        File.WriteAllText(Path.Combine(_dir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{TypeId}}",
              "version": "1.0.0",
              "displayName": "Wasm",
              "loader": "wasm",
              "moduleAssetName": "signed.wasm",
              "abiVersion": "1.0.0",
              "permissions": [],
              "sha256": "{{hash}}",
              "signature": "{{signature}}"{{publicKey}}
            }
            """);
        return InstalledPluginManifest.TryRead(_dir)!;
    }

    private static PluginInstallation Installation(string? verifyingKey)
    {
        var installation = new PluginInstallation(Guid.NewGuid(), TypeId, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        installation.SetSignature(verifyingKey is null ? SignatureStatus.Unsigned : SignatureStatus.Verified, verifyingKey);
        return installation;
    }

    private static WasmRegistrar Registrar(IWasmRuntime runtime, PluginRegistry registry, PluginInstallation? installation, TrustedKeysConfig trusted)
    {
        var records = Substitute.For<IPluginInstallationRecords>();
        records.ReadAllAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<PluginInstallation>>(installation is null ? [] : [installation]));
        var trustedKeys = Substitute.For<ITrustedKeysSource>();
        trustedKeys.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(trusted));
        var services = new ServiceCollection()
            .AddSingleton(records)
            .AddSingleton(trustedKeys)
            .BuildServiceProvider();

        return new WasmRegistrar(
            runtime,
            registry,
            new WorkflowBlockRegistry(Array.Empty<IWorkflowBlockFactory>(), Array.Empty<IWorkflowBlockRegistration>()),
            new TriggerPluginRegistry(Array.Empty<ITriggerPluginFactory>(), Array.Empty<ITriggerPluginRegistration>()),
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLoggerFactory.Instance,
            Microsoft.Extensions.Options.Options.Create(new PluginsOptions { RequireSignatureWasm = true }),
            NullLogger<WasmRegistrar>.Instance,
            new Reeve.Tests.Shared.Fakes.FakeTargetableTypes(), TestTypeRegistry.Create(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
    }

    private static PluginRegistry EmptyRegistry() =>
        new(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
            new DiscoveryMatcherIndex(new List<DiscoveryMatcher>()),
            timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private static IWasmRuntime Runtime()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink)));
        return runtime;
    }

    [Fact]
    public async Task A_module_signed_by_a_key_the_operator_trusts_registers()
    {
        var manifest = SignedInstall(embedPublicKey: false);
        var registry = EmptyRegistry();
        var registrar = Registrar(Runtime(), registry, Installation(null), new TrustedKeysConfig([new TrustedKeyEntry(PublicKey, null, null)], []));

        var outcome = await registrar.RegisterOrReplaceAsync(manifest, "1.0.0", CancellationToken.None);

        outcome.Registered.Should().BeTrue(outcome.DeclineReason);
    }

    [Fact]
    public async Task A_public_key_the_manifest_names_for_itself_is_not_a_key_the_operator_trusts()
    {
        var manifest = SignedInstall(embedPublicKey: true);
        var registry = EmptyRegistry();
        var registrar = Registrar(Runtime(), registry, Installation(null), TrustedKeysConfig.Empty);

        var outcome = await registrar.RegisterOrReplaceAsync(manifest, "1.0.0", CancellationToken.None);

        outcome.Registered.Should().BeFalse("the module vouching for itself is no signature check at all");
        outcome.DeclineReason.Should().StartWith("signature_");
        registry.Find(TypeId).Should().BeNull();
    }

    [Fact]
    public async Task A_revoked_key_stops_the_module_loading_even_though_it_verified_at_install()
    {
        var manifest = SignedInstall(embedPublicKey: true);
        var registry = EmptyRegistry();
        var registrar = Registrar(Runtime(), registry, Installation(PublicKey), new TrustedKeysConfig([], [PublicKey]));

        var outcome = await registrar.RegisterOrReplaceAsync(manifest, "1.0.0", CancellationToken.None);

        outcome.Registered.Should().BeFalse("a revoke is in force at once, for WASM as for native plugins");
        registry.Find(TypeId).Should().BeNull();
    }

    [Fact]
    public async Task A_sideloaded_module_keeps_loading_on_the_key_it_verified_under_until_that_key_is_revoked()
    {
        var manifest = SignedInstall(embedPublicKey: false);
        var registrar = Registrar(Runtime(), EmptyRegistry(), Installation(PublicKey), TrustedKeysConfig.Empty);

        var outcome = await registrar.RegisterOrReplaceAsync(manifest, "1.0.0", CancellationToken.None);

        outcome.Registered.Should().BeTrue(outcome.DeclineReason);
    }

    [Fact]
    public async Task A_module_with_no_installation_record_has_no_key_to_verify_against()
    {
        var manifest = SignedInstall(embedPublicKey: true);
        var registrar = Registrar(Runtime(), EmptyRegistry(), installation: null, TrustedKeysConfig.Empty);

        var outcome = await registrar.RegisterOrReplaceAsync(manifest, "1.0.0", CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        outcome.DeclineReason.Should().StartWith("signature_");
    }
}
