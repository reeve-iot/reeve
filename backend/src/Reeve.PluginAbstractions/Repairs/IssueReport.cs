namespace Reeve.PluginAbstractions.Repairs;

/// <summary>Describes a plugin issue, optionally scoped to a subject such as a device or node id.</summary>
public sealed record IssueReport
{
    private string? docsUrl;

    public required string Code { get; init; }
    public required IssueSeverity Severity { get; init; }
    public required string Message { get; init; }
    public string? FixHint { get; init; }
    public string? RepairFlowId { get; init; }
    /// <summary>Extra detail for the alert, holding JSON-shaped values only: a string, a boolean, a number, null or a JsonElement.</summary>
    public IReadOnlyDictionary<string, object?>? Metadata { get; init; }
    /// <summary>Scopes the alert to one device or node; the host refuses a non-blank value on a core-mapped code.</summary>
    public string? Subject { get; init; }

    /// <summary>An optional absolute HTTPS documentation link shown with the alert.</summary>
    public string? DocsUrl
    {
        get => docsUrl;
        init => docsUrl = ValidateDocsUrl(value);
    }

    private static string? ValidateDocsUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("DocsUrl must be an absolute HTTPS URL.", nameof(value));
        }
        return trimmed;
    }
}
