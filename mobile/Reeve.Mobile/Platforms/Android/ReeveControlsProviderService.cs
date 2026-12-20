using Android.App;
using Android.Content;
using Android.Service.Controls;
using Android.Service.Controls.Actions;
using Android.Service.Controls.Templates;
using Android.Widget;
using Java.Util.Functions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Infrastructure;

using FlowPublisher = Java.Util.Concurrent.Flow.IPublisher;
using FlowSubscriber = Java.Util.Concurrent.Flow.ISubscriber;
using FlowSubscription = Java.Util.Concurrent.Flow.ISubscription;

using AndroidDeviceType = Android.Service.Controls.DeviceType;
using AndroidControlStatus = Android.Service.Controls.ControlStatus;

using AndroidControlTemplate = Android.Service.Controls.Templates.ControlTemplate;

namespace Reeve.Mobile.Platforms.Android;

[Service(Name = "dev.reeve_iot.mobile.ReeveControlsProviderService",
         Permission = "android.permission.BIND_CONTROLS",
         Exported = true)]
[IntentFilter(new[] { "android.service.controls.ControlsProviderService" })]
[System.Runtime.Versioning.SupportedOSPlatform("android30.0")]
public class ReeveControlsProviderService : ControlsProviderService
{
    private const int SignedOutRequestCode = 0x5EE_D001;

    private readonly Lazy<IReeveApiClient> apiClient =
        new(() => ServiceProviderAccessor.GetRequiredService<IReeveApiClient>());

    private readonly Lazy<ISystemControlsFeed> feed =
        new(() => ServiceProviderAccessor.GetRequiredService<ISystemControlsFeed>());

    private IReeveApiClient ApiClient => apiClient.Value;

    private ISystemControlsFeed Feed => feed.Value;

    public override FlowPublisher CreatePublisherForAllAvailable()
    {
        return new ControlPublisher(async (subscriber, subscription) =>
        {
            try
            {
                var descriptors = await Feed.LoadAllAsync().ConfigureAwait(false);

                foreach (var descriptor in descriptors)
                {
                    if (subscription.IsCancelled)
                    {
                        return;
                    }

                    if (TryBuildStatelessControl(descriptor) is { } control)
                    {
                        subscriber.OnNext(control);
                    }
                }

                if (!subscription.IsCancelled)
                {
                    subscriber.OnComplete();
                }
            }
            catch (Exception ex)
            {
                Log($"catalogue publish failed — {ex.GetType().Name}: {ex.Message}");
                if (!subscription.IsCancelled)
                {
                    subscriber.OnError(Java.Lang.Throwable.FromException(ex));
                }
            }
        });
    }

    public override FlowPublisher CreatePublisherFor(IList<string> controlIds)
    {
        var requested = controlIds?.Where(id => !string.IsNullOrWhiteSpace(id)).ToArray() ?? [];

        return new ControlPublisher((subscriber, subscription) =>
        {
            try
            {
                var handle = Feed.Subscribe(
                    requested,
                    descriptors =>
                    {
                        foreach (var descriptor in descriptors)
                        {
                            if (subscription.IsCancelled)
                            {
                                return;
                            }

                            if (TryBuildStatefulControl(descriptor) is { } control)
                            {
                                subscriber.OnNext(control);
                            }
                        }
                    },
                    error =>
                    {
                        Log($"controls subscription failed — {error.GetType().Name}: {error.Message}");
                        if (!subscription.IsCancelled)
                        {
                            subscriber.OnError(Java.Lang.Throwable.FromException(error));
                        }
                    });

                subscription.AttachUpstream(handle);
            }
            catch (Exception ex)
            {
                Log($"controls subscription could not be opened — {ex.GetType().Name}: {ex.Message}");
                if (!subscription.IsCancelled)
                {
                    subscriber.OnError(Java.Lang.Throwable.FromException(ex));
                }
            }

            return Task.CompletedTask;
        });
    }

