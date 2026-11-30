using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmTriggerNamespaceTests
{
    [Fact]
    public async Task Every_arm_of_one_automation_trigger_runs_under_that_triggers_id()
    {
        var triggerId = Guid.NewGuid();
        var config = new Dictionary<string, string> { [TriggerSyncRunner.ReservedTriggerIdKey] = triggerId.ToString() };

        var first = await ArmedInstanceIdAsync(config);
        var second = await ArmedInstanceIdAsync(config);

        first.Should().Be(triggerId);
        second.Should().Be(triggerId);
    }

    private static async Task<Guid> ArmedInstanceIdAsync(IReadOnlyDictionary<string, string> config)
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        WasmModuleOptions? loaded = null;
        runtime.LoadModule(Arg.Any<string>(), Arg.Do<WasmModuleOptions>(o => loaded = o)).Returns(module);
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");

        await using var proxy = new WasmTriggerProxy(
            runtime, "/x/plugin.wasm",
            WasmDescriptorJson.Parse("{\"schemaVersion\":\"1.0.0\",\"kind\":\"trigger\",\"displayName\":\"T\"}"),
            config, "acme.trigger", PluginManifestPermissions.Empty,
            ScopeFactory(), NullLogger.Instance);
        await proxy.StartAsync(new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask), CancellationToken.None);

        return loaded!.InstanceId;
    }

    private static IServiceScopeFactory ScopeFactory()
    {
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Substitute.For<IPluginHostServices>()));
        var resolver = Substitute.For<IPluginSystemUserResolver>();
        resolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(hostFactory);
        services.AddSingleton(resolver);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }
}
