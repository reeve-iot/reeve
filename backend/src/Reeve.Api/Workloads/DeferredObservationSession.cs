using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Api.Workloads;

internal sealed class DeferredObservationSession : IObservationSession
{
    private IObservationSession _target = NoObservationSession.Instance;
    private int _set;

    public void Set(IObservationSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (Interlocked.Exchange(ref _set, 1) != 0)
            throw new InvalidOperationException("The observation session was already set.");
        Volatile.Write(ref _target, session);
    }

    private IObservationSession Target => Volatile.Read(ref _target);

    public long Assign(SessionEnvelope envelope, DateTimeOffset receivedAtUtc) => Target.Assign(envelope, receivedAtUtc);

    public void Completed(long q) => Target.Completed(q);

    public void Abandoned(long q) => Target.Abandoned(q);

    public ValueTask<IDisposable> EnterDispatchAsync(CancellationToken ct) => Target.EnterDispatchAsync(ct);

    public ValueTask<bool> TryBufferAsync(SessionEnvelope envelope, long q, Func<Task> dispatch) =>
        Target.TryBufferAsync(envelope, q, dispatch);

    public (long Q, StreamId? ResumeId) CheckpointPosition() => Target.CheckpointPosition();

    public Task CheckpointNowAsync(CancellationToken ct) => Target.CheckpointNowAsync(ct);

    public Task RunAsync(CancellationToken ct) => Target.RunAsync(ct);

    public Task CloseAsync(CancellationToken ct) => Target.CloseAsync(ct);

    public ValueTask DisposeAsync() => Target.DisposeAsync();
}
