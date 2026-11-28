namespace Reeve.PluginAbstractions.Reload;

/// <summary>Optional interface for plugins with transient state worth carrying across a reload. The host
/// abandons a capture that exceeds its 5-second budget and never lets either half abort the reload.</summary>
public interface IPluginDrainable
{
    /// <summary>Capture transient state as an opaque payload, called just before <c>StopAsync</c>. Return
    /// quickly — the host discards the payload after 5 seconds. Null means "no state", so restore is skipped.</summary>
    Task<byte[]?> CaptureStateAsync(CancellationToken ct);

    /// <summary>Restore captured state onto the replacement instance, AFTER its <c>StartAsync</c> returned.
    /// The payload is opaque to the host, so tolerating an older version's bytes is the plugin's job.</summary>
    Task RestoreStateAsync(byte[] state, CancellationToken ct);
}
