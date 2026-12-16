using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Hosts;
using Reeve.Tests.Shared.Fakes;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmSandboxLimitsTests : IDisposable
{
    private const string BlockTypeId = "guest-block";

    private static readonly WasmSandboxLimits ShortCalls =
        WasmSandboxLimits.Default with { CallTimeout = TimeSpan.FromSeconds(1) };

    private static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(2);

    private static readonly int PagesPastTheCap = WasmSandboxLimits.Default.MaxMemoryPages * 2;

    private static readonly int PagesWithinTheCap = WasmSandboxLimits.Default.MaxMemoryPages / 8;

    private readonly string _dir = Directory.CreateTempSubdirectory("reeve-wasm-limits-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    public static TheoryData<string, bool> Behaviours => new()
    {
        { "answers", true },
        { "spins", false },
        { "grows within the cap", true },
        { "grows past the cap", false },
    };

    [Theory]
    [MemberData(nameof(Behaviours))]
    public async Task The_install_gate_declines_a_guest_whose_describe_runs_away_and_passes_one_that_stays_inside_the_limits(
        string behaviour, bool passes)
    {
        using var runtime = Runtime();
        var manifest = Install(WasmGuestModule.Build(
            Describe(behaviour), new WasmGuestBehaviour.Answer(WasmGuestModule.NoOutputs)));

        var result = await Task.Run(() => WasmManifestGate.EvaluateAsync(
            manifest, Reeve.Application.Versioning.HostRuntimeVersion.Current, runtime, requireSignature: false, NullLogger.Instance, CancellationToken.None)).WaitAsync(HangGuard);

        result.Passed.Should().Be(passes);
        if (passes)
        {
            runtime.Evict(result.Module!);
        }
        else
        {
            result.DeclineReason.Should().Be("describe_failed");
        }
    }

    [Theory]
    [MemberData(nameof(Behaviours))]
    public async Task The_install_time_host_token_check_refuses_a_guest_whose_describe_runs_away(string behaviour, bool passes)
    {
        using var runtime = Runtime();
        var manifest = Install(WasmGuestModule.Build(
            Describe(behaviour), new WasmGuestBehaviour.Answer(WasmGuestModule.NoOutputs)));

        var faults = await Task.Run(() => WasmManifestGate.DescribeConfigHostFaultsAsync(
            runtime, Path.Combine(manifest.DirectoryPath, manifest.ModuleAssetName!), ["example.org"],
            NullLogger.Instance, CancellationToken.None)).WaitAsync(HangGuard);

        if (passes)
        {
            faults.Should().BeEmpty();
        }
        else
        {
            faults.Should().ContainSingle().Which.Code.Should().Be(PluginConfigHostTokenFault.Uninspectable);
        }
    }

    [Theory]
    [MemberData(nameof(Behaviours))]
    public async Task A_registered_block_whose_execute_runs_away_fails_its_run_and_one_inside_the_limits_completes(
        string behaviour, bool completes)
    {
        using var runtime = Runtime();
        var blocks = new WorkflowBlockRegistry(Array.Empty<IWorkflowBlockFactory>(), Array.Empty<IWorkflowBlockRegistration>(), true);
        var manifest = Install(WasmGuestModule.Build(
            new WasmGuestBehaviour.Answer(WasmGuestModule.BlockDescriptor(BlockTypeId)), Execute(behaviour)));
        (await Registrar(runtime, blocks).RegisterOrReplaceAsync(manifest, null, CancellationToken.None))
            .Registered.Should().BeTrue();
        var block = blocks.Find(BlockTypeId)!.Create();

        var run = () => Task.Run(() => block.ExecuteAsync(
            new Dictionary<string, object?>(), Context(), CancellationToken.None)).WaitAsync(HangGuard);

        if (completes)
        {
            (await run()).Should().BeEmpty();
        }
        else
        {
            await run.Should().ThrowAsync<WasmInvocationException>();
        }
    }

    private static WasmGuestBehaviour Describe(string behaviour) =>
        Behaviour(behaviour, WasmGuestModule.BlockDescriptor(BlockTypeId));

    private static WasmGuestBehaviour Execute(string behaviour) => Behaviour(behaviour, WasmGuestModule.NoOutputs);

    private static WasmGuestBehaviour Behaviour(string behaviour, string json) => behaviour switch
    {
        "answers" => new WasmGuestBehaviour.Answer(json),
        "spins" => new WasmGuestBehaviour.Spin(),
        "grows within the cap" => new WasmGuestBehaviour.GrowThenAnswer(PagesWithinTheCap, json),
        "grows past the cap" => new WasmGuestBehaviour.GrowThenAnswer(PagesPastTheCap, json),
        _ => throw new ArgumentOutOfRangeException(nameof(behaviour)),
    };

    private static ExtismWasmRuntime Runtime() =>
        new(NullLoggerFactory.Instance, new TestMeterFactory(), new KnownSecretRegistry(), ShortCalls);

    private InstalledPluginManifest Install(byte[] module)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), """
            {
              "pluginTypeId": "reeve.test.guest",
              "version": "1.0.0",
              "displayName": "Guest",
              "loader": "wasm",
              "minSdkVersion": "1.0.0",
              "moduleAssetName": "plugin.wasm",
              "abiVersion": "1.0.0",
              "permissions": [],
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "plugin.wasm"), module);
        return InstalledPluginManifest.TryRead(dir)!;
    }

    private static WasmRegistrar Registrar(IWasmRuntime runtime, WorkflowBlockRegistry blocks) =>
        new(
            runtime,
            new PluginRegistry(
                new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
                new DiscoveryMatcherIndex(new List<DiscoveryMatcher>())),
            blocks,
            new TriggerPluginRegistry(Array.Empty<ITriggerPluginFactory>(), Array.Empty<ITriggerPluginRegistration>()),
            Substitute.For<IServiceScopeFactory>(),
            NullLoggerFactory.Instance,
            Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
            NullLogger<WasmRegistrar>.Instance,
            new FakeTargetableTypes(), TestTypeRegistry.Create(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(), hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current);

    private static WorkflowBlockContext Context() => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = NullLogger.Instance,
        Services = Substitute.For<IServiceProvider>(),
    };
}
