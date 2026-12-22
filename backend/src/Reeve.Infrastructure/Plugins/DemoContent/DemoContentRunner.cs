using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;

namespace Reeve.Infrastructure.Plugins.DemoContent;

internal sealed partial class DemoContentRunner(
    IDemoContentSeeder seeder,
    IAuditWriter auditWriter,
    ILogger<DemoContentRunner> logger)
{
    public async Task<DemoSeedResult> RunAsync(Guid runId, DemoContentTarget target, CancellationToken cancellationToken)
    {
        LogStarted(logger, runId, target.HomeId);
        var result = await seeder.SeedAsync(target, cancellationToken).ConfigureAwait(false);
        if (logger.IsEnabled(LogLevel.Information))
        {
            var detail = result.Describe();
            LogEnded(logger, runId, result.Outcome, detail);
        }

        try
        {
            await auditWriter.WriteAsync(new AuditEntry(
                ActorUserId: target.OwnerUserId,
                Action: "home.demo-content.seeded",
                EntityType: "Home",
                EntityId: target.HomeId,
                Metadata: new { runId, outcome = result.Outcome.ToString(), detail = result.Detail }), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogNotAudited(logger, exception, runId);
        }

        return result;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Demo-content run {RunId} started for home {HomeId}.")]
    private static partial void LogStarted(ILogger logger, Guid runId, Guid homeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Demo-content run {RunId} ended {Outcome}: {Detail}")]
    private static partial void LogEnded(ILogger logger, Guid runId, DemoSeedOutcome outcome, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auditing demo-content run {RunId} failed.")]
    private static partial void LogNotAudited(ILogger logger, Exception exception, Guid runId);
}
