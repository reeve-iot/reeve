using Reeve.Contracts;
using ReeveWorkflow.Core.Compilation;

namespace Reeve.Application.Automations;

public static class CompilationDiagnosticResponses
{
    public static IReadOnlyList<CompilationDiagnosticResponse> From(IEnumerable<CompilationDiagnostic> diagnostics) =>
        [.. diagnostics.Select(d => new CompilationDiagnosticResponse(
            d.RuleId, d.Message, d.NodeId, d.PortName,
            [.. d.CanvasPath.Select(s => new CanvasPathSegmentResponse(s.NodeId, s.BranchName))],
            d.BlockSource))];
}
