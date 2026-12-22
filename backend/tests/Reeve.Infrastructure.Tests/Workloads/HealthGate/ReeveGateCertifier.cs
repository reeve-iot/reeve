using System.Text.Json;
using Reeve.Infrastructure.Tests.Workloads.Gateway.Sessions;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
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
        var sessions = new SessionRegistryFake();
        sessions.Put(session);
        IRolloutCertifier certifier = new PresenceRolloutCertifier(new WorkloadPresenceReader(sessions));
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
