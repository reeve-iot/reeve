namespace Reeve.Application.Widgets;

public sealed class WidgetRepositoryNotFoundException(Guid repoId)
    : Exception($"Widget repository {repoId} was not found.");

public sealed class WidgetRepositoryInUseException(string name, IEnumerable<string> widgetIds)
    : Exception($"Widget repository '{name}' has installed widgets: {string.Join(", ", widgetIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))}. Uninstall them before deleting the repository.");

public sealed class WidgetNotFoundException(string widgetId)
    : Exception($"Widget '{widgetId}' was not found.");

public sealed class WidgetInstallationNotFoundException(Guid installationId)
    : Exception($"Widget installation {installationId} was not found.");

public sealed class WidgetUpdateRefusedException : Exception
{
    public const string NotListedCode = "widget.update.not-listed";

    public const string UpToDateCode = "widget.update.up-to-date";

    private WidgetUpdateRefusedException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public string Code { get; }

    public static WidgetUpdateRefusedException NotListed(string widgetId) => new(
        NotListedCode,
        $"The repository no longer lists widget '{widgetId}', so there is nothing to update it to. Sync the repository, or keep the installed release.");

    public static WidgetUpdateRefusedException UpToDate(string widgetId, string version) => new(
        UpToDateCode,
        $"Widget '{widgetId}' already runs release {version}, the one the repository lists.");
}

public sealed class WidgetTamperedOrUnavailableException(string widgetId)
    : Exception($"Widget '{widgetId}' is tampered or unavailable.");

public sealed class WidgetSdkIncompatibleException(string reason, string message, string requiredSdkVersion, string providedSdkVersion)
    : Exception(message)
{
    public string Reason { get; } = reason;

    public string RequiredSdkVersion { get; } = requiredSdkVersion;

    public string ProvidedSdkVersion { get; } = providedSdkVersion;
}

public sealed class InvalidWidgetManifestException(string reason)
    : Exception($"Invalid widget manifest: {reason}.");

public sealed class InvalidWidgetRepositoryUrlException(string url, string? reason = null, string? detail = null)
    : Exception(detail is null
        ? $"The URL '{url}' is not allowed. Use github.com, gitlab.com, or provide an absolute RawUrlTemplate containing both '{{branch}}' and '{{path}}' placeholders."
        : $"The URL '{url}' is not allowed. {detail}")
{
    public string? Reason { get; } = reason;
}
