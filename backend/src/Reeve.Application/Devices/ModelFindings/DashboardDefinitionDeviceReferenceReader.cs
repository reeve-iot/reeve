using System.Text.Json;

namespace Reeve.Application.Devices.ModelFindings;

public sealed record DashboardDeviceReference(Guid DeviceId, string? PropertyKey, string Path);

public sealed record DashboardHelperReference(Guid HelperId, string Path);

public static class DashboardDefinitionDeviceReferenceReader
{
    private static readonly HashSet<string> HelperWidgetTypes = new(StringComparer.Ordinal) { "helperBoolean", "helperNumber", "helperCounter" };

    public static IReadOnlyList<DashboardDeviceReference> Read(string? definitionJson) => ReadAll(definitionJson).Devices;

    public static IReadOnlySet<Guid> ReadScenes(string? definitionJson)
    {
        var scenes = new HashSet<Guid>();
        if (string.IsNullOrWhiteSpace(definitionJson)) return scenes;

        try
        {
            using var document = JsonDocument.Parse(definitionJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && TryGetProperty(document.RootElement, "rootContainer", out var root))
            {
                Walk(root, "root", (widget, _) =>
                {
                    if (StringProperty(widget, "type") == "scene" && Guid.TryParse(StringProperty(widget, "sceneId"), out var sceneId))
                        scenes.Add(sceneId);
                });
            }
        }
        catch (JsonException)
        {
            return scenes;
        }

        return scenes;
    }

    public static (IReadOnlyList<DashboardDeviceReference> Devices, IReadOnlyList<DashboardHelperReference> Helpers) ReadAll(string? definitionJson)
    {
        if (string.IsNullOrWhiteSpace(definitionJson)) return ([], []);

        try
        {
            using var document = JsonDocument.Parse(definitionJson);
            var references = new List<DashboardDeviceReference>();
            var helpers = new List<DashboardHelperReference>();
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && TryGetProperty(document.RootElement, "rootContainer", out var root))
            {
                Walk(root, "root", (widget, path) => ReadWidget(widget, path, references, helpers));
            }
            return (references, helpers);
        }
        catch (JsonException)
        {
            return ([], []);
        }
    }

    private static void Walk(JsonElement container, string parentPath, Action<JsonElement, string> visit)
    {
        if (container.ValueKind != JsonValueKind.Object) return;
        var path = ChildPath(parentPath, StringProperty(container, "id"));

        if (TryGetProperty(container, "widgets", out var widgets) && widgets.ValueKind == JsonValueKind.Array)
        {
            foreach (var widget in widgets.EnumerateArray()) visit(widget, path);
        }

        if (TryGetProperty(container, "children", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var child in children.EnumerateArray()) Walk(child, $"{path}/child[{index++}]", visit);
        }
    }

    private static void ReadWidget(JsonElement widget, string containerPath, List<DashboardDeviceReference> references,
        List<DashboardHelperReference> helpers)
    {
        if (widget.ValueKind != JsonValueKind.Object) return;
        if (HasInvalidStringProperty(widget, "id") || HasInvalidStringProperty(widget, "type")) return;
        var type = StringProperty(widget, "type");
        var widgetPath = ChildPath(containerPath, StringProperty(widget, "id") ?? type ?? "widget");

        if (type is not null && HelperWidgetTypes.Contains(type))
        {
            if (Guid.TryParse(StringProperty(widget, "helperId"), out var helperId) && helperId != Guid.Empty)
                helpers.Add(new DashboardHelperReference(helperId, widgetPath));
            return;
        }

        if (type == "device")
        {
            AddReference(widget, "deviceId", null, widgetPath, references);
            return;
        }

        if (type == "camera")
        {
            ReadCameras(widget, widgetPath, references);
            return;
        }

        if (type is not ("historicalChart" or "statisticsTable")
            || !TryGetProperty(widget, "series", out var series)
            || series.ValueKind != JsonValueKind.Array) return;

        ReadSeries(series, widgetPath, references);
    }

    private static void ReadCameras(JsonElement widget, string widgetPath, List<DashboardDeviceReference> references)
    {
        if (TryGetProperty(widget, "cameras", out var cameras) && cameras.ValueKind == JsonValueKind.Array)
        {
            var cameraIndex = 0;
            foreach (var camera in cameras.EnumerateArray())
            {
                if (camera.ValueKind == JsonValueKind.Object
                    && !HasInvalidStringProperty(camera, "id")
                    && !HasInvalidStringProperty(camera, "source")
                    && StringProperty(camera, "source") == "device")
                {
                    var cameraPath = ChildPath(widgetPath, StringProperty(camera, "id") ?? $"camera[{cameraIndex}]");
                    AddReference(camera, "deviceId", null, cameraPath, references);
                }
                cameraIndex++;
            }
        }
    }

    private static void ReadSeries(JsonElement series, string widgetPath, List<DashboardDeviceReference> references)
    {
        var index = 0;
        foreach (var item in series.EnumerateArray())
        {
            if (HasInvalidStringProperty(item, "id") || HasInvalidStringProperty(item, "metricName"))
            {
                index++;
                continue;
            }
            var seriesPath = ChildPath(widgetPath, StringProperty(item, "id") ?? $"series[{index}]");
            AddReference(item, "deviceId", StringProperty(item, "metricName"), seriesPath, references);
            index++;
        }
    }

    private static void AddReference(JsonElement item, string deviceIdProperty, string? propertyKey, string path,
        List<DashboardDeviceReference> references)
    {
        var id = StringProperty(item, deviceIdProperty);
        if (Guid.TryParse(id, out var deviceId) && deviceId != Guid.Empty)
            references.Add(new DashboardDeviceReference(deviceId, propertyKey, path));
    }

    private static string? StringProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !TryGetProperty(element, name, out var value)) return null;
        return StoredJsonString.Read(value);
    }

    private static bool HasInvalidStringProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && TryGetProperty(element, name, out var value)
        && value.ValueKind == JsonValueKind.String
        && StringProperty(element, name) is null;

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        try { return element.TryGetProperty(name, out value); }
        catch (InvalidOperationException)
        {
            value = default;
            return false;
        }
    }

    private static string ChildPath(string parent, string? segment) =>
        string.IsNullOrWhiteSpace(segment) ? parent : $"{parent}/{segment}";
}
