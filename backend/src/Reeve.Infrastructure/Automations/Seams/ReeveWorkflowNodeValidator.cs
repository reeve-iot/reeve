using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations.Seams;

internal sealed class ReeveWorkflowNodeValidator(IServiceScopeFactory scopeFactory) : IWorkflowNodeValidator
{
    public const string HelperTypeArgumentMismatch = "helper-type-argument-mismatch";

    public const string WorkflowHasNoBlocks = "workflow-has-no-blocks";

    public async ValueTask<IReadOnlyList<WorkflowValidationFinding>> ValidateAsync(
        WorkflowNodeValidationRequest request, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return
        [
            .. ValidateHasBlocks(request),
            .. await ValidateHelperNodesAsync(request, scope.ServiceProvider, cancellationToken).ConfigureAwait(false),
            .. await ValidateDeviceLiteralsAsync(request, scope.ServiceProvider, cancellationToken).ConfigureAwait(false),
            .. await ValidateCalleeRunPoliciesAsync(request, scope.ServiceProvider, cancellationToken).ConfigureAwait(false),
        ];
    }

    private static IReadOnlyList<WorkflowValidationFinding> ValidateHasBlocks(WorkflowNodeValidationRequest request) =>
        request.Phase is WorkflowValidationPhase.Publish && request.Nodes.All(IsBoundary)
            ? [new WorkflowValidationFinding(WorkflowHasNoBlocks, "The workflow was not published: it has no blocks to run. Add a block.")]
            : [];

