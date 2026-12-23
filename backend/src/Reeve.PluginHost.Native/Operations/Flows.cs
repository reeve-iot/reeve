using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginNative;
using FlowResultKind = Reeve.PluginNative.FlowResultKind;
using InstanceContracts = Reeve.PluginHost.Protocol.Plugins.InstanceContracts;

namespace Reeve.PluginHost.Native;

internal sealed class FlowOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
    {
        operations.Answered(NativeOperations.ConfigFlowStart);
        operations.Answered(NativeOperations.ConfigFlowSubmit);
        operations.Answered(NativeOperations.ConfigFlowEnded);
        operations.Answered(NativeOperations.RepairFlowStart);
        operations.Answered(NativeOperations.RepairFlowSubmit);
        operations.Answered(NativeOperations.ActionFlowStart, InstanceContracts.Actions);
        operations.Answered(NativeOperations.ActionFlowSubmit);
        operations.Answered(NativeOperations.ActionFlowEnded);
        operations.Answered(NativeOperations.OAuthRefreshContext);
    }
}

internal sealed partial class NativeFactory : IConfigFlowFactory, IRepairFlowFactory
{
    private NativePlugin? made;

    public ConfigFlowStep StartStep
    {
        get
        {
            RequireConfigFlow();
            return type.WithinAsync(
                NativeOperations.ConfigFlowStart,
                PoolDeadlines.Call,
                token => type.AskAsync(NativeOperations.ConfigFlowStart, Empty.Value, FlowWithoutHost.Services, token)).GetAwaiter().GetResult();
        }
    }

    public IReadOnlyCollection<IRepairFlow> RepairFlows => [.. (type.Table.Facts.RepairFlowIds ?? []).Select(id => new RepairFlow(type, made, id))];

    public async Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
    {
        RequireConfigFlow();
        var request = new ConfigFlowSubmitRequest(context.FlowId, context.UserId, stepId, FlowValues.Answers(answers), FlowValues.Prior(context.PriorStepAnswers))
        {
            OAuth = context.OAuth,
            PendingPluginInstanceId = context.PendingPluginInstanceId,
        };
        return FlowValues.Result(await type.AskAsync(NativeOperations.ConfigFlowSubmit, request, context.HostServices, ct).ConfigureAwait(false));
    }

    public async ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
    {
        RequireConfigFlow();
        if (type.Answers(NativeOperations.ConfigFlowEnded))
        {
            await type.AskAsync(NativeOperations.ConfigFlowEnded, new ConfigFlowEndedRequest(flowId, reason), FlowWithoutHost.Services, cancellationToken).ConfigureAwait(false);
        }
    }

    private void RequireConfigFlow()
    {
        if (!type.Answers(NativeOperations.ConfigFlowStart))
        {
            throw new PoolCallException(PluginCallCodes.CapabilityMissing, $"The plugin type {PluginTypeId} has no config flow.");
        }
    }

    private sealed class RepairFlow(NativeType type, NativePlugin? plugin, string id) : IRepairFlow
    {
        public string RepairFlowId => id;

        public ConfigFlowStep StartStep =>
            type.WithinAsync(
                NativeOperations.RepairFlowStart,
                PoolDeadlines.Call,
                token => AskAsync(NativeOperations.RepairFlowStart, new RepairFlowStartRequest(id), plugin?.Host.Services ?? FlowWithoutHost.Services, token)).GetAwaiter().GetResult();

        public async Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, RepairFlowContext context, CancellationToken cancellationToken)
        {
            var request = new RepairFlowSubmitRequest(
                id,
                context.FlowId,
                context.UserId,
                context.PluginInstanceId,
                context.IssueId,
                stepId,
                FlowValues.Answers(answers),
                FlowValues.Prior(context.PriorStepAnswers));
            return FlowValues.Result(await AskAsync(NativeOperations.RepairFlowSubmit, request, context.HostServices, cancellationToken).ConfigureAwait(false));
        }

        private Task<TResponse> AskAsync<TRequest, TResponse>(NativeOperation<TRequest, TResponse> operation, TRequest request, IPluginHostServices services, CancellationToken cancellationToken)
            where TRequest : class
            where TResponse : class =>
            plugin is null
                ? type.AskAsync(operation, request, services, cancellationToken)
                : plugin.AskAsync(operation, request, cancellationToken, services: services);
    }
}

