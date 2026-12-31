using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class TestSessionLoss
{
    public static SessionLossReader None()
        => new(
            Substitute.For<IAdapterSessionPresence>(),
            new SettableConfigView<DeploymentState>(DeploymentStates.Of()),
            NullLogger<SessionLossReader>.Instance);
}