    public override void PerformControlAction(string controlId, ControlAction action, IConsumer? consumer)
    {
        _ = Task.Run(async () =>
        {
            SystemControlResponse response;
            try
            {
                response = await DecideAndDispatchAsync(controlId, action).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"control action for {controlId} failed — {ex.GetType().Name}: {ex.Message}");
                response = SystemControlResponse.Fail;
            }

            try
            {
                consumer?.Accept(Java.Lang.Integer.ValueOf(ToPlatformResponse(response)));
            }
            catch (Exception ex)
            {
                Log($"could not answer the controls consumer — {ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    private async Task<SystemControlResponse> DecideAndDispatchAsync(string controlId, ControlAction action)
    {
        if (ProjectAction(action) is not { } request)
        {
            return SystemControlResponse.Fail;
        }

        if (!DeviceControlGangs.TryParseControlId(controlId, out var deviceId, out var channelIndex))
        {
            return SystemControlResponse.Fail;
        }

        var devices = await ApiClient.GetDevicesAsync().ConfigureAwait(false);
        var device = devices.FirstOrDefault(d => d.Id == deviceId);
        if (device is null)
        {
            return SystemControlResponse.Fail;
        }

        var result = SystemControlCommandFactory.BuildCanonicalCommand(device, request, channelIndex);
        if (result.Command is null || result.ResolvedCapabilityKey is null)
        {
            return SystemControlResponse.Fail;
        }

        if (!request.IsChallengeConfirmed
            && await Feed.IsCriticalAsync(controlId, result.ResolvedCapabilityKey).ConfigureAwait(false))
        {
            return SystemControlResponse.ChallengeAck;
        }

        try
        {
            await ApiClient.SendCanonicalCommandAsync(deviceId, result.Command).ConfigureAwait(false);
        }
        catch (Exception exception) when (WriteOutcomeHandler.IsOutcome(exception))
        {
            await WriteOutcomeHandler.TryHandleAsync(exception,
                message => MainThread.BeginInvokeOnMainThread(() => Toast.MakeText(this, message, ToastLength.Long)?.Show()),
                () => { Feed.RereadAfterCommand(); return Task.CompletedTask; });
            return SystemControlResponse.Ok;
        }
        Feed.RereadAfterCommand();
        return SystemControlResponse.Ok;
    }

    private static SystemControlActionRequest? ProjectAction(ControlAction? action) => action switch
    {
        BooleanAction boolean =>
            SystemControlActionRequest.ForBoolean(boolean.TemplateId, boolean.NewState, boolean.ChallengeValue),
        FloatAction number =>
            SystemControlActionRequest.ForFloat(number.TemplateId, number.NewValue, number.ChallengeValue),
        ModeAction mode =>
            SystemControlActionRequest.ForMode(mode.TemplateId, mode.NewMode, mode.ChallengeValue),
        CommandAction command =>
            SystemControlActionRequest.ForCommand(command.TemplateId, command.ChallengeValue),
        _ => null,
    };

    private static int ToPlatformResponse(SystemControlResponse response) => response switch
    {
        SystemControlResponse.Ok => (int)ControlActionResponse.Ok,
        SystemControlResponse.ChallengeAck => (int)ControlActionResponse.ChallengeAck,
        _ => (int)ControlActionResponse.Fail,
    };

    private Control? TryBuildStatelessControl(SystemControlDescriptor descriptor)
    {
        try
        {
            var builder = new Control.StatelessBuilder(descriptor.ControlId, BuildPendingIntent(descriptor))
                .SetTitle(descriptor.Title)
                .SetSubtitle(descriptor.Subtitle)
                .SetDeviceType((int)ResolveAndroidDeviceType(descriptor.DeviceTypeToken));

            if (descriptor.Structure is { Length: > 0 } structure)
            {
                builder.SetStructure(structure);
            }

            if (descriptor.Zone is { Length: > 0 } zone)
            {
                builder.SetZone(zone);
            }

            return builder.Build();
        }
        catch (Exception ex)
        {
            Log($"skipping catalogue control {descriptor.ControlId} — {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private Control? TryBuildStatefulControl(SystemControlDescriptor descriptor)
    {
        try
        {
            var builder = new Control.StatefulBuilder(descriptor.ControlId, BuildPendingIntent(descriptor))
                .SetTitle(descriptor.Title)
                .SetSubtitle(descriptor.Subtitle)
                .SetDeviceType((int)ResolveAndroidDeviceType(descriptor.DeviceTypeToken))
                .SetStatus((int)ResolveAndroidStatus(descriptor.Status));

            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                builder.SetAuthRequired(descriptor.AuthRequired);
            }

            if (descriptor.Structure is { Length: > 0 } structure)
            {
                builder.SetStructure(structure);
            }

            if (descriptor.Zone is { Length: > 0 } zone)
            {
                builder.SetZone(zone);
            }

            if (descriptor.StatusText is { Length: > 0 } statusText)
            {
                builder.SetStatusText(statusText);
            }

            if (BuildTemplate(descriptor) is { } template)
            {
                builder.SetControlTemplate(template);
            }

            return builder.Build();
        }
        catch (Exception ex)
        {
            Log($"skipping control {descriptor.ControlId} — {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static AndroidControlTemplate? BuildTemplate(SystemControlDescriptor descriptor) => descriptor.TemplateKind switch
    {
        SystemControlTemplateKind.Toggle => new ToggleTemplate(
            SystemControlCommandFactory.ToggleTemplateId,
            new ControlButton(descriptor.IsOn, descriptor.Title)),

        SystemControlTemplateKind.ToggleRange when descriptor.Range is { } range => new ToggleRangeTemplate(
            SystemControlCommandFactory.BrightnessToggleTemplateId,
            new ControlButton(descriptor.IsOn, descriptor.Title),
            BuildRange(range)),

        SystemControlTemplateKind.Range when descriptor.Range is { } range => BuildRange(range),

        _ => null,
    };

    private static RangeTemplate BuildRange(SystemControlRange range) =>
        new(range.TemplateId, range.Min, range.Max, range.Current, range.Step, range.Format);

    private static AndroidDeviceType ResolveAndroidDeviceType(string? token) => token?.ToLowerInvariant() switch
    {
        "light" => AndroidDeviceType.Light,
        "switch" => AndroidDeviceType.Switch,
        "outlet" => AndroidDeviceType.Outlet,
        "climate" => AndroidDeviceType.Thermostat,
        "fan" => AndroidDeviceType.Fan,
        "airpurifier" => AndroidDeviceType.AirPurifier,
        "lock" => AndroidDeviceType.Lock,
        "cover" => AndroidDeviceType.Blinds,

        _ => AndroidDeviceType.Unknown,
    };

    private static AndroidControlStatus ResolveAndroidStatus(SystemControlStatus status) => status switch
    {
        SystemControlStatus.Ok => AndroidControlStatus.Ok,
        SystemControlStatus.Disabled => AndroidControlStatus.Disabled,
        SystemControlStatus.Error => AndroidControlStatus.Error,
        _ => AndroidControlStatus.Unknown,
    };

    private PendingIntent BuildPendingIntent(SystemControlDescriptor descriptor)
    {
        var intent = new Intent(this, typeof(MainActivity));
        intent.SetAction(Intent.ActionView);

        intent.AddFlags(ActivityFlags.SingleTop);

        int requestCode = SignedOutRequestCode;

        if (DeviceControlGangs.TryParseControlId(descriptor.ControlId, out var deviceId, out var channelIndex))
        {
            intent.PutExtra(DeviceDeepLinkKeys.DeviceId, deviceId.ToString());

            requestCode = BitConverter.ToInt32(deviceId.ToByteArray(), 12);

            if (channelIndex is int index)
            {
                intent.PutExtra(DeviceDeepLinkKeys.ChannelIndex, index);
                requestCode ^= index + 1;
            }
        }

        return PendingIntent.GetActivity(
            this,
            requestCode,
            intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
    }

    private static void Log(string message) =>
        System.Diagnostics.Debug.WriteLine($"ReeveControlsProviderService: {message}");

    private class ControlPublisher : Java.Lang.Object, FlowPublisher
    {
        private readonly Func<FlowSubscriber, ControlSubscription, Task> work;
        private int subscribed;

        public ControlPublisher(Func<FlowSubscriber, ControlSubscription, Task> work)
        {
            this.work = work;
        }

        public void Subscribe(FlowSubscriber? subscriber)
        {
            ArgumentNullException.ThrowIfNull(subscriber);

            if (Interlocked.Exchange(ref subscribed, 1) != 0)
            {
                subscriber.OnError(new Java.Lang.IllegalStateException("Only one subscription allowed"));
                return;
            }

            var subscription = new ControlSubscription();
            subscriber.OnSubscribe(subscription);
            subscription.SetWork(() => work(subscriber, subscription));
        }
    }

    private class ControlSubscription : Java.Lang.Object, FlowSubscription
    {
        private readonly SubscriptionLogic logic = new();
        private readonly object gate = new();

        private IDisposable? upstream;
        private bool cancelled;

        public bool IsCancelled => logic.IsCancelled;

        public void SetWork(Func<Task> work) => logic.SetWork(work);

        public void AttachUpstream(IDisposable handle)
        {
            bool disposeNow;

            lock (gate)
            {
                disposeNow = cancelled;
                if (!disposeNow)
                {
                    upstream = handle;
                }
            }

            if (disposeNow)
            {
                handle.Dispose();
            }
        }

        public void Cancel()
        {
            logic.Cancel();

            IDisposable? handle;
            lock (gate)
            {
                cancelled = true;
                handle = upstream;
                upstream = null;
            }

            handle?.Dispose();
        }

        public void Request(long n)
        {
            logic.Request(n);
        }
    }
}
