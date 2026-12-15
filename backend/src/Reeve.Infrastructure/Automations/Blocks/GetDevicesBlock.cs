using Reeve.Contracts.Household;
using Reeve.Contracts.Devices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class GetDevicesBlockException : Exception
{
    public GetDevicesBlockException(string message) : base(message) { }
    public GetDevicesBlockException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed class GetDevicesBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var db = context.Services.GetRequiredService<ReeveDbContext>();
        var accessible = await context.Services.GetRequiredService<IAuthorizationService>()
            .GetAccessibleDevicesFilterAsync(context.UserId, cancellationToken);
        var query = db.LogicalDevices.AsNoTracking().Where(accessible);

        if (inputs.TryGetValue("Room", out var roomObj) && roomObj != null)
        {
            if (roomObj is not RoomRef room)
            {
                throw new GetDevicesBlockException(
                    $"'Room' filter value of type {roomObj.GetType().Name} is not a Room.");
            }

            query = query.Where(d => d.RoomId == room.Id);
        }

        if (inputs.TryGetValue("DeviceType", out var deviceTypeObj) && deviceTypeObj != null)
        {
            if (deviceTypeObj is not string deviceType)
            {
                throw new GetDevicesBlockException(
                    $"'DeviceType' filter value '{deviceTypeObj}' (type {deviceTypeObj.GetType().Name}) is not a string.");
            }

            query = query.Where(d => d.DeviceType == deviceType);
        }

        var devices = await query
            .Select(d => new DeviceRef(d.Id))
            .ToListAsync(cancellationToken);

        return new Dictionary<string, object?>
        {
            ["Devices"] = devices
        };
    }
}

public sealed class GetDevicesBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "GetDevices";
    public string DisplayName => "Get Devices";
    public string Description => "Retrieves a list of devices based on filters.";
    public string Category => "Devices";
    public bool IsIdempotent => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => new[]
    {
        new BlockPortDefinition("Room", "Room", ReevePorts.Room, false),
        new BlockPortDefinition("DeviceType", "Device Type", PortValueType.String, false, Enum.GetNames<DeviceType>())
    };

    public IReadOnlyCollection<BlockPortDefinition> Outputs => new[]
    {
        new BlockPortDefinition("Devices", "Devices", ReevePorts.Devices, true)
    };

    public IWorkflowBlockPlugin Create() => new GetDevicesBlock();
}

public sealed class GetRoomsBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var db = context.Services.GetRequiredService<ReeveDbContext>();
        var rooms = await db.Rooms
            .AsNoTracking()
            .OrderBy(r => r.SortOrder)
            .Select(r => new RoomRef(r.Id))
            .ToListAsync(cancellationToken);

        return new Dictionary<string, object?>
        {
            ["Rooms"] = rooms
        };
    }
}

public sealed class GetRoomsBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "GetRooms";
    public string DisplayName => "Get Rooms";
    public string Description => "Retrieves a list of all rooms.";
    public string Category => "Household";
    public bool IsIdempotent => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => new[]
    {
        new BlockPortDefinition("Rooms", "Rooms", ReevePorts.Rooms, true)
    };

    public IWorkflowBlockPlugin Create() => new GetRoomsBlock();
}
