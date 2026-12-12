using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Application.Automations;

public static class PropertyBindingCheck
{
    public static async Task<IReadOnlyList<(string Parameter, DeviceTargetRefusal Refusal)>> JudgeAsync(
        string? workflowInputParametersJson, string? automationInputParametersJson, IPropertyTargetDeviceTypes devices,
        CancellationToken cancellationToken)
    {
        if (!CanvasSignature.TryRead(workflowInputParametersJson, null, out var signature, out _) || signature is null)
            return [];

        var declared = new List<(string Name, PortTerm Argument, ChannelAtom? Channel)>();
        var subtypes = new List<(string Name, DeviceType Required)>();
        foreach (var input in signature.Inputs)
        {
            if (PropertyTargetCheck.TryReadSiteTerm(input.Type.ToString(), out var argument, out _, out var channel))
                declared.Add((input.Name, argument, channel));
            else if (DeviceSubtypeCheck.TryReadSiteTerm(input.Type.ToString(), out var required))
                subtypes.Add((input.Name, required));
        }

        if (declared.Count == 0 && subtypes.Count == 0)
            return [];

        var bindings = ReadBindings(automationInputParametersJson, out var unreadable);
        var refusals = new List<(string, DeviceTargetRefusal)>();
        var sites = ReadPropertySites(declared, bindings, unreadable, refusals);
        var subtypeSites = ReadSubtypeSites(subtypes, bindings, unreadable);

        if (sites.Count == 0 && subtypeSites.Count == 0)
            return refusals;

        var types = await devices.ReadLiveAsync(
                [.. sites.Select(site => site.Target.DeviceId).Concat(subtypeSites.Select(site => site.DeviceId)).Distinct()],
                cancellationToken)
            .ConfigureAwait(false);
        refusals.AddRange(PropertyTargetCheck.Judge(sites, WorkflowValidationPhase.Save, types));
        refusals.AddRange(DeviceSubtypeCheck.Judge(subtypeSites, WorkflowValidationPhase.Save, types));
        return refusals;
    }

    private static List<PropertyTargetSite<string>> ReadPropertySites(
        List<(string Name, PortTerm Argument, ChannelAtom? Channel)> declared,
        Dictionary<string, JsonElement> bindings,
        string? unreadable,
        List<(string, DeviceTargetRefusal)> refusals)
    {
        var sites = new List<PropertyTargetSite<string>>();
        foreach (var (name, argument, channel) in declared)
        {
            if (unreadable is not null)
            {
                refusals.Add((name, PropertyTargetCheck.Malformed(unreadable)));
                continue;
            }

            if (!bindings.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
                continue;

            if (PropertyTargets.TryRead(value, out var target, out var refusal))
                sites.Add(new(name, target, argument, channel));
            else
                refusals.Add((name, PropertyTargetCheck.Malformed(refusal)));
        }

        return sites;
    }

    private static List<DeviceSubtypeSite<string>> ReadSubtypeSites(
        List<(string Name, DeviceType Required)> subtypes,
        Dictionary<string, JsonElement> bindings,
        string? unreadable)
    {
        var subtypeSites = new List<DeviceSubtypeSite<string>>();
        foreach (var (name, required) in subtypes)
        {
            if (unreadable is null && bindings.TryGetValue(name, out var value) && DeviceSubtypeCheck.TryReadIds(value, out var ids))
                subtypeSites.AddRange(ids.Select(id => new DeviceSubtypeSite<string>(name, id, required)));
        }

        return subtypeSites;
    }

    private static Dictionary<string, JsonElement> ReadBindings(string? json, out string? unreadable)
    {
        var bindings = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        unreadable = null;
        if (string.IsNullOrWhiteSpace(json))
            return bindings;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                unreadable = "The automation's inputs are not a JSON object, so no property target can be read from them.";
                return bindings;
            }

            foreach (var member in document.RootElement.EnumerateObject())
                bindings[member.Name] = member.Value.Clone();
        }
        catch (JsonException)
        {
            unreadable = "The automation's inputs are not valid JSON, so no property target can be read from them.";
        }

        return bindings;
    }
}
