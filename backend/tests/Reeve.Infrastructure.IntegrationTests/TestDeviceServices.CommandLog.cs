using Reeve.Infrastructure.Devices.CommandLog;
using Reeve.Infrastructure.IntegrationTests;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Tests.Shared;

internal static partial class TestDeviceServices
{
    private static partial CommandLogWriter DefaultCommandLog(ReeveDbContext db) => TestCommandLogs.For(db);
}
