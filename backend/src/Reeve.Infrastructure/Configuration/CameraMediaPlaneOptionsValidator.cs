using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class CameraMediaPlaneOptionsValidator(
    IConfiguration configuration, ILogger<CameraMediaPlaneOptionsValidator> logger) : IValidateOptions<CameraMediaPlaneOptions>
{
    internal static readonly IReadOnlyList<string> LeftoverKeys =
    [
        "Enabled", "ControlAddress", "SignallingAddress", "RemuxAddress", "RtspAddress", "Username", "Password",
        "Password_FILE", "Password_REF", "IngestSecret", "IngestSecret_FILE", "IngestSecret_REF", "PlaneReadTimeout", "IngestBudget", "WhepWait",
        "EncoderHardware",
    ];

    public ValidateOptionsResult Validate(string? name, CameraMediaPlaneOptions options)
    {
        var failures = new List<string>();
        var leftovers = LeftoverKeys
            .Where(key => configuration[$"{CameraMediaPlaneOptions.SectionName}:{key}"] is not null)
            .Select(key => $"{CameraMediaPlaneOptions.SectionName}:{key}")
            .ToList();
        if (leftovers.Count > 0)
        {
            failures.Add(
                $"{string.Join(", ", leftovers)} {(leftovers.Count == 1 ? "is" : "are")} not read: Reeve deploys the media plane "
                + "itself, as an application, and finds its address, password and settings there. Remove these settings, "
                + "start again and deploy the media plane in Integrations > Media Plane.");
        }

        for (var index = 0; index < options.ViewerStunUrls.Count; index++)
        {
            var value = options.ViewerStunUrls[index];
            if (!string.IsNullOrWhiteSpace(value) && !ViewerStunUrl.IsValid(value))
            {
                logger.LogWarning("Dropping invalid Cameras:MediaPlane:ViewerStunUrls entry at index {Index}; the valid entries are kept.", index);
            }
        }

        if (options.PathReadyWait < TimeSpan.Zero || options.PathReadyWait > CameraMediaPlaneOptions.MaxPathReadyWait)
        {
            failures.Add(
                $"{CameraMediaPlaneOptions.SectionName}:PathReadyWait must be between zero and {CameraMediaPlaneOptions.MaxPathReadyWait}.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
