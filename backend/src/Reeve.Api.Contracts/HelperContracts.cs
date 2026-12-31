using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;
using ReeveWorkflow.Abstractions;

namespace Reeve.Contracts;

/// <summary>String-typed helper type tag; the string mirrors the entity enum names but is kept stable as
/// the wire contract, so a caller names a type without a domain dependency.</summary>
public static class HelperTypes
{
    public const string Boolean = "Boolean";
    public const string Number = "Number";
    public const string Counter = "Counter";
    public const string DateTime = "DateTime";
    public const string ExpressionDerived = "ExpressionDerived";
}

/// <summary>Helper read model.</summary>
public sealed record HelperDto(
    Guid Id,
    string Type,
    string Name,
    string DisplayName,
    string ValueJson,
    string ConfigJson,
    Guid? AttachedToLogicalDeviceId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string? ExpressionBody = null,
    int EvaluationDebounceMs = 100,
    IReadOnlyList<string>? Dependencies = null,
    string LastEvaluationStatus = "Unknown",
    string? LastEvaluationDetail = null,
    DateTimeOffset? LastEvaluationStatusChangedAtUtc = null,
    string? ResultType = null,
    long Version = 0);

/// <summary>The value of a helper after a change, pushed to the browsers that may read helpers. A receiver keeps it
/// only when <see cref="Version"/> is above the version it holds.</summary>
public sealed record HelperValueChangedEvent(
    Guid Id,
    string ValueJson,
    string LastEvaluationStatus,
    string? LastEvaluationDetail,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? LastEvaluationStatusChangedAtUtc,
    long Version);

/// <summary>Helper create request.</summary>
public sealed record CreateHelperRequest(
    [StringLength(256)] [NoControlCharacters] string Type,
    [StringLength(200)] [NoControlCharacters] string Name,
    [StringLength(200)] [NoControlCharacters] string DisplayName,
    [UnboundedText("free-form JSON payload")] string? ValueJson,
    [UnboundedText("free-form JSON payload")] string? ConfigJson,
    Guid? AttachedToLogicalDeviceId,
    [StringLength(ExpressionLimits.MaxExpressionLength)] string? ExpressionBody = null,
    [Range(0, 600_000)] int EvaluationDebounceMs = 100,
    [StringLength(64)] [NoControlCharacters] string? ResultType = null);

/// <summary>Helper update request.</summary>
public sealed record UpdateHelperRequest(
    [StringLength(200)] [NoControlCharacters] string DisplayName,
    [UnboundedText("free-form JSON payload")] string? ConfigJson,
    [StringLength(ExpressionLimits.MaxExpressionLength)] string? ExpressionBody = null,
    [Range(0, 600_000)] int? EvaluationDebounceMs = null,
    [StringLength(64)] [NoControlCharacters] string? ResultType = null,
    [StringLength(256)] [NoControlCharacters] string? Type = null,
    [UnboundedText("free-form JSON payload")] string? ValueJson = null);

public sealed record SetHelperValueRequest([UnboundedText("free-form JSON payload")] string ValueJson);

public sealed record IncrementHelperRequest(long Delta);

public sealed record HelperErrorResponse(string ErrorCode, string Message);

/// <summary>Why a helper's type did not change: everything that holds it up.</summary>
public sealed record HelperTypeChangeRefusedResponse(string ErrorCode, string Message, IReadOnlyList<HelperTypeChangeBlockerDto> Blockers);

/// <summary>One blocker; <see cref="Code"/> names what holds the change up, for example <c>version-does-not-compile</c>,
/// <c>unfinished-run</c>, <c>set-helper-value-node</c>, <c>state-change-trigger</c> or <c>wait-for-trigger-node</c>.</summary>
public sealed record HelperTypeChangeBlockerDto(string Code, string Subject, string Detail);

/// <summary>Preview a candidate expression body before saving it.</summary>
public sealed record PreviewHelperExpressionRequest(
    [StringLength(ExpressionLimits.MaxExpressionLength)] string ExpressionBody);

/// <summary>Result of a preview. <see cref="Type"/> names the value kind produced — the only way to learn
/// what a body returns, since an expression helper's type is whatever it last evaluated to.</summary>
public sealed record PreviewHelperExpressionResponse(
    bool Ok,
    object? Value,
    string? Type,
    PreviewHelperExpressionError? Error);

public sealed record PreviewHelperExpressionError(string Message, int? Position, string? Suggestion);
