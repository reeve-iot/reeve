using System;
using System.Collections.Generic;
using System.Threading;
using NSubstitute;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Update;

namespace Reeve.Infrastructure.Tests.Plugins;

internal static class ContainerUpdateFakes
{
    public static IWorkloadRequirementsService Requirements()
    {
        var requirements = Substitute.For<IWorkloadRequirementsService>();
        requirements.ForUpdateAsync(
                Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, string?>?>(),
                Arg.Any<IReadOnlyCollection<string>?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
            {
                After = new Dictionary<string, WorkloadPrivilegeRequirements>
                {
                    ["agent"] = new() { Kind = WorkloadKind.Service },
                },
                Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
                AddedWorkloadIds = [],
                RemovedWorkloadIds = [],
                Fingerprint = "requirements-fingerprint",
            }));
        return requirements;
    }

    public static IWorkloadUpdateInitiator StartingInitiator()
    {
        var initiator = Substitute.For<IWorkloadUpdateInitiator>();
        initiator.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => WorkloadUpdateInitiationResult.Started(call.Arg<WorkloadUpdateInitiationRequest>().IntentId!.Value));
        return initiator;
    }
}
