using Reeve.Contracts.Household;
using Reeve.Contracts.Devices;
using System.Text.Json;
using Reeve.Application.Automations;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations;

public static class ReevePortTypes
{
    private static readonly IReadOnlySet<WorkflowCapability> IdClaims =
        new HashSet<WorkflowCapability> { WorkflowCapability.Equatable, WorkflowCapability.JsonSerializable };

    private static readonly WorkflowLiteralForm IdLiteral = new(WorkflowLiteralKind.String, WorkflowLiteralFormat.Uuid);

    public static readonly WorkflowTypeRecord Device = IdRecord("Device", typeof(DeviceRef));
    public static readonly WorkflowTypeRecord Room = IdRecord("Room", typeof(RoomRef));
    public static readonly WorkflowTypeRecord Scene = IdRecord("Scene", typeof(Guid));

    public static IReadOnlyList<WorkflowTypeRecord> DeviceSubtypeRecords { get; } =
    [
        .. DeviceSubtypes.Types.Select(type => IdRecord(DeviceSubtypes.NameOf(type), typeof(DeviceRef)) with { WidensTo = [Device.Name] }),
    ];

    public static readonly WorkflowTypeConstructorRecord Property = new(PropertyTargets.ConstructorName, typeof(PropertyRef))
    {
        AllowedArguments = PropertyTargets.AllowedArguments,
        JsonTypeInfo = PropertyTargets.JsonTypeInfo,
        Literal = new WorkflowLiteralForm(WorkflowLiteralKind.Json),
        Claims = IdClaims,
    };

    public static IReadOnlyList<WorkflowTypeRecord> ChannelRecords { get; } =
    [
        .. PropertyTargets.ChannelAtoms.Select(atom => new WorkflowTypeRecord(atom.Name, typeof(PropertyRef))
        {
            JsonTypeInfo = PropertyTargets.JsonTypeInfo,
            Literal = Property.Literal,
            Claims = IdClaims,
            WidensTo = [PropertyTargets.PropertyTerm(PropertyTargets.BooleanTerm)],
        }),
    ];

    public static IReadOnlyList<WorkflowTypeRegistrationRecord> All { get; } = [Device, Room, Scene, .. DeviceSubtypeRecords, Property, .. ChannelRecords];

    private static WorkflowTypeRecord IdRecord(string name, Type clrType) => new(name, clrType)
    {
        JsonTypeInfo = JsonSerializerOptions.Default.GetTypeInfo(clrType),
        Literal = IdLiteral,
        Claims = IdClaims,
    };
}
