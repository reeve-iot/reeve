using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Reeve.Contracts;

namespace Reeve.Api.Http;

public sealed class LeanDeviceListWriter(IOptions<JsonOptions> mvcJsonOptions)
{
    public const string LeanView = "lean";
    public const string FullView = "full";

    public static bool TryParseView(string? view, out bool lean)
    {
        lean = string.Equals(view, LeanView, StringComparison.OrdinalIgnoreCase);
        return lean || string.IsNullOrEmpty(view) || string.Equals(view, FullView, StringComparison.OrdinalIgnoreCase);
    }

    private readonly JsonSerializerOptions options = new(mvcJsonOptions.Value.JsonSerializerOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public JsonResult Write(IEnumerable<TypedDeviceSummaryResponse> devices) =>
        new(devices.Select(Lean).ToArray(), options);

    private static TypedDeviceSummaryResponse Lean(TypedDeviceSummaryResponse device) =>
        device with { Capabilities = null, UnmappedProperties = [] };
}
