using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Tests.Plugins.Workloads;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Core.HealthGate;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads.HealthGate;

internal static class ReeveGateCertifier
{
    public static WorkloadExtensions Extension(WorkloadProtocol protocol, string? apiSchema = null)
    {
        var reeve = new Dictionary<string, object>
        {
            ["protocol"] = new Dictionary<string, string>
            {
                ["version"] = protocol.Version,
                ["minSupported"] = protocol.MinSupported,
            },
        };
        if (apiSchema is not null)
        {
            reeve["apiSchema"] = apiSchema;
        }

        return new WorkloadExtensions
        {
            ByNamespace = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                [ReeveWorkloadExtension.ExtensionNamespace] = JsonSerializer.SerializeToElement(reeve),
            },
        };
    }

    public static async Task<RolloutEvidence> CertifyAsync(
        WorkloadSessionInfo session, HealthGateConfig config, DateTimeOffset now)
    {
        var store = new WorkloadPresenceStoreFake();
        await store.UpsertAsync(new WorkloadPresenceEntry(
            session.InstanceId,
            ReplicaId: "replica-test",
            session.SessionId,
            session.SpecHash,
            session.AppVersion,
            session.ApiSchema,
            session.Protocol.Version,
            session.Protocol.MinSupported,
            session.ConnectedAtUtc,
            session.LastActivityUtc,
            HeartbeatSeconds: HeartbeatPolicy.DefaultHeartbeatSeconds));
        IRolloutCertifier certifier = new PresenceRolloutCertifier(
            new WorkloadPresenceReader(store, NullLogger<WorkloadPresenceReader>.Instance));
        return await certifier.CertifyAsync(
            new RolloutCertificationRequest
            {
                InstanceId = session.InstanceId,
                ExpectedSpecHash = config.ExpectedSpecHash,
                ToVersion = config.ToVersion,
                CurrentExtensions = config.CurrentExtensions,
                CandidateExtensions = config.CandidateExtensions,
            },
            now);
    }
}
