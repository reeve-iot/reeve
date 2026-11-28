namespace Reeve.PluginAbstractions.Repairs;

/// <summary>The host-supplied registry through which a plugin raises and clears repair issues. Idempotent
/// per (PluginInstanceId, Code, optional Subject): a re-raise updates the existing alert instead of duplicating it.</summary>
public interface IPluginIssueRegistry
{
    /// <summary>Raises or refreshes an issue for <paramref name="code"/> (updates the existing alert;
    /// no duplicate). Metadata is capped at 32 KB on serialise and holds JSON-shaped values only (a string, a boolean, a number,
    /// null or a JsonElement); <paramref name="fixHint"/> Markdown is host-sanitised.</summary>
    Task RaiseIssueAsync(
        string code,
        IssueSeverity severity,
        string message,
        string? fixHint = null,
        string? repairFlowId = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        CancellationToken cancellationToken = default);

    /// <summary>Raises or refreshes an issue report; the default forwards without its Subject or DocsUrl.
    /// The host throws ArgumentException for a non-blank Subject on a core-mapped code.</summary>
    Task RaiseIssueAsync(IssueReport report, CancellationToken cancellationToken) =>
        RaiseIssueAsync(report.Code, report.Severity, report.Message, report.FixHint, report.RepairFlowId, report.Metadata, cancellationToken);

    /// <summary>Clears an open issue for <paramref name="code"/>; a no-op (never throws) if none exists.
    /// An operator's snooze or silence outlives the clear: a later raise of the same code is suppressed as before.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "ApiDesign",
        "RS0027",
        Justification = "This shipped optional-token signature stays binary-compatible; the additive subject overload follows the established code, subject, token order.")]
    Task ClearIssueAsync(string code, CancellationToken cancellationToken = default);

    /// <summary>Clears a subject-scoped issue; the default clears the no-subject issue. The host throws
    /// ArgumentException for a core-mapped code with a subject.</summary>
    Task ClearIssueAsync(string code, string? subject, CancellationToken cancellationToken) =>
        ClearIssueAsync(code, cancellationToken);
}
