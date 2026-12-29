using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Automations.Triggers;

public readonly record struct CanonicalCapabilityValue(string? Value);

public static class CanonicalCapabilityValueReader
{
    public static IReadOnlyDictionary<string, string?> BuildAll(
        CanonicalDeviceState state,
        CapabilityAvailabilityDescriptor? descriptor)
    {
        ArgumentNullException.ThrowIfNull(state);
        state = state.WithDescriptor(descriptor);

        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var key in CapabilityKeys(state, descriptor))
        {
            values[key] = ReadKey(state, key);
        }

        return values;
    }

    private static IEnumerable<string> CapabilityKeys(
        CanonicalDeviceState state,
        CapabilityAvailabilityDescriptor? descriptor)
    {
        if (descriptor is not null)
        {
            return descriptor.Capabilities.SelectMany(capability =>
                ChannelMemberDeclarations.DeclaredMemberKeys(capability).Select(member => member.Key).Prepend(capability.Key));
        }

        return CanonicalCapabilityCatalog.All.TryGetValue(state.Device.Type, out var entries)
            ? entries.Select(entry => entry.Key)
            : [];
    }

    private static string? ReadKey(CanonicalDeviceState state, string canonicalCapabilityKey) =>
        state.TryGetValue(canonicalCapabilityKey, out var value) ? value.ToCanonicalString() : null;

    private static bool TryReadPath(CanonicalDeviceState state, string canonicalCapabilityKey, out string? value)
    {
        value = null;
        if (ChannelMemberKeys.TryParse(canonicalCapabilityKey, out _, out _, out _)
            && !state.IsChannelDeclared(canonicalCapabilityKey))
        {
            return false;
        }

        if (!state.TryGetValue(canonicalCapabilityKey, out var canonical)) return false;

        value = canonical.ToCanonicalString();
        return true;
    }

    public static Func<string, (bool Found, string? Value)> ReaderOfTypedState(
        string typedStateJson,
        CapabilityAvailabilityDescriptor? descriptor)
    {
        ArgumentNullException.ThrowIfNull(typedStateJson);
        var state = new Lazy<CanonicalDeviceState?>(() =>
        {
            using var document = JsonDocument.Parse(typedStateJson);
            return CanonicalDeviceStateReader.ReadTypedState(document, descriptor);
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        return key => state.Value is { } read && TryReadPath(read, key, out var value) ? (true, value) : (false, null);
    }

    public static async Task<CanonicalCapabilityValue?> TryReadAsync(
        IServiceScopeFactory? scopeFactory,
        Guid logicalDeviceId,
        string? canonicalCapabilityKey,
        CancellationToken cancellationToken)
    {
        if (scopeFactory is null || string.IsNullOrEmpty(canonicalCapabilityKey))
        {
            return null;
        }

        try
        {
            using var scope = scopeFactory.CreateScope();
            var view = await scope.ServiceProvider.GetRequiredService<DeviceIngestViewCache>()
                .GetAsync(logicalDeviceId, cancellationToken);
            if (view?.ActiveSource is not { } active)
            {
                return null;
            }

            var readings = await scope.ServiceProvider.GetRequiredService<ILiveDeviceStates>().ReadAsync(
                [new AskedDevice(logicalDeviceId, [.. view.Sources.Select(source => source.Id)])], cancellationToken);
            var typedStateJson = readings[logicalDeviceId].Sources
                .FirstOrDefault(source => source.SourceId == active.Id)?.TypedStateJson;
            if (typedStateJson is null)
            {
                return null;
            }

            using var typedState = JsonDocument.Parse(typedStateJson);
            var state = CanonicalDeviceStateReader.ReadTypedState(typedState, active.Descriptor);
            if (state is null)
            {
                return null;
            }

            return new CanonicalCapabilityValue(TryReadPath(state, canonicalCapabilityKey, out var value) ? value : null);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
