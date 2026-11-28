using Reeve.Adapters.Protocol.Session;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

public interface IObservationSession : IAsyncDisposable
{
    long Assign(SessionEnvelope envelope, DateTimeOffset receivedAtUtc);

    void Completed(long q);

    void Abandoned(long q);

    ValueTask<IDisposable> EnterDispatchAsync(CancellationToken ct);

    ValueTask<bool> TryBufferAsync(SessionEnvelope envelope, long q, Func<Task> dispatch);

    (long Q, StreamId? ResumeId) CheckpointPosition();

    Task CheckpointNowAsync(CancellationToken ct);

    Task RunAsync(CancellationToken ct);

    Task CloseAsync(CancellationToken ct);
}

public sealed class NoObservationSession : IObservationSession
{
    public static readonly NoObservationSession Instance = new();

    internal static readonly IDisposable NoLease = new EmptyLease();

    private NoObservationSession()
    {
    }

    public long Assign(SessionEnvelope envelope, DateTimeOffset receivedAtUtc) => 0;

    public void Completed(long q)
    {
    }

    public void Abandoned(long q)
    {
    }

    public ValueTask<IDisposable> EnterDispatchAsync(CancellationToken ct) => new(NoLease);

    public ValueTask<bool> TryBufferAsync(SessionEnvelope envelope, long q, Func<Task> dispatch) => new(false);

    public (long Q, StreamId? ResumeId) CheckpointPosition() => (0, null);

    public Task CheckpointNowAsync(CancellationToken ct) => Task.CompletedTask;

    public Task RunAsync(CancellationToken ct) => Task.CompletedTask;

    public Task CloseAsync(CancellationToken ct) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class EmptyLease : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

public sealed record ObservationRegistration(Guid InstanceId, Guid SessionId, long RegisteredAtTimestamp, long? Generation);

public interface IObservationSessionFactory
{
    Task<ObservationRegistration> ReserveAsync(Guid instanceId, Guid sessionId, long registeredAtTimestamp, CancellationToken ct);

    Task<IObservationSession> CreateAsync(ObservationRegistration registration, Func<CancellationToken, Task<bool>> stillRegistered,
        Func<string, Task> closeConnection, CancellationToken ct);
}
