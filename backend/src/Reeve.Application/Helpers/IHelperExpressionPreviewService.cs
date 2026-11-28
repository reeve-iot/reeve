namespace Reeve.Application.Helpers;

public interface IHelperExpressionPreviewService
{
    Task<HelperExpressionPreviewResult> PreviewAsync(string expressionBody, CancellationToken cancellationToken);
}

public sealed record HelperExpressionPreviewResult(
    bool Ok,
    object? Value,
    string? Type,
    HelperExpressionPreviewError? Error);

public sealed record HelperExpressionPreviewError(string Message, int? Position, string? Suggestion);
