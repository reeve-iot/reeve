using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal sealed class DeviceModelChanges(ReeveDbContext db, IBusinessEvents events, TimeProvider time, ILogger logger)
{
    private readonly HashSet<(Guid Transaction, Guid Device)> raised = [];
    private readonly List<(Guid Transaction, DeviceModelChanged Happened)> unsettled = [];

    public void Raise(Guid deviceId, ModelChangeCause cause)
    {
        var transaction = CurrentTransactionId();
        if (!raised.Add((transaction, deviceId))) return;
        var happened = new DeviceModelChanged(deviceId, cause);
        events.Raise(db, happened);
        if (cause is not ModelChangeCause.Settle) unsettled.Add((transaction, happened));
    }

    public async Task SettleLabelsAsync(CancellationToken cancellationToken)
    {
        var transaction = CurrentTransactionId();
        var mine = unsettled.Where(item => item.Transaction == transaction).Select(item => item.Happened).ToArray();
        unsettled.RemoveAll(item => item.Transaction == transaction);
        var findings = new ModelChangeFindings(db, events, logger);
        foreach (var happened in mine)
            await findings.SettleAsync([new ChannelLabelReferenceSource(db)], happened, time.GetUtcNow(), cancellationToken)
                .ConfigureAwait(false);
    }

    private Guid CurrentTransactionId() => db.Database.CurrentTransaction?.TransactionId
        ?? throw new InvalidOperationException("A model change is raised within the transaction of the change.");
}
