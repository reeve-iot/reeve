using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

public sealed record PluginConfigFieldResponse(
    string Name,
    string Label,
    string Type,
    bool Required,
    bool Sensitive,
    string? DefaultValue,
    string? Description)
{
    /// <summary>The choices of a <c>Select</c> field; null for every other type.</summary>
    public IReadOnlyCollection<PluginConfigFieldOptionResponse>? Options { get; init; }
}

public sealed record PluginConfigFieldOptionResponse(string Value, string Label);
