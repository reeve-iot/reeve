using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Blocks;

internal static class RecentCommandedValue
{
    private static readonly TimeSpan AcceptedWithin = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan IssuedWithin = TimeSpan.FromMinutes(5);

    public static async Task<double?> ReadAsync(PropertyRef target, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var db = context.Services.GetRequiredService<ReeveDbContext>();
        var now = context.Services.GetRequiredService<ISystemClock>().UtcNow;
        var issuedAfter = now - IssuedWithin;
        var acceptedAfter = now - AcceptedWithin;

        var payloads = await db.DeviceCommandLogs
            .AsNoTracking()
            .Where(entry => entry.LogicalDeviceId == target.DeviceId
                && entry.CreatedAtUtc > issuedAfter
                && entry.Status == CommandExecutionStatus.Accepted
                && entry.CompletedAtUtc > acceptedAfter)
            .OrderByDescending(entry => entry.CreatedAtUtc)
            .Select(entry => entry.PayloadJson)
            .ToListAsync(cancellationToken);

        return payloads.Select(payload => NumberOf(payload, target.Key)).FirstOrDefault(number => number is not null);
    }

    private static double? NumberOf(string? payloadJson, string key)
    {
        if (payloadJson is null)
            return null;

        using var payload = JsonDocument.Parse(payloadJson);
        return payload.RootElement.ValueKind == JsonValueKind.Array
            ? payload.RootElement.Deserialize<DeviceCommandValue[]>(JsonSerializerOptions.Web)!
                .FirstOrDefault(value => value.Key == key)?.NumberValue
            : null;
    }
}