internal sealed partial class NativePlugin : IInstanceActionFlowProvider
{
    public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows => [.. (Menu().Actions ?? []).Select(action => new ActionFlow(this, action))];

    private async Task RegisterRefreshContextAsync(CancellationToken cancellationToken)
    {
        if (type.Answers(NativeOperations.OAuthRefreshContext)
            && (await AskAsync(NativeOperations.OAuthRefreshContext, Empty.Value, cancellationToken).ConfigureAwait(false)).Context is { } context)
        {
            OAuthRefreshContextRegistry.Register(InstanceId, context);
        }
    }

    private sealed class ActionFlow(NativePlugin plugin, MenuAction action) : IInstanceActionFlow
    {
        public string ActionId => action.ActionId;

        public string Label => action.Label;

        public string? RequiredClientCapability => action.RequiredClientCapability;

        public ConfigFlowStep StartStep =>
            plugin.Ask(NativeOperations.ActionFlowStart, new ActionFlowStartRequest(ActionId), PoolDeadlines.Call);

        public async Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
        {
            var request = new ActionFlowSubmitRequest(ActionId, context.FlowId, context.UserId, stepId, FlowValues.Answers(answers), FlowValues.Prior(context.PriorStepAnswers));
            return FlowValues.Result(await plugin.AskAsync(NativeOperations.ActionFlowSubmit, request, cancellationToken, services: context.HostServices).ConfigureAwait(false));
        }

        public async ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
        {
            if (plugin.type.Answers(NativeOperations.ActionFlowEnded))
            {
                await plugin.AskAsync(NativeOperations.ActionFlowEnded, new ActionFlowEndedRequest(ActionId, flowId, reason), cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

internal static class FlowValues
{
    public static IReadOnlyDictionary<string, JsonElement> Answers(IReadOnlyDictionary<string, object?> answers) =>
        answers.ToDictionary(pair => pair.Key, pair => Answer(pair.Value));

    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> Prior(IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> steps) =>
        steps.ToDictionary(step => step.Key, step => Answers(step.Value));

    public static ConfigFlowResult Result(FlowSubmitResponse answer) => answer.Kind switch
    {
        FlowResultKind.Next => new ConfigFlowResult.NextStep(answer.Step ?? throw Missing(answer, "step")),
        FlowResultKind.Finish => new ConfigFlowResult.Finish((answer.FinalConfig ?? new Dictionary<string, JsonElement>()).ToDictionary(pair => pair.Key, pair => (object?)pair.Value)),
        FlowResultKind.Retry => new ConfigFlowResult.Retry(answer.Message ?? throw Missing(answer, "message")),
        FlowResultKind.Error => new ConfigFlowResult.Error(answer.Message ?? throw Missing(answer, "message")),
        _ => new ConfigFlowResult.Poll(answer.StepId ?? throw Missing(answer, "stepId"), answer.IntervalMs ?? throw Missing(answer, "intervalMs")),
    };

    private static JsonElement Answer(object? value) => value switch
    {
        JsonElement element => element,
        string text => JsonSerializer.SerializeToElement(text, NativeJson.Info<string>()),
        null => JsonElement.Parse("null"),
        _ => PluginValues.ToElement(value),
    };

    private static InvalidOperationException Missing(FlowSubmitResponse answer, string member) =>
        new($"The plugin answered a flow step with {answer.Kind}, but without '{member}'.");
}

internal sealed class FlowWithoutHost : IPluginHostServices
{
    public static FlowWithoutHost Services { get; } = new();

    public IPluginAuditSink AuditSink => throw Missing();

    public IDeviceEventSink DeviceEvents => throw Missing();

    public IMemoryCache Cache => throw Missing();

    public ILogger Logger => LibraryRun.Logger;

    public IPluginIssueRegistry IssueRegistry => throw Missing();

    public IPluginDataProtector DataProtector => throw Missing();

    public string ReplicaId => throw Missing();

    public IReadOnlyCollection<string> GrantedPermissions => [];

    public PluginDeviceTypeScope GrantedDeviceTypes => PluginDeviceTypeScope.NoTypes;

    public T? TryGet<T>()
        where T : class => null;

    private static InvalidOperationException Missing() =>
        new("The start and the end of a flow have no access to the host. Ask it while a step is answered.");
}
