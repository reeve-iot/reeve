using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Automations;

public sealed record WorkflowNameFault(
    string NodeId,
    IReadOnlyList<CanvasPathSegment> CanvasPath,
    string Field,
    string Path,
    int Position,
    HelperNameFault Reason);

public sealed record WorkflowNamedDefinition(string? Json, IReadOnlyList<WorkflowNameFault> Faults)
{
    public IReadOnlyList<CompilationDiagnostic> Explain(IReadOnlyList<CompilationDiagnostic> diagnostics) =>
        Faults.Count == 0 ? diagnostics : [.. diagnostics.Select(Explained)];

    private CompilationDiagnostic Explained(CompilationDiagnostic diagnostic) =>
        Faults.FirstOrDefault(fault => Concerns(diagnostic, fault)) is { } named
            ? diagnostic with { Message = MessageOf(named), PortName = named.Field }
            : diagnostic;

    private static bool Concerns(CompilationDiagnostic diagnostic, WorkflowNameFault fault) =>
        diagnostic.RuleId == CompilationRules.ExpressionUnknownNamespace
        && diagnostic.NodeId == fault.NodeId
        && diagnostic.CanvasPath.SequenceEqual(fault.CanvasPath)
        && diagnostic.Message.Contains($"'{fault.Path}'", StringComparison.Ordinal);

    private static string MessageOf(WorkflowNameFault fault)
    {
        var found = fault.Reason switch
        {
            HelperNameFault.None => "no helper that you can view fits",
            HelperNameFault.Several => "more than one helper fits",
            _ => throw new InvalidOperationException($"Unknown name fault {fault.Reason}."),
        };
        return $"The expression in '{fault.Field}' names '{fault.Path}' at position {fault.Position}, and {found}. "
            + "Choose the helper again, or write it by its id.";
    }
}

internal static class WorkflowRestoredNames
{
    internal static IReadOnlyList<CompilationDiagnostic> Explain(
        string? definitionJson, IReadOnlyList<CompilationDiagnostic> diagnostics)
    {
        if (definitionJson is null || WorkflowExpressionSites.Read(definitionJson) is not var (_, sites))
            return diagnostics;

        var named = sites.SelectMany(NamedIn).ToList();
        return [.. diagnostics.Select(diagnostic => Explained(diagnostic, named))];
    }

    private static IEnumerable<(WorkflowExpressionSite Site, string Path)> NamedIn(WorkflowExpressionSite site)
    {
        var body = ExpressionSource.Strip(site.Text);
        return body.Length <= ExpressionLimits.MaxExpressionLength
            ? HelperExpressionIds.NameUses(body)
                .OfType<HelperNameUse.OfDeviceHelper>()
                .Select(use => (site, $"helper.{use.Device}.{use.Helper}"))
            : [];
    }

    private static CompilationDiagnostic Explained(
        CompilationDiagnostic diagnostic, IReadOnlyList<(WorkflowExpressionSite Site, string Path)> named)
    {
        var (site, path) = named.FirstOrDefault(found =>
            diagnostic.RuleId == CompilationRules.ExpressionUnknownNamespace
            && diagnostic.NodeId == found.Site.NodeId
            && diagnostic.CanvasPath.SequenceEqual(found.Site.CanvasPath)
            && diagnostic.Message.Contains($"'{found.Path}'", StringComparison.Ordinal));
        return site is null
            ? diagnostic
            : diagnostic with
            {
                PortName = site.Field,
                Message = $"The expression in '{site.Field}' of this version names '{path}', so the version cannot be restored. "
                    + "Write the reference again in the editor and publish.",
            };
    }
}

public sealed class WorkflowExpressionNames(
    ReeveDbContext db,
    IAuthorizationService authorizationService,
    ICurrentUserAccessor currentUserAccessor,
    IConfigView<DeviceState> deviceState,
    IConfigView<HelperState> helperState)
{
    private sealed record Named(WorkflowExpressionSite Site, string Body, IReadOnlyList<HelperNameUse> Uses);

    private static readonly JsonSerializerOptions AsTyped = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Written(JsonNode document) => document.ToJsonString(AsTyped);

    public Guid? CurrentUserId => currentUserAccessor.UserId;

    public async Task<WorkflowNamedDefinition> ConvertAsync(
        Guid userId, string? definitionJson, CancellationToken cancellationToken)
    {
        var unchanged = new WorkflowNamedDefinition(definitionJson, []);
        if (definitionJson is null || WorkflowExpressionSites.Read(definitionJson) is not var (document, sites))
            return unchanged;

        var named = sites.Select(NamedIn).Where(site => site.Uses.Count > 0).ToList();
        if (named.Count == 0)
            return unchanged;

        var devices = await HelperStorageDevicesReading.ReadAsync(
            deviceState.Current, helperState.Current, [.. named.SelectMany(site => site.Uses)],
            (ids, ct) => ViewableAsync(userId, ids, ct), cancellationToken).ConfigureAwait(false);

        var faults = new List<WorkflowNameFault>();
        var changed = false;
        foreach (var (site, body, uses) in named)
        {
            var converted = HelperExpressionIds.Convert(body, uses, devices);
            faults.AddRange(converted.Refusals.Select(refused => new WorkflowNameFault(
                site.NodeId, site.CanvasPath, site.Field,
                $"helper.{refused.Reference.Device}.{refused.Reference.Helper}", refused.Position.GetValueOrDefault(), refused.Fault)));
            if (converted.Replaced.Count == 0)
                continue;
            site.Holder[site.Key] = ExpressionSource.Prefix + converted.Body;
            changed = true;
        }

        return new WorkflowNamedDefinition(changed ? Written(document) : definitionJson, faults);
    }

    public string? WithStandaloneNames(string? definitionJson)
    {
        if (definitionJson is null || WorkflowExpressionSites.Read(definitionJson) is not var (document, sites))
            return definitionJson;

        var helpers = helperState.Current.Helpers;
        var changed = false;
        foreach (var site in sites)
        {
            var body = ExpressionSource.Strip(site.Text);
            if (body.Length > ExpressionLimits.MaxExpressionLength)
                continue;
            var written = HelperExpressionIds.NameStandalone(body, id =>
                helpers.TryGetValue(id, out var helper) && helper.AttachedDeviceId is null && HelperIdSegment.Of(helper.Name) is null
                    ? helper.Name
                    : null);
            if (written == body)
                continue;
            site.Holder[site.Key] = ExpressionSource.Prefix + written;
            changed = true;
        }

        return changed ? Written(document) : definitionJson;
    }

    private static Named NamedIn(WorkflowExpressionSite site)
    {
        var body = ExpressionSource.Strip(site.Text);
        IReadOnlyList<HelperNameUse> uses = body.Length <= ExpressionLimits.MaxExpressionLength
            ? [.. HelperExpressionIds.NameUses(body).Where(use => use is not HelperNameUse.OfDevice)]
            : [];
        return new Named(site, body, uses);
    }

    private async Task<IReadOnlySet<Guid>> ViewableAsync(
        Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        var accessible = await authorizationService.GetAccessibleDevicesFilterAsync(userId, cancellationToken)
            .ConfigureAwait(false);
        var viewable = await db.LogicalDevices.AsNoTracking()
            .Where(accessible)
            .Where(device => deviceIds.Contains(device.Id))
            .Select(device => device.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return currentUserAccessor.Principal is { } principal
            ? await authorizationService.FilterDevicesWithinPatScopeAsync(principal, viewable, cancellationToken).ConfigureAwait(false)
            : viewable.ToHashSet();
    }
}
