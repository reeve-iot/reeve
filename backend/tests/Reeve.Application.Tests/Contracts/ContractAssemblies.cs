using System.Reflection;
using Reeve.Contracts;
using Reeve.Contracts.Validation;
using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions.Contracts;
using ReeveWorkflow.Abstractions;

namespace Reeve.Application.Tests.Contracts;

internal static class ContractAssemblies
{
    public static IReadOnlyList<Assembly> All { get; } =
    [
        typeof(Reeve.Contracts.Devices.DeviceSummary).Assembly,
        typeof(NoControlCharactersAttribute).Assembly,
        typeof(MaxItemsAttribute).Assembly,
        typeof(WorkloadOrchestratorSettings).Assembly,
        typeof(WorkflowExportDto).Assembly,
    ];

    public static bool IsContractNamespace(string? ns)
        => ns?.StartsWith("Reeve.Contracts", StringComparison.Ordinal) == true
           || ns?.StartsWith("Reeve.Workloads.Abstractions.Contracts", StringComparison.Ordinal) == true
           || ns?.StartsWith("ReeveWorkflow.Abstractions", StringComparison.Ordinal) == true;

    public static IEnumerable<Type> PublicContractTypes()
        => All.Distinct()
            .SelectMany(a => a.GetTypes())
            .Where(t => t.IsPublic && IsContractNamespace(t.Namespace));
}
