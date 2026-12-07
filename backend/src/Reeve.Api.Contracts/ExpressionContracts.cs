using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;
using ReeveWorkflow.Abstractions;

namespace Reeve.Contracts;

public sealed record ExpressionContextSchemaResponse(
    IReadOnlyList<ExpressionContextSchemaNode> Namespaces);
