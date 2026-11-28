using System.Text.Json;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Automations;

public static class ReeveExpressionNamespaces
{
    public static IReadOnlyList<WorkflowExpressionNamespace> All => [Trigger];

    internal const string PayloadTerm = "Json?";

    public static WorkflowExpressionNamespace Trigger { get; } = new(
        "trigger",
        1,
        new TriggerStaticCheck(),
        (scope, _) => Task.FromResult<IExpressionNamespaceResolver>(new TriggerResolver(scope.TriggerId, scope.TriggerEnvelope)))
    {
        AnswerVersion = 1,
    };

    private sealed class TriggerStaticCheck : IExpressionNamespaceStaticCheck
    {
        public string Namespace => "trigger";

        public NamespacePathCheckAnswer CheckWithKeyType(IReadOnlyList<string> segments) => segments switch
        {
            [TriggerEnvelope.IdKey] => new(NamespacePathCheck.Yes, "String?"),
            [TriggerEnvelope.FiredAtKey] => new(NamespacePathCheck.Yes, "DateTime?"),
            [{ Length: > 0 }] => new(NamespacePathCheck.Yes, PayloadTerm),
            _ => NamespacePathCheckAnswer.No,
        };
    }

    private sealed class TriggerResolver(Guid? triggerId, TriggerEnvelope? envelope) : IExpressionNamespaceResolver
    {
        public string Namespace => "trigger";

        public ResolveResult Resolve(string[] segments) => segments[0] switch
        {
            TriggerEnvelope.IdKey => ResolveResult.Resolved(triggerId?.ToString()),
            TriggerEnvelope.FiredAtKey => ResolveResult.Resolved(envelope?.FiredAtUtc),
            var key => ResolveResult.Resolved(
                envelope is not null && envelope.Payload.TryGetValue(key, out var value) ? AsJson(value) : null),
        };

        private static JsonElement? AsJson(object? value) => value switch
        {
            null => null,
            JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
            JsonElement element => element,
            _ => JsonSerializer.SerializeToElement(value),
        };
    }
}
