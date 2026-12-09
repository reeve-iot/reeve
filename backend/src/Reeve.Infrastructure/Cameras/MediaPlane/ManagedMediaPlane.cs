using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class ManagedMediaPlaneOptions
{
    public const string SectionName = "MediaPlane";

    public bool? WebRtc { get; set; }

    public bool? Fmp4 { get; set; }

    public bool? Transcoding { get; set; }

    public bool? ForceTranscode { get; set; }
}

public static partial class ManagedMediaPlane
{
    public static StoredMediaPlaneSwitches Defaults { get; } = new(WebRtc: true, Fmp4: true, Transcoding: true, ForceTranscode: false);

    public static ManagedFeatureBinding<ManagedMediaPlaneOptions, StoredMediaPlaneSwitches> Binding { get; } = new(
        ManagedMediaPlaneOptions.SectionName,
        Validate,
        Build,
        Changed,
        (section, _) => section.Get<ManagedMediaPlaneOptions>() ?? new ManagedMediaPlaneOptions());

    public static IReadOnlyList<string> Validate(ManagedMediaPlaneOptions options)
    {
        var switches = Build(options);
        return switches.ForceTranscode && !switches.Transcoding
            ? ["ForceTranscode requires Transcoding: re-encoding cannot be forced while it is switched off"]
            : [];
    }

    public static StoredMediaPlaneSwitches Build(ManagedMediaPlaneOptions options) => new(
        options.WebRtc ?? Defaults.WebRtc,
        options.Fmp4 ?? Defaults.Fmp4,
        options.Transcoding ?? Defaults.Transcoding,
        options.ForceTranscode ?? Defaults.ForceTranscode);

    private static Func<IServiceProvider, Action<StoredMediaPlaneSwitches>> Changed => services =>
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger($"Reeve.Managed.{FeatureKeys.MediaPlane}");
        return switches => LogManagedSwitches(logger, switches.WebRtc, switches.Fmp4, switches.Transcoding, switches.ForceTranscode);
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "The managed media-plane switches declare WebRTC {WebRtc}, fMP4 {Fmp4}, transcoding {Transcoding} and forced re-encoding {ForceTranscode}.")]
    private static partial void LogManagedSwitches(ILogger logger, bool webRtc, bool fmp4, bool transcoding, bool forceTranscode);
}
