using System.Text.Json;
using Reeve.Contracts;
using Reeve.PluginPackaging;

namespace Reeve.Application.Versioning;

public static class WidgetSdkCompatibility
{
    public const string InvalidManifestCode = "invalid_manifest";

    private const string FloorProperty = "minSdkVersion";

    private static readonly string[] OtherRequirements = ["minBackendVersion", "maxBackendVersion", "compatibility", "builds"];

    public static WidgetSdkCompatibilityDto? Judge(string? widgetJson, string widgetName, IHostRuntimeVersion host)
    {
        var (floor, error) = Read(widgetJson);
        var provided = host.SdkVersion.ToString();
        if (error is not null)
            return new WidgetSdkCompatibilityDto(false, InvalidManifestCode, null, provided, $"Invalid widget manifest: {error}");
        if (floor is not { } required)
            return null;

        var verdict = SdkCompatibility.Judge(host.SdkVersion, required);
        var admitted = verdict.IsCompatible || (host.WarnOnFloor && verdict.IsWarnable);
        return new WidgetSdkCompatibilityDto(
            admitted,
            verdict.ReasonCode,
            required.ToString(),
            provided,
            verdict.IsCompatible ? null : Explain(widgetName, required, host.SdkVersion, verdict));
    }

    public static string? ManifestError(string? widgetJson) => Read(widgetJson).Error;

    public static bool NeedsJudging(string? widgetJson) => Read(widgetJson) is not (null, null);

    private static string Explain(string widgetName, SemVer required, SemVer provided, SdkCompatibilityVerdict verdict)
    {
        var remedy = verdict.UpgradingReeveCures
            ? $"Upgrade Reeve to a release that provides SDK {required}."
            : $"Ask the widget's publisher for a release built for Reeve SDK {provided.Major}.x.";
        return $"Widget '{widgetName}' needs Reeve SDK {required} or newer in the {required.Major}.x line; "
            + $"this Reeve provides SDK {provided}. {remedy}";
    }

    private static (SemVer? Floor, string? Error) Read(string? widgetJson)
    {
        var json = widgetJson?.TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(json))
            return default;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(FloorProperty, out _))
                return default;
            if (OtherRequirements.FirstOrDefault(name => root.TryGetProperty(name, out _)) is { } other)
                return (null, $"The manifest declares both 'minSdkVersion' and '{other}'. A widget that names the SDK it needs "
                    + $"declares no other requirement; remove '{other}' and keep 'minSdkVersion'.");
        }
        catch (JsonException)
        {
            return default;
        }

        var reading = PluginBuildsReader.Read(json);
        return reading.InvalidDetail is { } invalid ? (null, invalid) : (reading.Builds[0].SdkFloor, null);
    }
}
