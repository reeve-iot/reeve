using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using System.Text.Json;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class SettleScanQueueTests
{
    private static readonly CapabilityAvailabilityDescriptor Light = new(DeviceType.Light,
        [new CapabilityAvailability("light.state", CapabilityKind.Toggle, false, "State")]);

    [Fact]
    public async Task Unchanged_discovery_with_a_settleable_warning_queues_one_settle_row()
    {
        var world = await World.SeedAsync(nameof(Unchanged_discovery_with_a_settleable_warning_queues_one_settle_row),
            [Typed("a", Light)], FindingSeverity.Warning, DeviceModelFindingCodes.ChannelMissing);

        var first = await world.ReportAsync(world.Sources[0], ModelChangeOrigin.Discovery);
        await world.ReportAsync(world.Sources[0], ModelChangeOrigin.Discovery);

        first.Kind.Should().Be(ModelChangePathKind.Unchanged);
        (await world.SettleRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Unchanged_discovery_queues_nothing_without_a_settleable_warning()
    {
        var none = await World.SeedAsync(nameof(Unchanged_discovery_queues_nothing_without_a_settleable_warning) + "-none",
            [Typed("a", Light)], null, null);
        var labelsOnly = await World.SeedAsync(nameof(Unchanged_discovery_queues_nothing_without_a_settleable_warning) + "-labels",
            [Typed("a", Light)], FindingSeverity.Warning, DeviceModelFindingCodes.ChannelLabelsOrphaned);
        var errorOnly = await World.SeedAsync(nameof(Unchanged_discovery_queues_nothing_without_a_settleable_warning) + "-error",
            [Typed("a", Light)], FindingSeverity.Error, DeviceModelFindingCodes.ChannelMissing);

        foreach (var world in new[] { none, labelsOnly, errorOnly })
        {
            await world.ReportAsync(world.Sources[0], ModelChangeOrigin.Discovery);
            (await world.SettleRowsAsync()).Should().Be(0);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Two_sources_with_descriptors_queue_one_row_from_either_source(int reporter)
    {
        var world = await World.SeedAsync($"{nameof(Two_sources_with_descriptors_queue_one_row_from_either_source)}{reporter}",
            [Typed("a", Light), Typed("b", Light)], FindingSeverity.Warning, DeviceModelFindingCodes.ChannelMissing);

        await world.ReportAsync(world.Sources[reporter], ModelChangeOrigin.Discovery);

        (await world.SettleRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_second_report_while_a_settle_row_is_queued_adds_no_row()
    {
        var world = await World.SeedAsync(nameof(A_second_report_while_a_settle_row_is_queued_adds_no_row),
            [Typed("a", Light), Typed("b", Light)], FindingSeverity.Warning, DeviceModelFindingCodes.ChannelMissing);

        await world.ReportAsync(world.Sources[1], ModelChangeOrigin.Discovery);
        await world.ReportAsync(world.Sources[0], ModelChangeOrigin.Discovery);

        (await world.SettleRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_cleared_warning_queues_nothing()
    {
        var world = await World.SeedAsync(nameof(A_cleared_warning_queues_nothing),
            [Typed("a", Light)], FindingSeverity.Warning, DeviceModelFindingCodes.ChannelMissing, cleared: true);

        await world.ReportAsync(world.Sources[0], ModelChangeOrigin.Discovery);

        (await world.SettleRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task The_worker_is_woken_after_commit_only_when_a_settle_row_was_queued()
    {
        var warned = await World.SeedAsync($"{nameof(The_worker_is_woken_after_commit_only_when_a_settle_row_was_queued)}-warned",
            [Typed("a", Light)], FindingSeverity.Warning, DeviceModelFindingCodes.ChannelMissing);
        var clean = await World.SeedAsync($"{nameof(The_worker_is_woken_after_commit_only_when_a_settle_row_was_queued)}-clean",
            [Typed("a", Light)], null, null);
        var rowsVisibleAtPulse = new List<int>();
        var warnedSignal = new CountingSignal(() => rowsVisibleAtPulse.Add(warned.SettleRowsAsync().GetAwaiter().GetResult()));
        var cleanSignal = new CountingSignal(() => { });

        await warned.ReportAsync(warned.Sources[0], ModelChangeOrigin.Discovery, signal: warnedSignal);
        await clean.ReportAsync(clean.Sources[0], ModelChangeOrigin.Discovery, signal: cleanSignal);

        warnedSignal.Pulses.Should().Be(1);
        rowsVisibleAtPulse.Should().Equal(1);
        cleanSignal.Pulses.Should().Be(0);
    }

    [Fact]
    public async Task A_failure_after_the_enqueue_rolls_the_settle_row_back_with_the_job_transition()
    {
        var jobId = Guid.NewGuid();
        var world = await World.SeedAsync(nameof(A_failure_after_the_enqueue_rolls_the_settle_row_back_with_the_job_transition),
            [Typed("a", Light)], FindingSeverity.Warning, DeviceModelFindingCodes.ChannelMissing, redescribeJobId: jobId);

        var act = () => world.RedescribeAsync(world.Sources[0], jobId, failCompletion: true);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("completion failed");
        (await world.SettleRowsAsync()).Should().Be(0);
        await using var verify = await world.OpenAsync();
        (await verify.DeviceModelJobs.AsNoTracking().SingleAsync(job => job.Id == jobId)).State
            .Should().Be(DeviceModelJobStates.Queued);
    }

    [Fact]
    public async Task A_collapse_request_with_nothing_left_to_replace_still_queues_the_settle_row()
    {
        var world = await World.SeedAsync(nameof(A_collapse_request_with_nothing_left_to_replace_still_queues_the_settle_row),
            [Typed("a", Light)], FindingSeverity.Warning, DeviceModelFindingCodes.ChannelMissing);
        await using var db = await world.OpenAsync();
        var signal = new DeviceModelJobSignal();
        var collapse = new CollapseRequest(world.PluginId, world.ExternalIds[0], [], ["already-gone"]);

        var result = await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyCollapsingAsync(world.Sources[0], ModelChangeOrigin.Discovery, await world.StoredAsync(world.Sources[0]), collapse, null,
                CancellationToken.None);

        result.Collapse.Should().BeNull();
        (await world.SettleRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_source_awaiting_description_holds_the_settle_back()
    {
        var world = await World.SeedAsync(nameof(A_source_awaiting_description_holds_the_settle_back),
            [Typed("a", Light), Typed("b", null)], FindingSeverity.Warning, DeviceModelFindingCodes.ChannelMissing);

        var result = await world.ReportAsync(world.Sources[0], ModelChangeOrigin.Discovery);

        result.Kind.Should().Be(ModelChangePathKind.Unchanged);
        (await world.SettleRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_unknown_source_beside_the_typed_one_does_not_hold_the_settle_back()
    {
        var world = await World.SeedAsync(nameof(An_unknown_source_beside_the_typed_one_does_not_hold_the_settle_back),
            [Typed("a", Light), new SeedSource("b", "Unknown", null)], FindingSeverity.Warning, DeviceModelFindingCodes.ChannelMissing);

        await world.ReportAsync(world.Sources[0], ModelChangeOrigin.Discovery);

        (await world.SettleRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_canonically_equal_capabilities_changed_report_queues_nothing()
    {
        var world = await World.SeedAsync(nameof(A_canonically_equal_capabilities_changed_report_queues_nothing),
            [Typed("a", Light)], FindingSeverity.Warning, DeviceModelFindingCodes.ChannelMissing);

        var result = await world.ReportAsync(world.Sources[0], ModelChangeOrigin.CapabilitiesChanged);

        result.Kind.Should().Be(ModelChangePathKind.Unchanged);
        (await world.SettleRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_unchanged_redescribe_reads_unchanged_and_queues_the_settle_row()
    {
        var jobId = Guid.NewGuid();
        var world = await World.SeedAsync(nameof(An_unchanged_redescribe_reads_unchanged_and_queues_the_settle_row),
            [Typed("a", Light)], FindingSeverity.Warning, DeviceModelFindingCodes.ChannelMissing, redescribeJobId: jobId);

        var result = await world.RedescribeAsync(world.Sources[0], jobId);

        result.EventId.Should().BeNull();
        await using var verify = await world.OpenAsync();
        (await verify.DeviceModelJobs.AsNoTracking().SingleAsync(job => job.Id == jobId)).State
            .Should().Be(DeviceModelJobStates.Unchanged);
        (await world.SettleRowsAsync()).Should().Be(1);
    }

    private sealed class CountingSignal(Action onPulse) : IDeviceModelJobSignal
    {
        public int Pulses { get; private set; }

        public void Pulse()
        {
            Pulses++;
            onPulse();
        }

        public Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static SeedSource Typed(string id, CapabilityAvailabilityDescriptor? descriptor) => new(id, "Light", descriptor);

    private sealed record SeedSource(string ExternalId, string DeviceType, CapabilityAvailabilityDescriptor? Descriptor);

    private sealed class World
    {
        private readonly string name;
        public Guid DeviceId { get; private init; }
        public Guid PluginId { get; private init; }
        public IReadOnlyList<string> ExternalIds { get; private init; } = [];
        public IReadOnlyList<Guid> Sources { get; private init; } = [];

        private World(string name) => this.name = name;

        public static async Task<World> SeedAsync(string testName, SeedSource[] sources, FindingSeverity? severity, string? code,
            Guid? redescribeJobId = null, bool cleared = false)
        {
            var name = $"{testName}-{Guid.NewGuid():N}";
            var pluginId = Guid.NewGuid();
            var deviceId = Guid.NewGuid();
            await using var seed = await TestDbContextFactory.CreateAsync(name);
            seed.SeedPluginInstance(pluginId);
            var rows = sources.Select(item => new DeviceSource(pluginId, $"{item.ExternalId}-{name}", item.DeviceType, null, DateTimeOffset.UtcNow)).ToList();
            var device = new LogicalDevice(deviceId, sources[0].DeviceType, "Test", null, rows[0], DateTimeOffset.UtcNow);
            foreach (var extra in rows.Skip(1)) device.AttachSource(extra, DateTimeOffset.UtcNow);
            seed.LogicalDevices.Add(device);
            for (var i = 0; i < rows.Count; i++)
                if (sources[i].Descriptor is { } descriptor)
                    seed.DeviceCurrentStates.Add(new DeviceCurrentState(rows[i].Id, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                        capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
            if (severity is { } level)
                seed.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), deviceId, "automation", Guid.NewGuid(),
                    "trigger:1", code!, "lost", level, null, DateTimeOffset.UtcNow));
            if (cleared) seed.DeviceModelFindings.Local.Single().Clear(DateTimeOffset.UtcNow);
            if (redescribeJobId is { } jobId)
                seed.DeviceModelJobs.Add(new DeviceModelJob(jobId, DeviceModelJobKinds.Redescribe, rows[0].Id, deviceId, "{}",
                    Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(2)));
            await seed.SaveChangesAsync();
            return new World(name)
            {
                DeviceId = deviceId, PluginId = pluginId, Sources = rows.Select(row => row.Id).ToList(),
                ExternalIds = rows.Select(row => row.ExternalId).ToList(),
            };
        }

        public Task<ReeveDbContext> OpenAsync() => TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);

        public async Task<DeviceModelGateResult> ReportAsync(Guid sourceId, ModelChangeOrigin origin, IDeviceModelJobSignal? signal = null)
        {
            await using var db = await OpenAsync();
            signal ??= new DeviceModelJobSignal();
            return await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
                .ApplyAsync(sourceId, origin, await StoredAsync(sourceId), CancellationToken.None);
        }

        public async Task<DeviceModelGateResult> RedescribeAsync(Guid sourceId, Guid jobId, bool failCompletion = false)
        {
            await using var db = await OpenAsync();
            var signal = new DeviceModelJobSignal();
            IDeviceModelJobStore jobs = new EfDeviceModelJobStore(db, signal, TimeProvider.System);
            if (failCompletion)
            {
                var real = jobs;
                jobs = Substitute.For<IDeviceModelJobStore>();
                jobs.EnqueueSettleInTransactionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(call => real.EnqueueSettleInTransactionAsync(call.Arg<Guid>(), call.Arg<CancellationToken>()));
                jobs.TryCompleteRedescribeAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
                    .Returns<Task<bool>>(_ => throw new InvalidOperationException("completion failed"));
            }
            return await GateTestKit.Gate(db, jobs, signal)
                .ApplyRedescribeAsync(sourceId, await StoredAsync(sourceId), jobId, CancellationToken.None);
        }

        public async Task<int> SettleRowsAsync()
        {
            await using var db = await OpenAsync();
            return await db.DeviceModelJobs.AsNoTracking().CountAsync(job => job.DeviceId == DeviceId
                && job.Kind == DeviceModelJobKinds.Settle && job.State == DeviceModelJobStates.Queued);
        }

        public async Task<CapabilityAvailabilityDescriptor> StoredAsync(Guid sourceId)
        {
            await using var db = await OpenAsync();
            var json = await db.DeviceCurrentStates.AsNoTracking().Where(state => state.DeviceSourceId == sourceId)
                .Select(state => state.CapabilityDescriptorJson).SingleOrDefaultAsync();
            return CapabilityAvailabilityDescriptorDeserializer.DeserializeLenient(json) ?? Light;
        }
    }
}
