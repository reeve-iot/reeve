using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Wasm;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Api;

internal static class CompilationSweepCommand
{
    public const string Flag = "--compilation-sweep";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static TextWriter ClaimStandardOutput()
    {
        var report = Console.Out;
        Console.SetOut(Console.Error);
        return report;
    }

    public static async Task<int> RunAsync(WebApplication host, Func<WebApplication, Task> initializeDatabases, TextWriter output)
    {
        await initializeDatabases(host);

        await RegisterNativeTypesAsync(host.Services);

        var wasmRegistered = await host.Services.GetRequiredService<IWasmRegistryReconciler>()
            .ReconcileMissingAsync(CancellationToken.None);

        await using var scope = host.Services.CreateAsyncScope();
        var workflowDb = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
#pragma warning disable CS8602 // Both navigations are null-checked by the listing, which EF loads as written.
        var workflows = await workflowDb.Workflows.AsNoTracking()
            .Where(w => w.CurrentVersionId != null || w.DraftVersionId != null)
            .OrderBy(w => w.Id)
            .Select(w => new { w.Id, w.CurrentVersion, w.DraftVersion })
            .ToListAsync(CancellationToken.None);
#pragma warning restore CS8602
        var report = await scope.ServiceProvider.GetRequiredService<WorkflowCompilationSweeper>().SweepAsync(
            Listing(workflows.Select(w => (w.Id, w.CurrentVersion, w.DraftVersion))).ToAsyncEnumerable(), CancellationToken.None);

        var catalogue = host.Services.GetRequiredService<WorkflowBlockRegistry>().GetAll()
            .Select(factory => factory.BlockTypeId)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

        await output.WriteLineAsync(JsonSerializer.Serialize(new
        {
            ran = true,
            wasmRegistered,
            catalogue,
            current = report.Current,
            invalid = report.Invalid.Select(v => new { v.WorkflowVersionId, v.Diagnostics, v.BlockSources }),
            failed = report.Failed.Select(f => new { f.WorkflowVersionId, error = $"{f.Error.GetType().FullName}: {f.Error.Message}" }),
            unsaved = report.Unsaved,
            shared = report.Shared,
            malformedPortTypeNamesInParameters = report.MalformedPortTypeNamesInParameters,
            malformedPortTypeNamesOnNodes = report.MalformedPortTypeNamesOnNodes,
            malformedPortTypeNamesInTypeArguments = report.MalformedPortTypeNamesInTypeArguments,
        }, Json));
        await output.FlushAsync();

        return report.Invalid.Count == 0 && report.Failed.Count == 0 && report.Unsaved.Count == 0 ? 0 : 1;
    }

    internal static async Task RegisterNativeTypesAsync(IServiceProvider services)
    {
        _ = services.GetRequiredService<PluginRegistry>();
        await services.GetRequiredService<IPooledPartsBoot>().RegisterBootAsync(CancellationToken.None);
    }

    internal static IEnumerable<CurrentWorkflowVersion> Listing(IEnumerable<(Guid Id, WorkflowVersion? Current, WorkflowVersion? Draft)> workflows)
    {
        foreach (var (id, current, draft) in workflows)
        {
            if (current is not null)
                yield return new CurrentWorkflowVersion(id, current);
            if (draft is not null && draft.Id != current?.Id)
                yield return new CurrentWorkflowVersion(id, draft);
        }
    }
}
