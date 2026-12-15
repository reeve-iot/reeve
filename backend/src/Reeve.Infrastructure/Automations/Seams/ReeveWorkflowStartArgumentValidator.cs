using Reeve.Contracts.Devices;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Automations.Seams;

internal sealed class ReeveWorkflowStartArgumentValidator(IServiceScopeFactory scopeFactory) : IWorkflowStartArgumentValidator
{
    public async ValueTask<IReadOnlyList<WorkflowValidationFinding>> ValidateAsync(
        WorkflowStartArgumentsRequest request, CancellationToken cancellationToken)
    {
        var properties = new List<PropertyTargetSite<string>>();
        var subtypes = new List<DeviceSubtypeSite<string>>();
        foreach (var argument in request.Arguments)
        {
            if (PropertyTargetCheck.TryReadSiteTerm(argument.Term, out var x, out _, out var channel))
                AddProperty(properties, argument, x, channel);
            else if (DeviceSubtypeCheck.TryReadSiteTerm(argument.Term, out var required))
                subtypes.AddRange(DeviceIds(argument).Select(id => new DeviceSubtypeSite<string>(argument.Parameter, id, required)));
        }

        if (properties.Count == 0 && subtypes.Count == 0)
            return [];

        await using var scope = scopeFactory.CreateAsyncScope();
        var types = await scope.ServiceProvider.GetRequiredService<IPropertyTargetDeviceTypes>().ReadLiveAsync(
                [.. properties.Select(site => site.Target.DeviceId).Concat(subtypes.Select(site => site.DeviceId)).Distinct()],
                cancellationToken)
            .ConfigureAwait(false);
        return
        [
            .. PropertyTargetCheck.Judge(properties, WorkflowValidationPhase.Admission, types)
                .Select(r => new WorkflowValidationFinding(r.Refusal.Code, r.Refusal.Message) { Parameter = r.Site }),
            .. DeviceSubtypeCheck.Judge(subtypes, WorkflowValidationPhase.Admission, types)
                .Select(r => new WorkflowValidationFinding(r.Refusal.Code, r.Refusal.Message) { Parameter = r.Site }),
        ];
    }

    private static void AddProperty(List<PropertyTargetSite<string>> sites, WorkflowStartArgument argument, PortTerm x, ChannelAtom? channel)
    {
        switch (argument.Value)
        {
            case null:
                return;
            case PropertyRef target:
                sites.Add(new(argument.Parameter, target, x, channel));
                return;
            default:
                throw new InvalidOperationException(
                    $"Start argument '{argument.Parameter}' of {argument.Term} arrived as {argument.Value.GetType().Name}, not a {nameof(PropertyRef)}.");
        }
    }

    private static IEnumerable<Guid> DeviceIds(WorkflowStartArgument argument) => Flatten(argument, argument.Value);

    private static IEnumerable<Guid> Flatten(WorkflowStartArgument argument, object? value)
    {
        switch (value)
        {
            case null:
                yield break;
            case DeviceRef device:
                yield return device.Id;
                break;
            case System.Collections.IEnumerable items and not string:
                foreach (var item in items)
                    foreach (var id in Flatten(argument, item))
                        yield return id;
                break;
            default:
                throw new InvalidOperationException(
                    $"Start argument '{argument.Parameter}' of {argument.Term} arrived as {value.GetType().Name}, not a {nameof(DeviceRef)}.");
        }
    }
}
