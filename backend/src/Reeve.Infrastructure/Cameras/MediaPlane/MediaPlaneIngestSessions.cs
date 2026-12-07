using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed partial class MediaPlaneIngestSessions(int capacity, ILogger<MediaPlaneIngestSessions> logger)
    : IAsyncDisposable
{
    private readonly record struct Camera(Guid PluginInstanceId, string DeviceSourceId);

    private static readonly TimeSpan CloseDeadline = TimeSpan.FromSeconds(10);

    private readonly Lock gate = new();
    private readonly Dictionary<Guid, (Camera Camera, ICameraWebRtcSession Session)> open = [];
    private readonly Dictionary<Camera, Guid> handles = [];
    private bool shutDown;

    public int Count
    {
        get
        {
            lock (gate)
            {
                return open.Count;
            }
        }
    }

    public bool HasRoomFor(Guid pluginInstanceId, string deviceSourceId)
    {
        lock (gate)
        {
            return handles.ContainsKey(new Camera(pluginInstanceId, deviceSourceId)) || open.Count < capacity;
        }
    }

    public bool Holds(Guid pluginInstanceId, string deviceSourceId)
    {
        lock (gate)
        {
            return handles.ContainsKey(new Camera(pluginInstanceId, deviceSourceId));
        }
    }

    public async ValueTask<bool> EndCameraAsync(Guid pluginInstanceId, string deviceSourceId)
    {
        ICameraWebRtcSession session;
        lock (gate)
        {
            if (!handles.Remove(new Camera(pluginInstanceId, deviceSourceId), out var handle)
                || !open.Remove(handle, out var held))
            {
                return false;
            }

            session = held.Session;
        }

        await CloseAsync(session).ConfigureAwait(false);
        return true;
    }

    public Guid? Add(
        Guid pluginInstanceId,
        string deviceSourceId,
        ICameraWebRtcSession session)
    {
        var camera = new Camera(pluginInstanceId, deviceSourceId);
        var handle = Guid.NewGuid();
        ICameraWebRtcSession? closing = null;
        bool taken;

        lock (gate)
        {
            taken = !shutDown;
            if (taken)
            {
                if (handles.TryGetValue(camera, out var previous) && open.Remove(previous, out var held))
                {
                    closing = held.Session;
                }

                open[handle] = (camera, session);
                handles[camera] = handle;
            }
            else
            {
                closing = session;
            }
        }

        if (closing is not null)
        {
            if (taken)
            {
                LogRenegotiatedSessionEnding(logger, deviceSourceId);
            }
            else
            {
                LogShutdownSessionEnding(logger, deviceSourceId);
            }

            _ = CloseAsync(closing).AsTask();
        }

        return taken ? handle : null;
    }

    public async ValueTask<bool> EndAsync(Guid handle)
    {
        ICameraWebRtcSession session;
        lock (gate)
        {
            if (!open.Remove(handle, out var held))
            {
                return false;
            }

            handles.Remove(held.Camera);
            session = held.Session;
        }

        await CloseAsync(session).ConfigureAwait(false);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        List<ICameraWebRtcSession> remaining;
        lock (gate)
        {
            shutDown = true;
            remaining = open.Values.Select(held => held.Session).ToList();
            open.Clear();
            handles.Clear();
        }

        foreach (var session in remaining)
        {
            await CloseAsync(session).ConfigureAwait(false);
        }
    }

    private async ValueTask CloseAsync(ICameraWebRtcSession session)
    {
        try
        {
            await session.DisposeAsync().AsTask().WaitAsync(CloseDeadline).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "A media-plane ingest session would not close.");
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The media plane renegotiated {SourceId}; the session it replaces is being ended.")]
    private static partial void LogRenegotiatedSessionEnding(ILogger logger, string sourceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "This replica is shutting down, so the negotiation it just finished for {SourceId} is being ended.")]
    private static partial void LogShutdownSessionEnding(ILogger logger, string sourceId);
}