    private static bool IsBoundary(WorkflowNodeToValidate node) =>
        string.Equals(node.BlockTypeId, WorkflowGraphHelpers.WorkflowInputBlockTypeId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(node.BlockTypeId, WorkflowGraphHelpers.WorkflowOutputBlockTypeId, StringComparison.OrdinalIgnoreCase);

    private static async Task<IReadOnlyList<WorkflowValidationFinding>> ValidateCalleeRunPoliciesAsync(
        WorkflowNodeValidationRequest request, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (request.Phase is WorkflowValidationPhase.Admission)
            return [];
        var calls = request.Nodes
            .Where(n => string.Equals(n.BlockTypeId, WorkflowGraphHelpers.SubWorkflowBlockTypeId, StringComparison.OrdinalIgnoreCase)
                && n.Configuration.ContainsKey("WorkflowId"))
            .ToList();
        if (calls.Count == 0)
            return [];

        var db = services.GetRequiredService<WorkflowDbContext>();
        var alreadyCalled = request.Phase switch
        {
            WorkflowValidationPhase.Save => new HashSet<Guid>(),
            WorkflowValidationPhase.Publish => await CalledRunPolicies.CurrentCalleesAsync(db, request.WorkflowId, cancellationToken)
                .ConfigureAwait(false),
            _ => throw new InvalidOperationException($"The callee run policy is not judged at {request.Phase}."),
        };

        var findings = new List<WorkflowValidationFinding>();
        foreach (var node in calls)
        {
            var definition = new WorkflowDefinition
            {
                Nodes = [new WorkflowNodeDefinition { Id = node.NodeId, BlockTypeId = node.BlockTypeId, Config = new(node.Configuration) }],
            };
            var refusals = await CalledRunPolicies.FindAsync(db, request.WorkflowId, definition, cancellationToken).ConfigureAwait(false);
            findings.AddRange(refusals
                .Where(refusal => !alreadyCalled.Contains(refusal.CalleeWorkflowId))
                .Select(refusal => new WorkflowValidationFinding(refusal.Code, refusal.Message)
                {
                    CanvasPath = node.CanvasPath,
                    NodeId = node.NodeId,
                }));
        }

        return findings;
    }

    private static async Task<IReadOnlyList<WorkflowValidationFinding>> ValidateDeviceLiteralsAsync(
        WorkflowNodeValidationRequest request, IServiceProvider services, CancellationToken cancellationToken)
    {
        var findings = new List<WorkflowValidationFinding>();
        var properties = new List<PropertyTargetSite<(WorkflowNodeToValidate Node, string Port)>>();
        var subtypes = new List<DeviceSubtypeSite<(WorkflowNodeToValidate Node, string Port)>>();
        foreach (var node in request.Nodes)
        {
            foreach (var (port, literal) in node.Literals)
            {
                CollectLiteralSite(node, port, literal.Term, literal.Value, properties, subtypes, findings);
            }
        }

        if (properties.Count == 0 && subtypes.Count == 0)
            return findings;

        var types = await services.GetRequiredService<IPropertyTargetDeviceTypes>().ReadLiveAsync(
                [.. properties.Select(site => site.Target.DeviceId).Concat(subtypes.Select(site => site.DeviceId)).Distinct()],
                cancellationToken)
            .ConfigureAwait(false);
        findings.AddRange(PropertyTargetCheck.Judge(properties, request.Phase, types).Select(r => Finding(r.Site.Node, r.Site.Port, r.Refusal)));
        findings.AddRange(DeviceSubtypeCheck.Judge(subtypes, request.Phase, types).Select(r => Finding(r.Site.Node, r.Site.Port, r.Refusal)));
        return findings;
    }

    private static void CollectLiteralSite(
        WorkflowNodeToValidate node,
        string port,
        string term,
        JsonElement value,
        List<PropertyTargetSite<(WorkflowNodeToValidate Node, string Port)>> properties,
        List<DeviceSubtypeSite<(WorkflowNodeToValidate Node, string Port)>> subtypes,
        List<WorkflowValidationFinding> findings)
    {
        if (PropertyTargetCheck.TryReadSiteTerm(term, out var argument, out var nullable, out var channel))
        {
            if (nullable && value.ValueKind == JsonValueKind.Null)
                return;
            if (PropertyTargets.TryRead(value, out var target, out var refusal))
                properties.Add(new((node, port), target, argument, channel));
            else
                findings.Add(Finding(node, port, PropertyTargetCheck.Malformed(refusal)));
        }
        else if (DeviceSubtypeCheck.TryReadSiteTerm(term, out var required))
        {
            if (!DeviceSubtypeCheck.TryReadIds(value, out var ids))
                throw new InvalidOperationException($"Literal on '{node.NodeId}.{port}' of {term} arrived as {value.ValueKind}.");
            subtypes.AddRange(ids.Select(id => new DeviceSubtypeSite<(WorkflowNodeToValidate, string)>((node, port), id, required)));
        }
    }

    private static WorkflowValidationFinding Finding(WorkflowNodeToValidate node, string port, DeviceTargetRefusal refusal) =>
        new(refusal.Code, refusal.Message) { CanvasPath = node.CanvasPath, NodeId = node.NodeId, Port = port };

    private static async Task<IReadOnlyList<WorkflowValidationFinding>> ValidateHelperNodesAsync(
        WorkflowNodeValidationRequest request, IServiceProvider services, CancellationToken cancellationToken)
    {
        var helperNodes = request.Nodes
            .Where(n => string.Equals(n.BlockTypeId, "SetHelperValue", StringComparison.OrdinalIgnoreCase))
            .Select(n => (Node: n, HelperId: HelperIdOf(n)))
            .Where(n => n.HelperId is not null)
            .ToList();
        if (helperNodes.Count == 0)
            return [];

        var ids = helperNodes.Select(n => n.HelperId!.Value).Distinct().ToList();
        var db = services.GetRequiredService<ReeveDbContext>();
        var types = await db.Helpers.AsNoTracking()
            .Where(h => ids.Contains(h.Id))
            .ToDictionaryAsync(h => h.Id, h => h.Type, cancellationToken)
            .ConfigureAwait(false);

        var findings = new List<WorkflowValidationFinding>();
        foreach (var (node, helperId) in helperNodes)
        {
            if (!types.TryGetValue(helperId!.Value, out var type))
                continue;
            var term = HelperTerms.Of(type);
            node.TypeArguments.TryGetValue(SetHelperValueBlockFactory.ValueTypeParameter, out var argument);
            if (term is not null && string.Equals(argument, term, StringComparison.Ordinal))
                continue;
            findings.Add(new WorkflowValidationFinding(
                HelperTypeArgumentMismatch,
                term is null
                    ? $"The helper is {type}, whose value a workflow does not write."
                    : $"The helper holds {term}, but the node's type argument T is {argument ?? "not set"}.")
            {
                CanvasPath = node.CanvasPath,
                NodeId = node.NodeId,
                Port = "Value",
            });
        }

        return findings;
    }

    private static Guid? HelperIdOf(WorkflowNodeToValidate node) =>
        node.Configuration.TryGetValue(SetHelperValueBlockFactory.HelperIdField, out var value)
        && value.ValueKind == JsonValueKind.String
        && Guid.TryParse(value.GetString(), out var id)
            ? id
            : null;
}
