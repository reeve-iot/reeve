using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class TestSessionLoss
{
    public static SessionLossReader None()
        => new(Substitute.For<IAdapterSessionPresence>(), NullLogger<SessionLossReader>.Instance);
}
