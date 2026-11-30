using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelReportToAutomationTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed record Seeded(string Name, Guid DeviceId, Guid SourceId, Guid AutomationId, Guid? SecondSourceId = null);

    [Fact]
    public async Task A_report_that_drops_a_capability_disables_the_automation_using_it_once_the_worker_scanned()
    {
        var seeded = await SeedAsync(nameof(A_report_that_drops_a_capability_disables_the_automation_using_it_once_the_worker_scanned),
            "light.brightness");

        await ReportAsync(seeded, Descriptor(DeviceType.Light, "light.isOn"));
        await using (var before = Open(seeded))
            (await before.Automations.AsNoTracking().SingleAsync(item => item.Id == seeded.AutomationId)).ModelDisabledAtUtc
                .Should().BeNull("the report only queued the scan");
        await DrainWorkerAsync(seeded);

        await using var db = Open(seeded);
        var automation = await db.Automations.AsNoTracking().SingleAsync(item => item.Id == seeded.AutomationId);
        automation.IsEnabled.Should().BeFalse();
        automation.ModelDisabledAtUtc.Should().NotBeNull();
        var open = await db.DeviceModelFindings.AsNoTracking().Where(item => item.ClearedAtUtc == null).ToListAsync();
        open.Should().ContainSingle();
        open[0].DeviceId.Should().Be(seeded.DeviceId);
        open[0].ObjectId.Should().Be(seeded.AutomationId);
        open[0].Severity.Should().Be(FindingSeverity.Error);
        open[0].Code.Should().Be("device.capability.missing");
        (await db.DeviceModelJobs.AsNoTracking().Where(item => item.DeviceId == seeded.DeviceId).ToListAsync())
            .Should().NotBeEmpty().And.OnlyContain(item => item.State == DeviceModelJobStates.Done);
    }

    [Fact]
    public async Task A_source_returning_to_its_retired_device_clears_the_replaced_finding_and_resumes_the_automation()
    {
        var seeded = await SeedAsync(nameof(A_source_returning_to_its_retired_device_clears_the_replaced_finding_and_resumes_the_automation),
            "light.isOn");

        await ReportAsync(seeded, Descriptor(DeviceType.Switch, "switch.state"));
        await DrainWorkerAsync(seeded);
        await using (var retired = Open(seeded))
        {
            (await retired.LogicalDevices.AsNoTracking().SingleAsync(item => item.Id == seeded.DeviceId)).RetiredAtUtc.Should().NotBeNull();
            (await retired.DeviceModelFindings.AsNoTracking().Where(item => item.ClearedAtUtc == null).ToListAsync())
                .Should().ContainSingle(item => item.Code == "device.replaced" && item.DeviceId == seeded.DeviceId);
            (await retired.Automations.AsNoTracking().SingleAsync(item => item.Id == seeded.AutomationId)).ModelDisabledAtUtc.Should().NotBeNull();
        }

        await ReportAsync(seeded, Descriptor(DeviceType.Light, "light.isOn"));
        await DrainWorkerAsync(seeded);

        await using var db = Open(seeded);
        (await db.LogicalDevices.AsNoTracking().SingleAsync(item => item.Id == seeded.DeviceId)).RetiredAtUtc.Should().BeNull();
        (await db.DeviceModelFindings.AsNoTracking().Where(item => item.ClearedAtUtc == null).ToListAsync()).Should().BeEmpty();
        var released = await db.Automations.AsNoTracking().SingleAsync(item => item.Id == seeded.AutomationId);
        released.ModelDisabledAtUtc.Should().BeNull();
        released.IsEnabled.Should().BeTrue("the worker's scan cleared the last error of an automation the model switched off");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_settle_row_turns_a_passthrough_warning_no_source_resolves_into_an_error_and_disables_the_automation(bool twoSources)
    {
        var seeded = await SeedAsync($"settle-{twoSources}", "light.brightness", storedKeys: ["light.isOn"],
            secondSourceKeys: twoSources ? ["light.isOn"] : null);

        await EnqueueAsync(seeded, store => store.EnqueueRevalidateAsync(seeded.DeviceId, null, null, CancellationToken.None));
        await DrainWorkerAsync(seeded);
        await using (var warned = Open(seeded))
        {
            (await warned.DeviceModelFindings.AsNoTracking().Where(item => item.ClearedAtUtc == null).ToListAsync())
                .Should().ContainSingle().Which.Severity.Should().Be(FindingSeverity.Warning);
            (await warned.Automations.AsNoTracking().SingleAsync()).ModelDisabledAtUtc.Should().BeNull("a warning disables nothing");
        }

        await EnqueueAsync(seeded, store => store.EnqueueSettleAsync(seeded.DeviceId, CancellationToken.None));
        await DrainWorkerAsync(seeded);

        await using var db = Open(seeded);
        var open = await db.DeviceModelFindings.AsNoTracking().Where(item => item.ClearedAtUtc == null).ToListAsync();
        open.Should().ContainSingle().Which.Should().Match<DeviceModelFinding>(item =>
            item.Severity == FindingSeverity.Error && item.ObjectId == seeded.AutomationId && item.Code == "device.capability.missing");
        var automation = await db.Automations.AsNoTracking().SingleAsync();
        automation.IsEnabled.Should().BeFalse();
        automation.ModelDisabledAtUtc.Should().NotBeNull();
        (await db.DeviceModelJobs.AsNoTracking().ToListAsync()).Should().NotBeEmpty().And.OnlyContain(item => item.State == DeviceModelJobStates.Done);
    }

    [Fact]
    public async Task A_settle_row_gives_nothing_for_a_reference_another_source_still_declares()
    {
        var seeded = await SeedAsync(nameof(A_settle_row_gives_nothing_for_a_reference_another_source_still_declares),
            "light.brightness", storedKeys: ["light.isOn"], secondSourceKeys: ["light.isOn"]);
        await EnqueueAsync(seeded, store => store.EnqueueRevalidateAsync(seeded.DeviceId, null, null, CancellationToken.None));
        await DrainWorkerAsync(seeded);
        await SetDescriptorAsync(seeded, seeded.SecondSourceId!.Value, Descriptor(DeviceType.Light, "light.isOn", "light.brightness"));

        await EnqueueAsync(seeded, store => store.EnqueueSettleAsync(seeded.DeviceId, CancellationToken.None));
        await DrainWorkerAsync(seeded);

        await using var db = Open(seeded);
        (await db.DeviceModelFindings.AsNoTracking().Where(item => item.ClearedAtUtc == null).ToListAsync()).Should().BeEmpty();
        var automation = await db.Automations.AsNoTracking().SingleAsync();
        automation.IsEnabled.Should().BeTrue();
        automation.ModelDisabledAtUtc.Should().BeNull();
    }

    private static async Task EnqueueAsync(Seeded seeded, Func<EfDeviceModelJobStore, Task> enqueue)
    {
        await using var db = Open(seeded);
        await enqueue(new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System));
    }

    private static async Task SetDescriptorAsync(Seeded seeded, Guid sourceId, CapabilityAvailabilityDescriptor descriptor)
    {
        await using var db = Open(seeded);
        db.DeviceCurrentStates.RemoveRange(await db.DeviceCurrentStates.Where(item => item.DeviceSourceId == sourceId).ToListAsync());
        await db.SaveChangesAsync();
        db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, null, Now, Now, capabilityDescriptorJson:
            JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();
    }

    private static ReeveDbContext Open(Seeded seeded) => TestDbContextFactory.Create(seeded.Name, ensureFresh: false);

    private static async Task ReportAsync(Seeded seeded, CapabilityAvailabilityDescriptor incoming)
    {
        await using var db = Open(seeded);
        var signal = new DeviceModelJobSignal();
        await GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal)
            .ApplyAsync(seeded.SourceId, ModelChangeOrigin.Discovery, incoming, CancellationToken.None);
    }

    private static async Task DrainWorkerAsync(Seeded seeded)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => Open(seeded));
        services.AddSingleton<IDeviceModelJobSignal>(new DeviceModelJobSignal());
        services.AddScoped<IDeviceModelJobStore, EfDeviceModelJobStore>();
        services.AddScoped<IDeviceModelFindingStore, EfDeviceModelFindingStore>();
        services.AddScoped<IDeviceReferenceSource, AutomationTriggerReferenceSource>();
        services.AddSingleton(clock);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Substitute.For<IAutomationTriggerReloader>());
        services.AddSingleton(Substitute.For<IDeviceModelFindingDeltaNotifier>());
        services.AddSingleton(Substitute.For<IDeviceModelAlerts>());
        services.AddSingleton(Substitute.For<IDeviceModelRedescribeHandler>());
        services.AddScoped<IDeviceModelRevalidator, DeviceModelRevalidator>();
        await using var provider = services.BuildServiceProvider();
        var worker = new DeviceModelJobWorker(provider.GetRequiredService<IServiceScopeFactory>(), new DeviceModelJobSignal(),
            Options.Create(new CoordinationOptions()), Options.Create(new DeviceModelOptions()), NullLogger<DeviceModelJobWorker>.Instance, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), new Reeve.Tests.Shared.TestTriggerSync.SettablePhase());

        for (var turn = 0; turn < 20 && await worker.RunOneAsync(CancellationToken.None); turn++) { }
    }

    private static async Task<Seeded> SeedAsync(string testName, string triggerKey, string[]? storedKeys = null,
        string[]? secondSourceKeys = null)
    {
        var name = $"{testName}-{Guid.NewGuid():N}";
        var pluginId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await using var db = await TestDbContextFactory.CreateAsync(name);
        db.SeedPluginInstance(pluginId);
        await db.SeedUserAsync(userId);
        var source = new DeviceSource(pluginId, name, "Light", null, Now);
        var deviceId = Guid.NewGuid();
        var device = new LogicalDevice(deviceId, "Light", "Lamp", null, source, Now);
        db.LogicalDevices.Add(device);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, Now, Now, capabilityDescriptorJson:
            JsonSerializer.SerializeToDocument(Descriptor(DeviceType.Light, storedKeys ?? ["light.isOn", "light.brightness"]), CapabilityDescriptorSerialization.Options)));
        DeviceSource? second = null;
        if (secondSourceKeys is not null)
        {
            second = new DeviceSource(pluginId, name + "-b", "Light", null, Now);
            device.AttachSource(second, Now);
            db.DeviceCurrentStates.Add(new DeviceCurrentState(second.Id, null, Now, Now, capabilityDescriptorJson:
                JsonSerializer.SerializeToDocument(Descriptor(DeviceType.Light, secondSourceKeys), CapabilityDescriptorSerialization.Options)));
        }
        var workflow = SeededWorkflow.New(Guid.NewGuid(), $"WF-{Guid.NewGuid():N}", null, "{}", null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), $"Auto-{Guid.NewGuid():N}", null, workflow.Id, null, true, false, userId, Now);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, "StateChange",
            JsonSerializer.Serialize(new { deviceId, canonicalCapabilityKey = triggerKey }), true, Now));
        await db.SaveChangesAsync();
        return new Seeded(name, deviceId, source.Id, automation.Id, second?.Id);
    }

    private static CapabilityAvailabilityDescriptor Descriptor(DeviceType type, params string[] keys) =>
        new(type, keys.Select(key => new CapabilityAvailability(key,
            key == "light.brightness" ? CapabilityKind.Number : CapabilityKind.Toggle, true, key)).ToArray());
}
