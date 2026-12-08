using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.PluginAbstractions.Devices;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class SceneDispatchScopes
{
    public static IServiceScopeFactory Over(
        IDeviceService deviceService,
        IPrivilegedDeviceCommandDispatcher privileged,
        ICommandAssignmentPreflight preflight) =>
        new ServiceCollection()
            .AddSingleton(deviceService)
            .AddSingleton(privileged)
            .AddSingleton(preflight)
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

    public static IDeviceService DeliveringDeviceService()
    {
        var deviceService = Substitute.For<IDeviceService>();
        deviceService
            .SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(call => Accepted(call.ArgAt<Guid>(1)));
        return deviceService;
    }

    public static IPrivilegedDeviceCommandDispatcher DeliveringPrivilegedDispatcher()
    {
        var privileged = Substitute.For<IPrivilegedDeviceCommandDispatcher>();
        privileged
            .SendCanonicalCommandBypassingAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Accepted(call.ArgAt<Guid>(1)));
        return privileged;
    }

    private static DeviceCommandResponse Accepted(Guid deviceId) => new(
        Guid.NewGuid(), deviceId, "canonical", nameof(CommandExecutionStatus.Accepted), null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
}
