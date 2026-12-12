using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkRequestScopeTests
{
    private const string AccessType = "access";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);
    private static readonly Guid Member = Guid.NewGuid();
    private static readonly Guid Device = Guid.NewGuid();

    private readonly FakeGenerationStore store = new();
    private readonly AmbientClusterScopes scopes = new();
    private readonly PinningGenerations generations;

    public InfrastructureDeviceEventSinkRequestScopeTests()
    {
        generations = new PinningGenerations(store, scopes);
        store.Publish((AccessType, AccessOf(UserStatus.Active)));
    }

    [Fact]
    public async Task A_realtime_push_after_access_is_revoked_does_not_reach_the_user_while_the_sink_built_in_a_request_stays_connected()
    {
        var deliveries = Channel.CreateUnbounded<IReadOnlyCollection<Guid>>();
        var provider = new DeviceViewerSnapshotProvider(new PinningAccessView(scopes, generations));
        await using var sink = BuildSinkInsideRequestScope();

        sink.EnqueueRealtimePushForTest(_ => Deliver(provider, deliveries), 1);
        (await deliveries.Reader.ReadAsync().AsTask().WaitAsync(Bound)).Should().Contain(Member);

        store.Publish((AccessType, AccessOf(UserStatus.Disabled)));
        sink.EnqueueRealtimePushForTest(_ => Deliver(provider, deliveries), 1);

        (await deliveries.Reader.ReadAsync().AsTask().WaitAsync(Bound)).Should().NotContain(Member);
    }

    [Fact]
    public async Task A_sink_built_inside_a_scope_runs_its_loops_outside_that_scope()
    {
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sink = BuildSinkInsideRequestScope();

        sink.EnqueueFeedPublishForTest("source", _ =>
        {
            observed.TrySetResult(scopes.Current is not null);
            return Task.CompletedTask;
        }, 1);

        (await observed.Task.WaitAsync(Bound)).Should().BeFalse();
    }

    private static AccessState AccessOf(UserStatus status) =>
        AccessState.Build(new AccessRows(
            [(Member, status)],
            [(Member, PermissionCodes.DevicesView)],
            [], [], []), 1);

    private static Task Deliver(IDeviceViewerSnapshotProvider provider, Channel<IReadOnlyCollection<Guid>> deliveries) =>
        deliveries.Writer.WriteAsync(provider.TryGetViewers(Device)?.UserIds ?? []).AsTask();

    private InfrastructureDeviceEventSink BuildSinkInsideRequestScope()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 11, 3, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(new DeviceIngestViewCache(
            (_, _) => Task.FromResult<DeviceIngestView?>(null),
            clock,
            new FakeClusterBus(),
            new DeviceIngestViewPending(),
            new InstalledDeviceState()));
        var provider = services.BuildServiceProvider();

        using var requestScope = scopes.BeginUnitOfWork();
        generations.TryPin();
        return new InfrastructureDeviceEventSink(
            Guid.NewGuid(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
    }

    private sealed class PinningAccessView(AmbientClusterScopes scopes, PinningGenerations generations) : IConfigView<AccessState>
    {
        public AccessState? TryGet() =>
            (AccessState?)(scopes.Current is null ? generations.Current : generations.TryPin())?.Get(AccessType);
    }
}
