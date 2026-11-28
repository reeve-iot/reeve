using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices;

internal static class ChannelDescriptorStartupCheck
{
    internal static async Task RunAsync(
        ReeveDbContext dbContext,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var rows = dbContext.DeviceCurrentStates
            .AsNoTracking()
            .Where(state => state.TypedStateJson != null || state.CapabilityDescriptorJson != null)
            .Select(state => new { state.DeviceSourceId, state.TypedStateJson, state.CapabilityDescriptorJson })
            .AsAsyncEnumerable();

        await foreach (var row in rows.WithCancellation(cancellationToken))
        {
            using var typedStateJson = row.TypedStateJson;
            using var descriptorJson = row.CapabilityDescriptorJson;
            var state = CanonicalDeviceStateReader.ReadTypedState(typedStateJson);
            var stateNumbers = StateChannelNumbers(state);
            var descriptor = DeviceProjection.DeserializeAvailabilityDescriptor(descriptorJson);
            var channelCapabilities = descriptor?.Capabilities
                .Where(capability => capability.Kind == CapabilityKind.Channel)
                .ToArray() ?? [];

            if (descriptor is null || channelCapabilities.Length == 0)
            {
                LogStateOnlyNumbers(logger, row.DeviceSourceId, stateNumbers);
                continue;
            }

            foreach (var capability in channelCapabilities)
            {
                var declared = DeclaredNumbers(capability);
                if (declared is null)
                {
                    logger.LogWarning("Channel descriptor anomaly for source {SourceId}, capability {CapabilityKey}: channel list has no declarations; {StateChannelCount} state channels are hidden.",
                        row.DeviceSourceId, capability.Key, stateNumbers.Count);
                    LogStateOnlyNumbers(logger, row.DeviceSourceId, stateNumbers, capability.Key);
                    continue;
                }

                LogStateOnlyNumbers(logger, row.DeviceSourceId,
                    stateNumbers.Where(number => !declared.Contains(number)).ToHashSet(), capability.Key);
                foreach (var number in declared.Where(number => !stateNumbers.Contains(number)))
                {
                    logger.LogWarning("Channel state anomaly for source {SourceId}, capability {CapabilityKey}: descriptor number {ChannelNumber} has no matching typed state and remains declared.",
                        row.DeviceSourceId, capability.Key, number);
                }
            }
        }
    }

    private static IReadOnlySet<int>? DeclaredNumbers(CapabilityAvailability capability) =>
        DeclaredChannelNumbersHelper.GetDeclaredNumbers(capability);

    private static HashSet<int> StateChannelNumbers(CanonicalDeviceState? state) => state?.Device switch
    {
        SwitchDevice device => device.Channels.Select(channel => channel.Index).ToHashSet(),
        OutletDevice device => device.Channels.Select(channel => channel.Index).ToHashSet(),
        SceneControllerDevice device => (device.Buttons ?? Array.Empty<ButtonChannel>()).Select(channel => channel.Index).ToHashSet(),
        _ => [],
    };

    private static void LogStateOnlyNumbers(ILogger logger, Guid sourceId, IReadOnlySet<int> numbers, string? capabilityKey = null)
    {
        foreach (var number in numbers)
        {
            logger.LogWarning("Channel state anomaly for source {SourceId}, capability {CapabilityKey}: state number {ChannelNumber} is not declared by its descriptor and is ignored.",
                sourceId, capabilityKey ?? "<none>", number);
        }
    }
}
