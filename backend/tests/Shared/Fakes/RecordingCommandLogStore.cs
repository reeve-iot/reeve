using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.CommandLog;

namespace Reeve.Tests.Shared;

internal sealed class RecordingCommandLogStore : ICommandLogStore
{
    private readonly Lock gate = new();
    private readonly List<DeviceCommandLog> rows = [];
    private readonly List<Guid[]> batches = [];

    public Func<IReadOnlyList<DeviceCommandLog>, Task>? Storing { get; set; }

    public IReadOnlyList<DeviceCommandLog> Rows
    {
        get
        {
            lock (gate)
            {
                return [.. rows];
            }
        }
    }

    public IReadOnlyList<Guid[]> Batches
    {
        get
        {
            lock (gate)
            {
                return [.. batches];
            }
        }
    }

    public async Task StoreAsync(IReadOnlyList<DeviceCommandLog> batch, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            batches.Add([.. batch.Select(row => row.Id)]);
        }

        if (Storing is { } storing)
        {
            await storing(batch);
        }

        lock (gate)
        {
            rows.AddRange(batch);
        }
    }

    public CommandLogWriter Writer() => new(this, new FakeTimeProvider(), NullLogger<CommandLogWriter>.Instance);

    public static CommandLogWriter Discarding() => new RecordingCommandLogStore().Writer();
}
