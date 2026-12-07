using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

public sealed record SessionCertificationRequest
{
    public required Guid InstanceId { get; init; }

    public required string ExpectedSpecHash { get; init; }

    public string? ToVersion { get; init; }

    public string? OutgoingSpecHash { get; init; }

    public required WorkloadExtensions CurrentExtensions { get; init; }

    public required WorkloadExtensions CandidateExtensions { get; init; }
}

public sealed record SessionIdentityExpectation
{
    public required string ExpectedSpecHash { get; init; }

    public string? ToVersion { get; init; }

    public string? OutgoingSpecHash { get; init; }

    public required WorkloadProtocol CurrentProtocol { get; init; }

    public required WorkloadProtocol CandidateProtocol { get; init; }

    public string? ExpectedApiSchema { get; init; }

    public static SessionIdentityExpectation From(SessionCertificationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var current = ReeveWorkloadExtension.Read(request.CurrentExtensions);
        var candidate = ReeveWorkloadExtension.Read(request.CandidateExtensions);
        return new SessionIdentityExpectation
        {
            ExpectedSpecHash = request.ExpectedSpecHash,
            ToVersion = request.ToVersion,
            OutgoingSpecHash = request.OutgoingSpecHash,
            CurrentProtocol = current.Protocol,
            CandidateProtocol = candidate.Protocol,
            ExpectedApiSchema = candidate.ApiSchema,
        };
    }
}

public static class SessionIdentityFailures
{
    public const string SpecHashMismatch = "SpecHashMismatch";

    public const string AppVersionMismatch = "AppVersionMismatch";

    public const string ApiSchemaMismatch = "ApiSchemaMismatch";

    public const string ProtocolIncompatible = "ProtocolIncompatible";
}

public sealed record SessionCandidate
{
    public required DateTimeOffset ObservedSinceUtc { get; init; }

    public bool Stale { get; init; }

    public string? IdentityFailure { get; init; }

    public string? Detail { get; init; }

    public bool IsOutgoing { get; init; }
}

public readonly record struct SessionEvidence
{
    public enum Kind
    {
        Unavailable = 0,
        NoCandidate = 1,
        Candidate = 2,
    }

    private SessionEvidence(Kind evidence, SessionCandidate? candidate)
    {
        Evidence = evidence;
        Candidate = candidate;
    }

    public Kind Evidence { get; }

    public SessionCandidate? Candidate { get; }

    public static readonly SessionEvidence Unavailable = new(Kind.Unavailable, null);

    public static readonly SessionEvidence NoCandidate = new(Kind.NoCandidate, null);

    public static SessionEvidence From(SessionCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return new SessionEvidence(Kind.Candidate, candidate);
    }
}

public static class RolloutCertification
{
    public static SessionCandidate Certify(
        WorkloadPresenceEntry session, SessionIdentityExpectation expected, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(expected);

        var candidate = new SessionCandidate
        {
            ObservedSinceUtc = session.ConnectedAtUtc,
            Stale = HeartbeatPolicy.IsTimedOut(session.LastHeartbeatUtc, nowUtc, session.HeartbeatSeconds),
        };

        if (!string.Equals(session.SpecHash, expected.ExpectedSpecHash, StringComparison.Ordinal))
        {
            if (expected.OutgoingSpecHash is { Length: > 0 } outgoing
                && string.Equals(session.SpecHash, outgoing, StringComparison.Ordinal))
            {
                return candidate with { IsOutgoing = true };
            }

            return candidate with
            {
                IdentityFailure = SessionIdentityFailures.SpecHashMismatch,
                Detail = $"HELLO specHash '{session.SpecHash}' != applied '{expected.ExpectedSpecHash}'",
            };
        }

        if (expected.ToVersion is { } toVersion
            && !string.Equals(session.AppVersion, toVersion, StringComparison.Ordinal))
        {
            return candidate with
            {
                IdentityFailure = SessionIdentityFailures.AppVersionMismatch,
                Detail = $"HELLO appVersion '{session.AppVersion}' != ToVersion '{toVersion}'",
            };
        }

        if (expected.ExpectedApiSchema is { } expectedApiSchema
            && !string.Equals(session.ApiSchema, expectedApiSchema, StringComparison.Ordinal))
        {
            return candidate with
            {
                IdentityFailure = SessionIdentityFailures.ApiSchemaMismatch,
                Detail = $"HELLO apiSchema '{session.ApiSchema ?? "<none>"}' != the module's declared pair "
                    + $"contract '{expectedApiSchema}' (mixed pair — module and sidecar speak different dialects)",
            };
        }

        var sessionProtocol = new ProtocolRange(session.ProtocolVersion, session.ProtocolMinSupported);
        var compatibleWithN = WorkloadProtocolPolicy.IsCompatible(Range(expected.CurrentProtocol), sessionProtocol);
        var compatibleWithNPlus1 =
            WorkloadProtocolPolicy.IsCompatible(Range(expected.CandidateProtocol), sessionProtocol);
        if (!compatibleWithN || !compatibleWithNPlus1)
        {
            return candidate with
            {
                IdentityFailure = SessionIdentityFailures.ProtocolIncompatible,
                Detail = $"sidecar protocol [{session.ProtocolVersion}..{session.ProtocolMinSupported}] not compatible with "
                    + $"module N {Describe(expected.CurrentProtocol)} (ok={compatibleWithN}) and/or "
                    + $"module N+1 {Describe(expected.CandidateProtocol)} (ok={compatibleWithNPlus1})",
            };
        }

        return candidate;
    }

    private static ProtocolRange Range(WorkloadProtocol protocol) => new(protocol.Version, protocol.MinSupported);

    private static string Describe(WorkloadProtocol protocol) => $"[{protocol.Version}..{protocol.MinSupported}]";
}
