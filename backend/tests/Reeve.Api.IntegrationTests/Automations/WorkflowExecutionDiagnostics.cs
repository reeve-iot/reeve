using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;

namespace Reeve.Api.IntegrationTests.Automations;

internal static class WorkflowExecutionDiagnostics
{
    private const int MaxEntries = 15;

    public static async Task<string> DescribeAsync(ReeveDbContext db, Guid executionLogId)
    {
        try
        {
            var log = await db.WorkflowStore().WorkflowExecutionLogs
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == executionLogId);

            if (log is null)
            {
                return $"(no WorkflowExecutionLog row for {executionLogId})";
            }

            var entries = await db.WorkflowStore().WorkflowExecutionLogEntries
                .AsNoTracking()
                .Where(e => e.ExecutionLogId == executionLogId)
                .OrderBy(e => e.Timestamp)
                .Take(MaxEntries)
                .ToListAsync();

            var sb = new StringBuilder();
            sb.Append("engine detail — status=").Append(log.Status);
            sb.Append(", attempt=").Append(log.AttemptNumber);

            if (!string.IsNullOrWhiteSpace(log.ErrorMessage))
            {
                sb.Append(", ErrorMessage=\"").Append(log.ErrorMessage).Append('"');
            }

            if (entries.Count > 0)
            {
                sb.Append("; node log: ");
                sb.Append(string.Join(" | ", entries.Select(e =>
                    $"[{e.Level}] {e.NodeId}({e.BlockTypeId}): {e.Message}")));
            }
            else
            {
                sb.Append("; node log: (empty)");
            }

            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"(could not read execution diagnostics for {executionLogId}: {ex.GetType().Name}: {ex.Message})";
        }
    }
}
