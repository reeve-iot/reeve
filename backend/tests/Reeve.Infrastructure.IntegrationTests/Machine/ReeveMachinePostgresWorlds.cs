#pragma warning disable RWMACHINE001
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

internal sealed record SeededOwner(Guid UserId, string DatabaseName);

internal static class ReeveMachinePostgresWorlds
{
    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static SeededOwner SeedOwner(string databaseName, bool memberOfTheHousehold = true)
    {
        var db = TestDbContextFactory.Create(databaseName);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        if (memberOfTheHousehold)
        {
            db.UserRoles.Add(new UserRole(userId, SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
            db.SaveChanges();
        }

        return new SeededOwner(userId, databaseName);
    }

    public static async Task<Guid> SeedTriggerAsync(string databaseName, Guid ownerId)
    {
        var db = TestDbContextFactory.Create(databaseName, ensureFresh: false, ensureCreated: false);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Trigger host", null, "{}", null, null, true, ownerId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        var triggerId = Guid.NewGuid();
        await db.SeedWaitableTriggerAsync(workflow.Id, ownerId, triggerId);
        return triggerId;
    }

    public static Guid SeedLight(string databaseName, int brightness, Guid? roomId = null)
    {
        var db = TestDbContextFactory.Create(databaseName, ensureFresh: false, ensureCreated: false);
        var now = DateTimeOffset.UtcNow;
        var deviceId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var source = new DeviceSource(instanceId, $"ext-{deviceId:N}", nameof(DeviceType.Light), "1.0", now);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, nameof(DeviceType.Light), "Lamp", roomId: roomId, source, now));
        db.SaveChanges();

        var state = new LightDevice(deviceId, source.ExternalId, "Lamp", Online: true, LastUpdateUtc: now, IsOn: true, Brightness: brightness);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "light.isOn"),
            new CapabilityAvailability("light.brightness", CapabilityKind.Number, true, "light.brightness"),
        ]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id,
            JsonDocument.Parse("{}"),
            now,
            now,
            JsonSerializer.SerializeToDocument(state, state.GetType(), SinkOptions),
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        db.SaveChanges();
        return deviceId;
    }

    public static MachineWorld Build(
        SeededOwner owner, WorkflowDefinition graph, ReeveMachineEffects effects, ReeveMachineWorldOptions? options = null)
    {
        options ??= new();
        return ReeveMachineWorlds.Build(graph, effects, options with
        {
            Owner = owner.UserId,
            Mode = MachineLeafMode.Awaited,
            Configure = (services, built) =>
            {
                services.AddScoped(_ => TestDbContextFactory.Create(owner.DatabaseName, ensureFresh: false, ensureCreated: false));
                services.AddScoped<IAuthorizationService>(provider =>
                {
                    var db = provider.GetRequiredService<ReeveDbContext>();
                    return new AuthorizationService(db, HomeConfigs.Over(db), provider.GetRequiredService<ISystemClock>());
                });
                options.Configure?.Invoke(services, built);
            },
        });
    }
}
