using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;
using ReeveWorkflow.Abstractions;

namespace Reeve.Contracts;

/// <summary>Tree returned by the autocomplete schema endpoint; <see cref="Children"/> is null/empty for
/// leaves, and the frontend treats absence as "no further dots".</summary>
public sealed record ExpressionContextSchemaNode(
    string Name,
    string Type,
    IReadOnlyList<ExpressionContextSchemaNode>? Children)
{
    /// <summary>Human-readable note shown beside the leaf in the editor's autocomplete popover.</summary>
    public string? Description { get; init; }

    /// <summary>What to show and to search by, when <see cref="Name"/> is not it.</summary>
    public string? Label { get; init; }

    /// <summary>The path segment an editor writes instead of <see cref="Name"/>: an id, which survives a rename.</summary>
    public string? Reference { get; init; }
}
