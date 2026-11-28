namespace Reeve.Mobile.Core.Abstractions;

public enum PasskeyOutcome
{
    Success,

    Cancelled,

    Unavailable,

    Failed,

    AlreadyRegistered,
}

public sealed record PasskeyResult(PasskeyOutcome Outcome, string? ResponseJson, string? Diagnostic);

public interface IPasskeyAuthenticator
{
    bool IsSupported { get; }

    Task<PasskeyResult> GetAssertionAsync(string requestJson, CancellationToken cancellationToken = default);

    Task<PasskeyResult> CreateCredentialAsync(string requestJson, CancellationToken cancellationToken = default);
}

public static class PasskeyAttempt
{
    public const string NoForegroundActivity = "no_foreground_activity";

    public const string NoCredentialManager = "no_credential_manager";

    public const string UnexpectedResponse = "unexpected_response_type";

    public const string UnknownError = "unknown";

    public static PasskeyResult Unavailable(string? diagnostic) =>
        new(PasskeyOutcome.Unavailable, null, string.IsNullOrWhiteSpace(diagnostic) ? UnknownError : diagnostic);

    public static PasskeyResult Describe(
        IReadOnlyDictionary<string, PasskeyOutcome> errorClassOutcomes,
        string? errorClassName,
        string? responseJson)
    {
        ArgumentNullException.ThrowIfNull(errorClassOutcomes);

        if (!string.IsNullOrEmpty(errorClassName))
        {
            var outcome = errorClassOutcomes.TryGetValue(errorClassName, out var mapped)
                ? mapped
                : PasskeyOutcome.Failed;

            return new PasskeyResult(outcome, null, errorClassName);
        }

        return string.IsNullOrWhiteSpace(responseJson)
            ? new PasskeyResult(PasskeyOutcome.Failed, null, UnexpectedResponse)
            : new PasskeyResult(PasskeyOutcome.Success, responseJson, null);
    }
}
