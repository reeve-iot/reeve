using System.Collections.Frozen;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledPluginTypeResolverTests
{
    private const string TypeId = "acme.driver";

    private static readonly TimeSpan LongTimeout = TimeSpan.FromSeconds(30);
    private static readonly ActivationOutcome Applied = ActivationOutcome.Ran("1.0.0", [], null, stopping: false);
    private static readonly ActivationOutcome Busy = ActivationOutcome.NotRun("1.0.0", DidNotRunReason.Busy, "busy");
    private static readonly TimeSpan PromptAnswer = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan NoDeadline = Timeout.InfiniteTimeSpan;

    private static readonly TimeSpan PollStep = TimeSpan.FromMilliseconds(100);
    private readonly TimerCountingTimeProvider clock = new();

    private readonly PluginRegistry registry = new(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
    private readonly IPluginInstallApplier applier = Substitute.For<IPluginInstallApplier>();
    private readonly IPluginTypeUpdateProbe updates = Substitute.For<IPluginTypeUpdateProbe>();

    [Fact]
    public async Task A_type_nothing_installed_is_not_found_and_nothing_is_applied()
    {
        using var resolver = Build(installed: false, LongTimeout);

        var act = () => resolver.ResolveAsync(TypeId, CancellationToken.None);

        await act.Should().ThrowAsync<PluginTypeNotFoundException>();
        await applier.DidNotReceiveWithAnyArgs().ApplyInstallAsync(default!, default);
    }

    [Fact]
    public async Task A_type_uninstalled_in_the_pinned_state_is_not_resolved_from_a_stale_registry()
    {
        registry.TryRegister(Factory(), PluginFactoryOrigin.HotNativeInstall, "1.0.0");
        var view = Substitute.For<IConfigView<PluginTypeState>>();
        view.TryGet().Returns(new PluginTypeState(new Dictionary<string, PluginTypeEntry>(StringComparer.Ordinal)
        {
            [PluginTypeState.Fold(TypeId)] = new PluginTypeEntry(TypeId, null, null, null, DateTimeOffset.UtcNow),
        }.ToFrozenDictionary(StringComparer.Ordinal)));
        var records = new FakePluginInstallationRecords();
        records.Add(TypeId, "1.0.0");
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("this-replica");
        var options = Substitute.For<IOptionsMonitor<PluginsOptions>>();
        options.CurrentValue.Returns(new PluginsOptions { TypeCatchUpTimeout = LongTimeout });
        using var resolver = new InstalledPluginTypeResolver(registry, applier, records, identity, options,
            NullLogger<InstalledPluginTypeResolver>.Instance, typeStateView: view, updateProbe: updates, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

        await resolver.Invoking(value => value.ResolveAsync(TypeId, CancellationToken.None))
            .Should().ThrowAsync<PluginTypeNotFoundException>();
        await applier.DidNotReceiveWithAnyArgs().ApplyInstallAsync(default!, default);
    }

    [Fact]
    public async Task A_padded_id_of_a_type_loaded_here_is_not_found_and_nothing_is_applied()
    {
        registry.TryRegister(Factory(), PluginFactoryOrigin.HotNativeInstall, null);
        using var resolver = Build(installed: true, LongTimeout);

        var act = () => resolver.ResolveAsync($" {TypeId}", CancellationToken.None).WaitAsync(PromptAnswer);

        await act.Should().ThrowAsync<PluginTypeNotFoundException>("one replica answers the same, without reloading anything");
        await applier.DidNotReceiveWithAnyArgs().ApplyInstallAsync(default!, default);
    }

    [Fact]
    public async Task An_installed_type_with_no_instances_is_not_found_and_nothing_is_applied()
    {
        registry.MarkInstanceless(TypeId, "1.0.0");
        using var resolver = Build(installed: true, LongTimeout);

        var act = () => resolver.ResolveAsync(TypeId, CancellationToken.None).WaitAsync(PromptAnswer);

        await act.Should().ThrowAsync<PluginTypeNotFoundException>("re-activating it would restart every armed trigger of the type");
        await applier.DidNotReceiveWithAnyArgs().ApplyInstallAsync(default!, default);
    }

    [Fact]
    public async Task An_unversioned_mark_does_not_hide_a_versioned_install()
    {
        registry.MarkInstanceless(TypeId);
        var records = new FakePluginInstallationRecords();
        records.Add(TypeId, "1.0.0");
        applier.ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>()).Returns(Applied);
        using var resolver = Build(records, LongTimeout);

        await resolver.Invoking(r => r.ResolveAsync(TypeId, CancellationToken.None))
            .Should().ThrowAsync<PluginTypeNotRunnableHereException>();
        await applier.Received(1).ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Concurrent_requests_for_a_missing_type_share_one_catch_up()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        applier.ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await release.Task;
                registry.TryRegister(Factory(), PluginFactoryOrigin.HotNativeInstall, null);
                registered.SetResult();
                return Applied;
            });
        using var resolver = Build(installed: true, LongTimeout, clock: clock);

        var requests = Enumerable.Range(0, 5).Select(_ => resolver.ResolveAsync(TypeId, CancellationToken.None)).ToArray();
        await clock.WaitForTimersAsync(2 * requests.Length);
        release.SetResult();
        await registered.Task.WaitAsync(PromptAnswer);
        var factories = await DriveAsync(Task.WhenAll(requests)).WaitAsync(PromptAnswer);

        factories.Should().NotBeEmpty().And.AllSatisfy(f => f.PluginTypeId.Should().Be(TypeId));
        await applier.ReceivedWithAnyArgs(1).ApplyInstallAsync(default!, default);
    }

    [Fact]
    public async Task A_catch_up_that_ran_and_registered_no_factory_answers_not_found_at_once()
    {
        applier.ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(Applied);
        using var resolver = Build(installed: true, LongTimeout);

        var act = () => resolver.ResolveAsync(TypeId, CancellationToken.None).WaitAsync(PromptAnswer);

        await act.Should().ThrowAsync<PluginTypeNotRunnableHereException>(
            "the activation finished here, as it would on one replica, but a peer may still run the type");
    }

    [Fact]
    public async Task A_stale_instanceless_mark_from_an_older_wasm_version_does_not_hide_a_declined_native_version()
    {
        registry.MarkInstanceless(TypeId, "1.0.0");
        applier.ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(Applied);
        var records = new FakePluginInstallationRecords();
        records.Add(TypeId, "2.0.0");
        using var resolver = Build(records, LongTimeout);

        var act = () => resolver.ResolveAsync(TypeId, CancellationToken.None).WaitAsync(PromptAnswer);

        await act.Should().ThrowAsync<PluginTypeNotRunnableHereException>(
            "the new native version was activated here but this replica did not register it");
    }

    [Fact]
    public async Task A_catch_up_that_found_the_type_has_no_instances_answers_that_it_is_not_found_anywhere()
    {
        applier.ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                registry.MarkInstanceless(TypeId, "1.0.0");
                return Applied;
            });
        using var resolver = Build(installed: true, LongTimeout);

        var act = () => resolver.ResolveAsync(TypeId, CancellationToken.None).WaitAsync(PromptAnswer);

        (await act.Should().ThrowAsync<PluginTypeNotFoundException>()).Which
            .Should().NotBeOfType<PluginTypeNotRunnableHereException>("no replica has a factory for an instanceless type");
    }

    [Fact]
    public async Task A_catch_up_that_found_the_broadcast_applying_is_tried_again_until_it_runs()
    {
        applier.ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => Busy,
                _ => Busy,
                _ =>
                {
                    registry.TryRegister(Factory(), PluginFactoryOrigin.HotNativeInstall, null);
                    return Applied;
                });
        using var resolver = Build(installed: true, NoDeadline, clock: clock);

        var factory = await DriveAsync(resolver.ResolveAsync(TypeId, CancellationToken.None)).WaitAsync(PromptAnswer);

        factory.PluginTypeId.Should().Be(TypeId);
        await applier.ReceivedWithAnyArgs(3).ApplyInstallAsync(default!, default);
    }

    [Fact]
    public async Task A_catch_up_that_throws_is_tried_again()
    {
        applier.ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => throw new IOException("artifact not reachable"),
                _ =>
                {
                    registry.TryRegister(Factory(), PluginFactoryOrigin.HotNativeInstall, null);
                    return Applied;
                });
        using var resolver = Build(installed: true, NoDeadline, clock: clock);

        var factory = await DriveAsync(resolver.ResolveAsync(TypeId, CancellationToken.None)).WaitAsync(PromptAnswer);

        factory.PluginTypeId.Should().Be(TypeId);
        await applier.ReceivedWithAnyArgs(2).ApplyInstallAsync(default!, default);
    }

    [Fact]
    public async Task A_type_the_broadcast_loads_while_waiting_is_returned()
    {
        applier.ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(Busy);
        using var resolver = Build(installed: true, LongTimeout, clock: clock);

        var request = resolver.ResolveAsync(TypeId, CancellationToken.None);
        await clock.WaitForTimersAsync(2);
        registry.TryRegister(Factory(), PluginFactoryOrigin.HotNativeInstall, null);

        (await DriveAsync(request).WaitAsync(PromptAnswer)).PluginTypeId.Should().Be(TypeId);
    }

    [Fact]
    public async Task A_type_not_loaded_in_safe_mode_is_refused_at_once_and_nothing_is_applied()
    {
        using var resolver = Build(installed: true, LongTimeout, safeMode: true);

        var act = () => resolver.ResolveAsync(TypeId, CancellationToken.None).WaitAsync(PromptAnswer);

        (await act.Should().ThrowAsync<PluginTypeNotLoadedException>()).Which.Message.Should().Contain("safe mode");
        await applier.DidNotReceiveWithAnyArgs().ApplyInstallAsync(default!, default);
    }

    [Fact]
    public async Task A_type_already_loaded_still_resolves_in_safe_mode()
    {
        registry.TryRegister(Factory(), PluginFactoryOrigin.HotNativeInstall, null);
        using var resolver = Build(installed: true, LongTimeout, safeMode: true);

        var factory = await resolver.ResolveAsync(TypeId, CancellationToken.None).WaitAsync(PromptAnswer);

        factory.PluginTypeId.Should().Be(TypeId);
    }

    [Fact]
    public async Task A_type_that_never_loads_answers_not_loaded_after_the_timeout()
    {
        applier.ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>())
            .Returns(Busy);
        using var resolver = Build(installed: true, TimeSpan.FromMilliseconds(500), clock: clock);

        var act = () => DriveAsync(resolver.ResolveAsync(TypeId, CancellationToken.None)).WaitAsync(PromptAnswer);

        await act.Should().ThrowAsync<PluginTypeNotLoadedException>();
    }

    [Fact]
    public async Task A_boot_seeded_mark_for_an_older_version_does_not_hide_the_installed_version()
    {
        var bootSeeded = new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), instancelessPluginTypeIds: new HashSet<string>([TypeId]), instancelessVersions: new Dictionary<string, string?> { [TypeId] = "1.0.0" }, timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        applier.ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>()).Returns(Applied);
        var records = new FakePluginInstallationRecords();
        records.Add(TypeId, "2.0.0");
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("this-replica");
        var options = Substitute.For<IOptionsMonitor<PluginsOptions>>();
        options.CurrentValue.Returns(new PluginsOptions { TypeCatchUpTimeout = LongTimeout });
        using var resolver = new InstalledPluginTypeResolver(bootSeeded, applier, records, identity, options,
            NullLogger<InstalledPluginTypeResolver>.Instance, updateProbe: updates, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

        var act = () => resolver.ResolveAsync(TypeId, CancellationToken.None).WaitAsync(PromptAnswer);

        await act.Should().ThrowAsync<PluginTypeNotRunnableHereException>();
        await applier.Received(1).ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_boot_seeded_native_registration_only_type_at_its_version_is_not_found_without_catch_up()
    {
        var bootSeeded = new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), instancelessPluginTypeIds: new HashSet<string>([TypeId]), instancelessVersions: new Dictionary<string, string?> { [TypeId] = "1.0.0" }, timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var records = new FakePluginInstallationRecords();
        records.Add(TypeId, "1.0.0");
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("this-replica");
        var options = Substitute.For<IOptionsMonitor<PluginsOptions>>();
        options.CurrentValue.Returns(new PluginsOptions { TypeCatchUpTimeout = LongTimeout });
        using var resolver = new InstalledPluginTypeResolver(bootSeeded, applier, records, identity, options,
            NullLogger<InstalledPluginTypeResolver>.Instance, updateProbe: updates, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

        await resolver.Invoking(r => r.ResolveAsync(TypeId, CancellationToken.None))
            .Should().ThrowAsync<PluginTypeNotFoundException>();
        await applier.DidNotReceiveWithAnyArgs().ApplyInstallAsync(default!, default);

        records.Clear();
        records.Add(TypeId, "2.0.0");
        applier.ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>()).Returns(Applied);
        await resolver.Invoking(r => r.ResolveAsync(TypeId, CancellationToken.None))
            .Should().ThrowAsync<PluginTypeNotRunnableHereException>();
        await applier.Received(1).ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_loaded_type_with_no_record_at_all_is_returned_under_a_pinned_state()
    {
        registry.TryRegister(Factory(), PluginFactoryOrigin.HotNativeInstall, null);
        var view = Substitute.For<IConfigView<PluginTypeState>>();
        view.TryGet().Returns(new PluginTypeState(new Dictionary<string, PluginTypeEntry>(StringComparer.Ordinal).ToFrozenDictionary(StringComparer.Ordinal)));
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("this-replica");
        var options = Substitute.For<IOptionsMonitor<PluginsOptions>>();
        options.CurrentValue.Returns(new PluginsOptions { TypeCatchUpTimeout = LongTimeout });
        using var resolver = new InstalledPluginTypeResolver(registry, applier, new FakePluginInstallationRecords(), identity, options,
            NullLogger<InstalledPluginTypeResolver>.Instance, typeStateView: view, updateProbe: updates, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

        var factory = await resolver.ResolveAsync(TypeId, CancellationToken.None).WaitAsync(PromptAnswer);

        factory.PluginTypeId.Should().Be(TypeId);
        await applier.DidNotReceiveWithAnyArgs().ApplyInstallAsync(default!, default);
    }

    private InstalledPluginTypeResolver PinnedAt(string pinnedVersion)
    {
        var view = Substitute.For<IConfigView<PluginTypeState>>();
        view.TryGet().Returns(new PluginTypeState(new Dictionary<string, PluginTypeEntry>(StringComparer.Ordinal)
        {
            [PluginTypeState.Fold(TypeId)] = new PluginTypeEntry(TypeId, null, pinnedVersion, null, null),
        }.ToFrozenDictionary(StringComparer.Ordinal)));
        var records = new FakePluginInstallationRecords();
        records.Add(TypeId, pinnedVersion);
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("this-replica");
        var options = Substitute.For<IOptionsMonitor<PluginsOptions>>();
        options.CurrentValue.Returns(new PluginsOptions { TypeCatchUpTimeout = LongTimeout });
        return new InstalledPluginTypeResolver(registry, applier, records, identity, options,
            NullLogger<InstalledPluginTypeResolver>.Instance, typeStateView: view, updateProbe: updates,
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
    }

    [Fact]
    public async Task A_replica_not_yet_rolled_keeps_serving_its_registered_version_while_the_type_has_an_open_update()
    {
        var registered = Factory();
        registry.TryRegister(registered, PluginFactoryOrigin.HotNativeInstall, "1.0.0");
        updates.HasOpenUpdateAsync(TypeId, Arg.Any<CancellationToken>()).Returns(true);
        using var resolver = PinnedAt("2.0.0");

        var factory = await resolver.ResolveAsync(TypeId, CancellationToken.None).WaitAsync(PromptAnswer);

        factory.Should().BeSameAs(registered);
        await applier.DidNotReceiveWithAnyArgs().ApplyInstallAsync(default!, default);
    }

    [Fact]
    public async Task A_type_not_registered_here_is_not_loaded_while_it_has_an_open_update_and_nothing_is_applied()
    {
        updates.HasOpenUpdateAsync(TypeId, Arg.Any<CancellationToken>()).Returns(true);
        using var resolver = PinnedAt("2.0.0");

        var act = () => resolver.ResolveAsync(TypeId, CancellationToken.None).WaitAsync(PromptAnswer);

        await act.Should().ThrowAsync<PluginTypeNotLoadedException>();
        await applier.DidNotReceiveWithAnyArgs().ApplyInstallAsync(default!, default);
    }

    [Fact]
    public async Task A_replica_behind_the_pinned_version_catches_up_when_no_update_is_open()
    {
        registry.TryRegister(Factory(), PluginFactoryOrigin.HotNativeInstall, "1.0.0");
        applier.ApplyInstallAsync(Arg.Any<PluginInstallEvent>(), Arg.Any<CancellationToken>()).Returns(Applied);
        using var resolver = PinnedAt("2.0.0");

        await Record.ExceptionAsync(() => resolver.ResolveAsync(TypeId, CancellationToken.None).WaitAsync(PromptAnswer));

        await applier.Received(1).ApplyInstallAsync(
            Arg.Is<PluginInstallEvent>(e => e.Version == "2.0.0"), Arg.Any<CancellationToken>());
    }

    private InstalledPluginTypeResolver Build(bool installed, TimeSpan timeout, bool safeMode = false, TimeProvider? clock = null)
    {
        var records = new FakePluginInstallationRecords();
        if (installed)
            records.Add(TypeId);

        return Build(records, timeout, safeMode, clock);
    }

    private async Task<T> DriveAsync<T>(Task<T> request)
    {
        var seen = 0;
        while (!request.IsCompleted)
        {
            var parked = clock.WaitForTimersAsync(seen + 1);
            if (await Task.WhenAny(request, parked) == request) break;
            await parked;
            seen++;
            clock.Advance(PollStep);
        }

        return await request;
    }

    private InstalledPluginTypeResolver Build(
        FakePluginInstallationRecords records, TimeSpan timeout, bool safeMode = false, TimeProvider? clock = null)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("this-replica");
        var options = Substitute.For<IOptionsMonitor<PluginsOptions>>();
        options.CurrentValue.Returns(new PluginsOptions { TypeCatchUpTimeout = timeout });

        return new InstalledPluginTypeResolver(
            registry, applier, records, identity, options, NullLogger<InstalledPluginTypeResolver>.Instance,
            updateProbe: updates, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(safeMode: safeMode), timeProvider: clock);
    }

    private static IPluginFactory Factory()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(TypeId);
        return factory;
    }
}
