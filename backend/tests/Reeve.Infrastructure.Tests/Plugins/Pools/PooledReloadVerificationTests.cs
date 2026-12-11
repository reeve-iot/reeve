using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PooledReloadVerificationTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string FixtureName = "PluginForPool/PluginForPool";
    private const string Target = "2.0.0";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly IAuditWriter containerAudit = Substitute.For<IAuditWriter>();
    private readonly TaskCompletionSource rejectionAudited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly RecordedVerification verification = new();
    private PoolHostContainer container = null!;
    private PluginInstanceManager manager = null!;

    public async ValueTask InitializeAsync()
    {
        containerAudit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            if (call.Arg<AuditEntry>().Action == "plugin.load.rejected")
            {
                rejectionAudited.TrySetResult();
            }

            return Task.CompletedTask;
        });
        container = PoolHostContainer.Build(new PoolHostContainerOptions
        {
            Transport = PoolTransport.Pipes,
            PluginsDirectory = _root,
            Replace = services =>
            {
                var registered = services.Single(descriptor => descriptor.ServiceType == typeof(IPooledTypeVerification));
                services.Remove(registered);
                services.AddSingleton<IPooledTypeVerification>(provider =>
                    verification.Over((IPooledTypeVerification)registered.ImplementationFactory!(provider)));
                services.RemoveAll<IAuditWriter>();
                services.AddScoped(_ => containerAudit);
            },
        });
        HostServicesAre(host.Host);
        InstallPoolFixture();
        SetConfig();
        await container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (manager is not null)
            {
                await manager.StopAllAsync(CancellationToken.None).WaitAsync(HangGuard);
            }
        }
        finally
        {
            await container.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_reload_to_a_build_that_differs_from_its_manifest_fails_and_keeps_the_old_instance_running()
    {
        await StartRunningAsync();
        var before = manager.GetPluginIncarnation(_instanceId);
        InstallTarget(declaration => declaration with { Factory = declaration.Factory! with { DisplayName = "Not what the build says" } });

        var result = await Reload();

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().Contain("factory.displayName");
        failed.Version.Should().Be(Target);
        failed.RepeatsOnBoot.Should().BeTrue("the pool's refusal repeats until the artifact changes");
        TypeOccurrences().Should().ContainSingle().Which.LatestReason.Should().StartWith($"{PluginCallCodes.DeclarationMismatch}: ");
        await AssertOldInstanceStillRunsAsync(before);
    }

    [Fact]
    public async Task A_reload_to_a_build_the_pool_cannot_load_fails_and_keeps_the_old_instance_running()
    {
        await StartRunningAsync();
        var before = manager.GetPluginIncarnation(_instanceId);
        InstallTarget(replaceBuild: _ => File.ReadAllBytes(PoolFixtureAssemblies.PathOf("PluginWithPartialTypeLoad.NoneLoad")));

        var result = await Reload();

        var refused = result.Should().BeOfType<CallResult.Failed>().Subject;
        refused.Version.Should().Be(Target);
        refused.RepeatsOnBoot.Should().BeTrue();
        TypeOccurrences().Should().ContainSingle().Which.LatestReason.Should().StartWith($"{PluginCallCodes.AssemblyNotLoadable}: ");
        await AssertOldInstanceStillRunsAsync(before);
    }

    [Fact]
    public async Task A_reload_whose_target_has_no_manifest_fails_and_keeps_the_old_instance_running()
    {
        var types = container.Types;
        var refused = new ScriptedPooledTypes((typeId, path) => path.Contains(Target, StringComparison.Ordinal)
            ? new PooledTypeSelection.Refused("manifest_missing", $"No manifest names '{Path.GetFileName(path)}'.", RepeatsOnBoot: false)
            : types.FactoryAt(typeId, path));
        await StartRunningAsync(refused);
        var before = manager.GetPluginIncarnation(_instanceId);
        InstallTarget();

        var result = await Reload();

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().StartWith("No manifest names");
        failed.Version.Should().BeNull();
        failed.RepeatsOnBoot.Should().BeFalse();
        Occurrences(FixtureTypeId).Should().ContainSingle(occurrence => occurrence.Key.Subject is FaultSubject.Instance)
            .Which.LatestReason.Should().StartWith("manifest_missing: ");
        verification.Asked.Should().NotContain(source => source.Version == Target);
        await AssertOldInstanceStillRunsAsync(before);
    }

    [Fact]
    public async Task A_reload_whose_target_type_is_refused_with_a_refusal_that_does_not_repeat_fails_without_a_version_and_keeps_the_old_instance_running()
    {
        var types = container.Types;
        var refused = new ScriptedPooledTypes((typeId, path) => path.Contains(Target, StringComparison.Ordinal)
            ? new PooledTypeSelection.Refused("signing_info_unavailable", "The installation record could not be read.", RepeatsOnBoot: false)
            : types.FactoryAt(typeId, path));
        await StartRunningAsync(refused);
        var before = manager.GetPluginIncarnation(_instanceId);
        InstallTarget();

        var result = await Reload();

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.RepeatsOnBoot.Should().BeFalse();
        failed.Version.Should().BeNull("a refusal that does not repeat is not the target version's own fault");
        Occurrences(FixtureTypeId).Should().ContainSingle(occurrence => occurrence.Key.Subject is FaultSubject.Instance)
            .Which.Should().Match<FaultOccurrences>(
                occurrence => occurrence.Key.Version == Target && occurrence.LatestReason.StartsWith("signing_info_unavailable", StringComparison.Ordinal));
        await AssertOldInstanceStillRunsAsync(before);
    }

    [Fact]
    public async Task A_refused_reload_records_the_refusal_once()
    {
        await StartRunningAsync();
        InstallTarget(declaration => declaration with { Factory = declaration.Factory! with { DisplayName = "Not what the build says" } });

        RequireFailed(await Reload());
        await rejectionAudited.Task.WaitAsync(HangGuard);

        TypeOccurrences().Should().ContainSingle().Which.Count.Should().Be(1);
        await containerAudit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.load.rejected"), Arg.Any<CancellationToken>());
        await containerAudit.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.preflight.failed"), Arg.Any<CancellationToken>());
        await _audit.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.preflight.failed"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_verification_that_cannot_reach_the_pool_lets_the_reload_go_on()
    {
        await StartRunningAsync();
        InstallTarget();
        verification.Failure = TestPoolLaunches.ChildFailures().PoolNotRunningForVerification(FixtureTypeId, PoolIds.Default, "the pool is not answering");

        var result = await Reload();

        var failed = result.Should().BeOfType<CallResult.Failed>(result.ToString()).Subject;
        failed.Version.Should().BeNull("a pool that could not be reached is not the version's own failure");
        failed.RepeatsOnBoot.Should().BeFalse();
        verification.Asked.Count(source => source.Version == Target).Should().Be(2, "the reload asked once before the stop and the start asked again");
        manager.IsInstanceRunning(_instanceId).Should().BeFalse("the old instance was stopped and the start of the target failed");
    }

    [Fact]
    public async Task A_verification_that_times_out_lets_the_reload_go_on()
    {
        await StartRunningAsync();
        InstallTarget();
        verification.Failure = new TimeoutException("the pool did not answer in time");

        RequireFailed(await Reload());

        verification.Asked.Count(source => source.Version == Target).Should().Be(2);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
    }

    [Fact]
    public async Task A_reload_whose_target_declares_no_factory_fails_and_keeps_the_old_instance_running()
    {
        await StartRunningAsync();
        var before = manager.GetPluginIncarnation(_instanceId);
        InstallTarget(declaration => declaration with { Factory = null });

        var result = await Reload();

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Version.Should().Be(Target);
        Occurrences(FixtureTypeId).Should().ContainSingle(occurrence => occurrence.Key.Subject is FaultSubject.Instance)
            .Which.LatestReason.Should().StartWith("no_factory_declared: ");
        verification.Asked.Should().NotContain(source => source.Version == Target);
        await AssertOldInstanceStillRunsAsync(before);
    }

    [Fact]
    public async Task The_callers_own_cancellation_ends_the_reload_and_the_old_instance_keeps_running()
    {
        await StartRunningAsync();
        var before = manager.GetPluginIncarnation(_instanceId);
        InstallTarget();
        verification.HoldTarget = true;
        using var caller = new CancellationTokenSource();

        var reload = manager.ReloadPluginInstanceWithResultAsync(_instanceId, caller.Token);
        await verification.TargetAsked.WaitAsync(HangGuard);
        caller.Cancel();
        var result = await reload.WaitAsync(HangGuard);

        result.Should().BeOfType<CallResult.Cancelled>(result.ToString());
        verification.Asked.Count(source => source.Version == Target).Should().Be(1);
        await AssertOldInstanceStillRunsAsync(before);
    }

    [Fact]
    public async Task A_factory_a_host_registers_itself_is_reloaded_without_a_check()
    {
        var registered = new StubFactory { DeclaredTypeId = FixtureTypeId };
        var types = new ScriptedPooledTypes((_, _) => new PooledTypeSelection.Selected(registered, null));
        manager = NewManager(registered, registryTypeId: FixtureTypeId, pooledTypes: types);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        InstallTarget();

        var result = await Reload();

        result.Should().BeOfType<CallResult.Ok>(result.ToString());
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        verification.Asked.Should().BeEmpty();
    }

    private async Task StartRunningAsync(IPooledPluginTypes? types = null)
    {
        manager = NewManager(pooledTypes: types ?? container.Types);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
    }

    private Task<CallResult> Reload() =>
        manager.ReloadPluginInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

    private static void RequireFailed(CallResult result) => result.Should().BeOfType<CallResult.Failed>(result.ToString());

    private IReadOnlyList<FaultOccurrences> TypeOccurrences() =>
        container.Services.GetRequiredService<PluginRuntimeRecords>().Occurrences.ForType(FixtureTypeId)
            .Where(occurrence => occurrence.Key.Subject is FaultSubject.Registration)
            .ToList();

    private async Task AssertOldInstanceStillRunsAsync(PluginIncarnation? before)
    {
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        manager.GetPluginIncarnation(_instanceId).Should().Be(before);
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Running);
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().BeNull();
        manager.GetHealth(_instanceId).Status.Should().Be(Reeve.PluginAbstractions.PluginHealthStatus.Healthy);
        await manager.GetInputPlugin(_instanceId)!
            .SendDeviceCommandAsync("fixture-1", "echo", "{}", CancellationToken.None).WaitAsync(HangGuard);
    }

    private void InstallTarget(
        Func<PluginTypeDescriptor, PluginTypeDescriptor>? adjust = null,
        Func<byte[], byte[]>? replaceBuild = null)
    {
        Install(Target, FixtureName, FixtureTypeId);
        var directory = Path.Combine(_root, "repo", Target);
        var assembly = Path.Combine(directory, "PluginForPool.dll");
        var manifestPath = DeclaredManifests.Write(directory, assembly, FixtureTypeId, Target, adjust);
        {
            var replacement = (replaceBuild ?? Padded)(File.ReadAllBytes(assembly));
            File.Delete(assembly);
            File.WriteAllBytes(assembly, replacement);
            var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
            manifest["sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(assembly))).ToLowerInvariant();
            File.WriteAllText(manifestPath, manifest.ToJsonString());
        }

        using var db = NewDb();
        db.PluginInstallations.Single().SetInstalledVersion(Target, DateTimeOffset.UtcNow);
        db.SaveChanges();
    }

    private static byte[] Padded(byte[] build) => [.. build, 0];

    private sealed class RecordedVerification
    {
        private readonly List<PooledTypeSource> asked = [];
        private readonly Lock sync = new();

        private readonly TaskCompletionSource targetAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Exception? Failure { get; set; }

        public bool HoldTarget { get; set; }

        public Task TargetAsked => targetAsked.Task;

        public IReadOnlyList<PooledTypeSource> Asked
        {
            get
            {
                lock (sync)
                {
                    return [.. asked];
                }
            }
        }

        public IPooledTypeVerification Over(IPooledTypeVerification inner) => new Recording(this, inner);

        private sealed class Recording(RecordedVerification owner, IPooledTypeVerification inner) : IPooledTypeVerification
        {
            public event Action<PooledTypeRefusal>? Refused
            {
                add => inner.Refused += value;
                remove => inner.Refused -= value;
            }

            public Task EnsureAsync(PoolReplica replica, PooledTypeSource source, CancellationToken cancellationToken)
            {
                lock (owner.sync)
                {
                    owner.asked.Add(source);
                }

                if (source.Version != Target)
                {
                    return inner.EnsureAsync(replica, source, cancellationToken);
                }

                owner.targetAsked.TrySetResult();
                if (owner.HoldTarget)
                {
                    return new TaskCompletionSource().Task.WaitAsync(cancellationToken);
                }

                return owner.Failure is { } failure ? Task.FromException(failure) : inner.EnsureAsync(replica, source, cancellationToken);
            }

            public void Forget(string pluginTypeId) => inner.Forget(pluginTypeId);
        }
    }
}
