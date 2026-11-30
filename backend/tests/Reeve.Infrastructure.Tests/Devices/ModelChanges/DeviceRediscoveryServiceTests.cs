using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using IAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceRediscoveryServiceTests
{
    [Fact]
    public async Task Start_queues_a_job_for_the_requester_with_the_requested_options()
    {
        var rig = new Rig();

        var response = await rig.Service.StartAsync(rig.SourceId, new RediscoverRequest(Interview: true, IncludeHistory: true), CancellationToken.None);

        response.State.Should().Be(DeviceModelJobStates.Queued);
        response.SourceId.Should().Be(rig.SourceId);
        await rig.Store.Received(1).EnqueueRedescribeAsync(rig.SourceId, rig.DeviceId,
            Arg.Is<string>(options => JsonSerializer.Deserialize<RedescribeOptions>(options, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                == new RedescribeOptions(true, true)),
            rig.RequesterId, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_bounds_the_job_by_the_call_timeout_on_a_single_node()
    {
        var rig = new Rig(clustered: false);

        await rig.Service.StartAsync(rig.SourceId, new RediscoverRequest(), CancellationToken.None);

        await rig.Store.Received(1).EnqueueRedescribeAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(),
            TimeSpan.FromSeconds(45), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_adds_one_lease_ttl_to_the_bound_when_clustered()
    {
        var rig = new Rig(clustered: true);

        await rig.Service.StartAsync(rig.SourceId, new RediscoverRequest(), CancellationToken.None);

        await rig.Store.Received(1).EnqueueRedescribeAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(),
            TimeSpan.FromSeconds(45 + 20), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_returns_the_open_job_the_store_already_holds()
    {
        var rig = new Rig();
        var open = rig.Job(DeviceModelJobStates.Running);
        rig.StoreEnqueues(open);

        var response = await rig.Service.StartAsync(rig.SourceId, new RediscoverRequest(), CancellationToken.None);

        response.Id.Should().Be(open.Id);
        response.State.Should().Be(DeviceModelJobStates.Running);
    }

    [Fact]
    public async Task Start_refuses_a_caller_without_the_manage_permission_and_queues_nothing()
    {
        var rig = new Rig { Permissions = [PermissionCodes.DevicesView, PermissionCodes.DevicesControl] };

        var act = () => rig.Service.StartAsync(rig.SourceId, new RediscoverRequest(), CancellationToken.None);

        await act.Should().ThrowAsync<LogicalDeviceForbiddenException>();
        await rig.NothingQueued();
    }

    [Fact]
    public async Task Start_refuses_an_anonymous_caller()
    {
        var rig = new Rig { CurrentUserId = null };

        var act = () => rig.Service.StartAsync(rig.SourceId, new RediscoverRequest(), CancellationToken.None);

        await act.Should().ThrowAsync<LogicalDeviceForbiddenException>();
        await rig.NothingQueued();
    }

    [Fact]
    public async Task Start_refuses_an_unknown_source()
    {
        var rig = new Rig();

        var act = () => rig.Service.StartAsync(Guid.NewGuid(), new RediscoverRequest(), CancellationToken.None);

        await act.Should().ThrowAsync<DeviceSourceNotFoundException>();
        await rig.NothingQueued();
    }

    [Fact]
    public async Task Start_hides_a_source_whose_device_the_caller_cannot_view()
    {
        var rig = new Rig { CanView = false };

        var act = () => rig.Service.StartAsync(rig.SourceId, new RediscoverRequest(), CancellationToken.None);

        await act.Should().ThrowAsync<DeviceSourceNotFoundException>();
        await rig.NothingQueued();
    }

    [Fact]
    public async Task Start_hides_a_source_outside_the_tokens_device_scope()
    {
        var rig = new Rig { WithinPatScope = false };

        var act = () => rig.Service.StartAsync(rig.SourceId, new RediscoverRequest(), CancellationToken.None);

        await act.Should().ThrowAsync<DeviceSourceNotFoundException>();
        await rig.NothingQueued();
    }

    [Fact]
    public async Task Start_refuses_a_plugin_that_does_not_support_redescribe()
    {
        var rig = new Rig(supportsRedescribe: false);

        var act = () => rig.Service.StartAsync(rig.SourceId, new RediscoverRequest(), CancellationToken.None);

        await act.Should().ThrowAsync<RedescribeNotSupportedException>();
        await rig.NothingQueued();
    }

    [Fact]
    public async Task Start_queues_when_this_replica_does_not_run_the_plugin_and_lets_the_job_report_it()
    {
        var rig = new Rig { PluginRunsHere = false };

        await rig.Service.StartAsync(rig.SourceId, new RediscoverRequest(), CancellationToken.None);

        await rig.Store.Received(1).EnqueueRedescribeAsync(rig.SourceId, rig.DeviceId, Arg.Any<string>(), Arg.Any<Guid>(),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(DeviceModelJobStates.Queued, null, null)]
    [InlineData(DeviceModelJobStates.Running, null, null)]
    [InlineData(DeviceModelJobStates.Unchanged, null, null)]
    [InlineData(DeviceModelJobStates.Failed, "unreachable", null)]
    public async Task Get_reports_the_state_and_reason_without_a_revalidation_when_no_event_was_applied(string state, string? reason, string? revalidation)
    {
        var rig = new Rig();
        var job = rig.Job(state, reason);
        rig.StoreReads(new DeviceModelJobRead(job, null));

        var response = await rig.Service.GetAsync(rig.SourceId, job.Id, CancellationToken.None);

        response.Should().NotBeNull();
        response!.State.Should().Be(state);
        response.Reason.Should().Be(reason);
        response.ModelEventId.Should().BeNull();
        response.Revalidation.Should().Be(revalidation);
    }

    [Theory]
    [InlineData(DeviceModelJobStates.Queued, "pending")]
    [InlineData(DeviceModelJobStates.Running, "pending")]
    [InlineData(DeviceModelJobStates.Done, "done")]
    public async Task Get_reports_the_applied_event_and_the_state_of_its_revalidation(string pairedState, string expected)
    {
        var rig = new Rig();
        var eventId = Guid.NewGuid();
        var job = rig.Job(DeviceModelJobStates.Applied, modelEventId: eventId);
        var paired = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Revalidate, null, rig.DeviceId, "{}", null, eventId, null, DateTimeOffset.UtcNow);
        Set(paired, nameof(DeviceModelJob.State), pairedState);
        rig.StoreReads(new DeviceModelJobRead(job, paired));

        var response = await rig.Service.GetAsync(rig.SourceId, job.Id, CancellationToken.None);

        response!.ModelEventId.Should().Be(eventId);
        response.Revalidation.Should().Be(expected);
    }

    [Fact]
    public async Task Get_reads_a_purged_revalidation_as_done()
    {
        var rig = new Rig();
        var job = rig.Job(DeviceModelJobStates.Applied, modelEventId: Guid.NewGuid());
        rig.StoreReads(new DeviceModelJobRead(job, null));

        (await rig.Service.GetAsync(rig.SourceId, job.Id, CancellationToken.None))!.Revalidation.Should().Be("done");
    }

    [Fact]
    public async Task Get_finds_nothing_for_an_unknown_job()
    {
        var rig = new Rig();

        (await rig.Service.GetAsync(rig.SourceId, Guid.NewGuid(), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Get_finds_nothing_for_a_job_of_another_source_or_another_kind()
    {
        var rig = new Rig();
        var other = rig.Job(DeviceModelJobStates.Queued, sourceId: Guid.NewGuid());
        var revalidation = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Revalidate, null, rig.DeviceId, "{}", null, Guid.NewGuid(), null, DateTimeOffset.UtcNow);
        rig.StoreReads(new DeviceModelJobRead(other, null), new DeviceModelJobRead(revalidation, null));

        (await rig.Service.GetAsync(rig.SourceId, other.Id, CancellationToken.None)).Should().BeNull();
        (await rig.Service.GetAsync(rig.SourceId, revalidation.Id, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Get_finds_nothing_for_a_job_on_a_device_the_caller_cannot_view()
    {
        var rig = new Rig { CanView = false };
        var job = rig.Job(DeviceModelJobStates.Queued);
        rig.StoreReads(new DeviceModelJobRead(job, null));

        (await rig.Service.GetAsync(rig.SourceId, job.Id, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Get_finds_nothing_for_a_job_outside_the_tokens_device_scope()
    {
        var rig = new Rig { WithinPatScope = false };
        var job = rig.Job(DeviceModelJobStates.Queued);
        rig.StoreReads(new DeviceModelJobRead(job, null));

        (await rig.Service.GetAsync(rig.SourceId, job.Id, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Get_refuses_a_caller_without_the_view_permission()
    {
        var rig = new Rig { Permissions = [] };

        var act = () => rig.Service.GetAsync(rig.SourceId, Guid.NewGuid(), CancellationToken.None);

        await act.Should().ThrowAsync<LogicalDeviceForbiddenException>();
        await rig.Store.DidNotReceive().ReadWithRevalidationAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private static void Set(DeviceModelJob job, string property, object? value)
        => typeof(DeviceModelJob).GetProperty(property)!.SetValue(job, value);

    private sealed class Rig
    {
        private readonly IDeviceModelRedescribeSourceResolver sources = Substitute.For<IDeviceModelRedescribeSourceResolver>();
        private readonly IPluginInstanceManager plugins = Substitute.For<IPluginInstanceManager>();
        private readonly ICurrentUserAccessor currentUser = Substitute.For<ICurrentUserAccessor>();
        private readonly IAuthorizationService authorization = Substitute.For<IAuthorizationService>();
        private readonly IInputPlugin plugin = Substitute.For<IInputPlugin>();
        private readonly Guid pluginInstanceId = Guid.NewGuid();
        private bool pluginRunsHere = true;
        private IReadOnlyCollection<string> permissions = [PermissionCodes.DevicesManage, PermissionCodes.DevicesView];
        private bool canView = true;
        private bool withinPatScope = true;
        private Guid? userId = Guid.NewGuid();

        public Rig(bool clustered = false, bool supportsRedescribe = true)
        {
            plugin.SupportsRedescribe.Returns(supportsRedescribe);
            sources.ResolveAsync(SourceId, Arg.Any<CancellationToken>())
                .Returns(new DeviceModelRedescribeSource(pluginInstanceId, "ext-1", DeviceId));
            Store.EnqueueRedescribeAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult(Job(DeviceModelJobStates.Queued)));
            Store.ReadWithRevalidationAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((DeviceModelJobRead?)null);
            Apply();
            Service = new DeviceRediscoveryService(sources, plugins, Store, currentUser, authorization,
                Options.Create(new DeviceModelOptions { RedescribeCallTimeout = TimeSpan.FromSeconds(45) }),
                Options.Create(new CoordinationOptions { Clustered = clustered ? true : null }),
                Options.Create(new ClusterOptions { LeaseTtl = TimeSpan.FromSeconds(20) }));
        }

        public Guid SourceId { get; } = Guid.NewGuid();
        public Guid DeviceId { get; } = Guid.NewGuid();
        public IDeviceModelJobStore Store { get; } = Substitute.For<IDeviceModelJobStore>();
        public DeviceRediscoveryService Service { get; }
        public Guid RequesterId => userId!.Value;
        public Guid? CurrentUserId { set { userId = value; Apply(); } }

        public bool PluginRunsHere { set { pluginRunsHere = value; Apply(); } }
        public IReadOnlyCollection<string> Permissions { set { permissions = value; Apply(); } }
        public bool CanView { set { canView = value; Apply(); } }
        public bool WithinPatScope { set { withinPatScope = value; Apply(); } }

        public DeviceModelJob Job(string state, string? reason = null, Guid? modelEventId = null, Guid? sourceId = null)
        {
            var job = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Redescribe, sourceId ?? SourceId, DeviceId, "{}", Guid.NewGuid(),
                null, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(2));
            Set(job, nameof(DeviceModelJob.State), state);
            Set(job, nameof(DeviceModelJob.ResultReason), reason);
            Set(job, nameof(DeviceModelJob.ModelEventId), modelEventId);
            return job;
        }

        public void StoreEnqueues(DeviceModelJob job)
            => Store.EnqueueRedescribeAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(job));

        public void StoreReads(params DeviceModelJobRead[] reads)
        {
            foreach (var read in reads)
                Store.ReadWithRevalidationAsync(read.Job.Id, Arg.Any<CancellationToken>()).Returns(read);
        }

        public Task NothingQueued() => Store.DidNotReceive().EnqueueRedescribeAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(),
            Arg.Any<Guid>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());

        private void Apply()
        {
            currentUser.UserId.Returns(userId);
            currentUser.Principal.Returns(new ClaimsPrincipal(new ClaimsIdentity()));
            plugins.GetInputPlugin(pluginInstanceId).Returns(pluginRunsHere ? plugin : null);
            authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(permissions);
            authorization.IsDeviceWithinPatScopeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(withinPatScope);
            authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(call => new EffectiveDeviceAccessResponse((Guid)call[1], canView, canView, "test", null));
        }
    }
}
