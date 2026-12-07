using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

/// <summary>Response body for <c>POST /api/alerts/{id}/repair/start</c>.</summary>
public sealed record RepairFlowStartResponse(string FlowId, ConfigFlowStepDto Step);

/// <summary>Request body for <c>POST /api/alerts/{id}/repair/{flowId}/submit</c>.</summary>
public sealed record RepairFlowSubmitRequest([StringLength(256)] [NoControlCharacters] string StepId, IReadOnlyDictionary<string, object?> Answers);

/// <summary>Repair-flow submit response: exactly one of Step / Done / Retry / Error / Poll is non-default.</summary>
public sealed class RepairFlowSubmitResponse
{
    public ConfigFlowStepDto? Step { get; init; }
    public bool Done { get; init; }
    public bool Retry { get; init; }
    public bool Error { get; init; }
    public string? Message { get; init; }
    public bool Poll { get; init; }
    public int? PollIntervalMs { get; init; }
    public string? StepId { get; init; }
}
