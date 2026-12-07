using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Workloads.Extension;

public sealed record ReeveWorkloadAxes
{
    public required string? FromProtocolVersion { get; init; }
    public required string? FromProtocolMinSupported { get; init; }
    public required string ToProtocolVersion { get; init; }
    public required string ToProtocolMinSupported { get; init; }

    public required bool ProtocolFloorRaised { get; init; }

    public required bool ProtocolUnparseable { get; init; }

    public required string? FromApiSchema { get; init; }
    public required string? ToApiSchema { get; init; }

    public required bool ApiSchemaChanged { get; init; }

    public required bool ApiSchemaUnparseable { get; init; }

    public static ReeveWorkloadAxes Compute(WorkloadDiff workload)
    {
        ArgumentNullException.ThrowIfNull(workload);
        return Compute(workload.IsAdded, workload.FromExtensions, workload.ToExtensions, workload.PreviousUnreadable);
    }

    public static ReeveWorkloadAxes Compute(
        bool isAdded, WorkloadExtensions? fromExtensions, WorkloadExtensions? toExtensions, bool previousUnreadable)
    {
        var candidate = ReeveWorkloadExtension.Read(toExtensions);
        if (isAdded)
        {
            return new ReeveWorkloadAxes
            {
                FromProtocolVersion = null,
                FromProtocolMinSupported = null,
                ToProtocolVersion = candidate.Protocol.Version,
                ToProtocolMinSupported = candidate.Protocol.MinSupported,
                ProtocolFloorRaised = false,
                ProtocolUnparseable = false,
                FromApiSchema = null,
                ToApiSchema = candidate.ApiSchema,
                ApiSchemaChanged = false,
                ApiSchemaUnparseable = false,
            };
        }

        var previous = previousUnreadable ? ReeveWorkloadExtension.None : ReeveWorkloadExtension.Read(fromExtensions);
        var (floorRaised, protocolUnparseable) = ComputeProtocolFloor(previous.Protocol, candidate.Protocol);
        var (apiSchemaChanged, apiSchemaUnparseable) = ComputeApiSchema(previous.ApiSchema, candidate.ApiSchema);

        return new ReeveWorkloadAxes
        {
            FromProtocolVersion = previous.Protocol.Version,
            FromProtocolMinSupported = previous.Protocol.MinSupported,
            ToProtocolVersion = candidate.Protocol.Version,
            ToProtocolMinSupported = candidate.Protocol.MinSupported,
            ProtocolFloorRaised = floorRaised,
            ProtocolUnparseable = protocolUnparseable,
            FromApiSchema = previous.ApiSchema,
            ToApiSchema = candidate.ApiSchema,
            ApiSchemaChanged = apiSchemaChanged,
            ApiSchemaUnparseable = apiSchemaUnparseable,
        };
    }

    private static (bool Raised, bool Unparseable) ComputeProtocolFloor(WorkloadProtocol previous, WorkloadProtocol candidate)
    {
        if (!TryParseVersion(previous.Version, out var previousVersion)
            || !TryParseVersion(previous.MinSupported, out _)
            || !TryParseVersion(candidate.Version, out _)
            || !TryParseVersion(candidate.MinSupported, out var candidateMin))
        {
            return (Raised: false, Unparseable: true);
        }

        return (Raised: candidateMin > previousVersion, Unparseable: false);
    }

    private static (bool Changed, bool Unparseable) ComputeApiSchema(string? previous, string? candidate)
    {
        var previousDeclared = !string.IsNullOrWhiteSpace(previous);
        var candidateDeclared = !string.IsNullOrWhiteSpace(candidate);

        if ((previousDeclared && !TryParseVersion(previous, out _))
            || (candidateDeclared && !TryParseVersion(candidate, out _)))
        {
            return (Changed: false, Unparseable: true);
        }

        if (!previousDeclared || !candidateDeclared)
        {
            return (Changed: false, Unparseable: false);
        }

        return (Changed: !string.Equals(previous, candidate, StringComparison.Ordinal), Unparseable: false);
    }

    private static bool TryParseVersion(string? token, out int value)
        => int.TryParse(token, out value) && value >= 0;
}

public sealed record ReeveUpdateAxesRollup
{
    public bool AnyProtocolFloorRaised { get; init; }

    public bool AnyProtocolUnparseable { get; init; }

    public bool AnyApiSchemaChanged { get; init; }

    public bool AnyApiSchemaUnparseable { get; init; }

    public static ReeveUpdateAxesRollup Of(IEnumerable<ReeveWorkloadAxes> workloads)
    {
        ArgumentNullException.ThrowIfNull(workloads);
        var axes = workloads.ToList();
        return new ReeveUpdateAxesRollup
        {
            AnyProtocolFloorRaised = axes.Any(a => a.ProtocolFloorRaised),
            AnyProtocolUnparseable = axes.Any(a => a.ProtocolUnparseable),
            AnyApiSchemaChanged = axes.Any(a => a.ApiSchemaChanged),
            AnyApiSchemaUnparseable = axes.Any(a => a.ApiSchemaUnparseable),
        };
    }

    public bool RequiresApprove(bool anySecurityEscalation, bool anyAddedWorkloadRequiresApproval)
        => anySecurityEscalation
            || AnyProtocolFloorRaised
            || AnyProtocolUnparseable
            || AnyApiSchemaChanged
            || AnyApiSchemaUnparseable
            || anyAddedWorkloadRequiresApproval;
}
