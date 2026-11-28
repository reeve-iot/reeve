using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Configuration;

public sealed class CameraMediaPlaneOptionsValidator(ILogger<CameraMediaPlaneOptionsValidator> logger) : IValidateOptions<CameraMediaPlaneOptions>
{
    public ValidateOptionsResult Validate(string? name, CameraMediaPlaneOptions options)
    {
        for (var index = 0; index < options.ViewerStunUrls.Count; index++)
        {
            var value = options.ViewerStunUrls[index];
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (!ViewerStunUrl.IsValid(value))
            {
                logger.LogWarning("Dropping invalid Cameras:MediaPlane:ViewerStunUrls entry at index {Index}; the valid entries are kept.", index);
            }
        }

        return options.PathReadyWait < TimeSpan.Zero || options.PathReadyWait > CameraMediaPlaneOptions.MaxPathReadyWait
            ? ValidateOptionsResult.Fail(
                $"{CameraMediaPlaneOptions.SectionName}:PathReadyWait must be between zero and {CameraMediaPlaneOptions.MaxPathReadyWait}.")
            : ValidateOptionsResult.Success;
    }
}
