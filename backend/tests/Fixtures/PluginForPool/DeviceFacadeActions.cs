using System.Text.Json;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed class DeviceFacadeActions : IFixtureFacadeActions
{
    private static readonly TimeSpan ReportBound = TimeSpan.FromMinutes(10);

    public IReadOnlyDictionary<string, FixtureFacadeAction> Actions { get; } = new Dictionary<string, FixtureFacadeAction>
    {
        ["devices.has-read"] = context => Task.FromResult<object?>(context.Host.TryGet<IDeviceReadAccess>() is not null),
        ["devices.visible"] = async context =>
        {
            var read = Read(context);
            return context.HasUser
                ? await read.GetVisibleDevicesForUserAsync(context.User, context.Token)
                : await read.GetVisibleDevicesAsync(context.Token);
        },
        ["devices.details"] = async context =>
            await Read(context).GetVisibleDevicesForUserAsync(
                context.User,
                context.Arg.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse).ToList(),
                context.Token),
        ["devices.visible-types"] = async context =>
            (await Read(context).GetVisibleDevicesAsync(context.Token)).SelectMany(device => device.UnmappedProperties).Select(property => property.CurrentValue?.GetType().Name).ToList(),
        ["devices.details-types"] = async context =>
            (await Read(context).GetVisibleDevicesForUserAsync(context.User, context.Arg.Split(',').Select(Guid.Parse).ToList(), context.Token))
                .SelectMany(device => device.UnmappedProperties).Select(property => property.CurrentValue?.GetType().Name).ToList(),
        ["devices.get"] = async context => await Read(context).GetDeviceAsync(context.Device, context.Token),
        ["devices.unmapped-types"] = async context =>
            (await Read(context).GetDeviceAsync(context.Device, context.Token))!.UnmappedProperties
                .Select(property => property.CurrentValue?.GetType().Name)
                .ToList(),
        ["devices.metadata"] = async context =>
        {
            var metadata = Read(context).DeviceMetadata;
            using var document = JsonDocument.Parse(context.Arg);
            await metadata.SetAsync(context.Device, document, context.Token);
            var afterSet = document.RootElement.GetRawText();
            using var read = await metadata.GetAsync(context.Device, context.Token);
            var all = await metadata.GetAllAsync(context.Token);
            var allJson = all.ToDictionary(pair => pair.Key, pair => pair.Value?.RootElement.Clone());
            foreach (var value in all.Values)
            {
                value?.Dispose();
            }

            await metadata.DeleteAsync(context.Device, context.Token);
            return new { afterSet, get = read?.RootElement.Clone(), all = allJson };
        },
        ["devices.command"] = async context =>
        {
            var control = Control(context);
            var request = context.ArgJson<CanonicalDeviceCommandRequest>();
            return context.HasUser
                ? await control.SendCanonicalCommandForUserAsync(context.User, context.Device, request, context.Token)
                : await control.SendCanonicalCommandAsync(context.Device, request, context.Token);
        },
        ["devices.raw"] = async context =>
            await Control(context).SetRawPropertiesAsync(context.Device, context.ArgJson<Dictionary<string, JsonElement>>(), context.Token),
        ["devices.contribute"] = async context =>
            await context.Host.TryGet<IDeviceEventContribution>()!.ContributeEventAsync(context.Device, context.ArgJson<DeviceEventOccurredEvent>(), context.Observed, context.Token),
        ["devices.report-when"] = context =>
        {
            context.Background.Start(async token =>
            {
                await Task.Run(() => FixtureGates.WaitForFile(context.Config["report-gate"], ReportBound, token), token);
                await context.Host.DeviceEvents.DeviceStateChangedAsync(context.Config["report-device"], """{"late":true}""", token);
                context.Probe("late-reported");
            });
            return Task.FromResult<object?>("waiting");
        },
        ["devices.feed"] = context =>
        {
            Read(context).StateFeed.Subscribe((_, _) => Task.CompletedTask);
            return Task.FromResult<object?>(null);
        },
        ["devices.feed-typed"] = context =>
        {
            Read(context).TypedStateFeed.Subscribe((_, _) => Task.CompletedTask);
            return Task.FromResult<object?>(null);
        },
    };

    private static IDeviceReadAccess Read(FacadeContext context) => context.Host.TryGet<IDeviceReadAccess>()!;

    private static IDeviceControlAccess Control(FacadeContext context) => context.Host.TryGet<IDeviceControlAccess>()!;
}
