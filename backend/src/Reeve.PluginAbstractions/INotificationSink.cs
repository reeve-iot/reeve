namespace Reeve.PluginAbstractions;

public sealed record NotificationChannelResult(string ChannelName, bool Success, string? ErrorMessage);

/// <summary>Vendor-neutral notification capability. The host resolves it as a capability, never by plugin
/// type, so a new notification backend needs no host-side change.</summary>
public interface INotificationSink : IOutputPlugin
{
    /// <summary>Delivers one notification to every channel of the sink that applies to this call.</summary>
    /// <remarks>A channel that needs a user (a push to the user's phones) applies only when
    /// <paramref name="userId"/> is set; alert deliveries pass none. Returning means every applicable channel took the
    /// notification. When any of them did not (an unreachable endpoint, a refused request, a timeout), or when no
    /// channel applies to the call at all, the sink throws, and the exception message says which channels failed and
    /// why; it never logs the failure and returns. On an alert delivery a throw makes the delivery outbox retry the
    /// sink later, to all of its channels again, so delivery is at least once and a channel that took the first attempt
    /// can receive the notification twice. On a workflow notification a throw fails the block that sent it, after the
    /// other sinks were tried. Cancellation of <paramref name="cancellationToken"/> ends the call with
    /// <see cref="OperationCanceledException"/>.</remarks>
    Task SendNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default);

    /// <summary>Sends a test notification to each channel and reports every channel's outcome. It does not throw for
    /// a channel that failed; that channel's result carries the failure.</summary>
    Task<IReadOnlyCollection<NotificationChannelResult>> TestNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default);
}
