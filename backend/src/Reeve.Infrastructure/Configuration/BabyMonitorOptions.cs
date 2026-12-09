using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class BabyMonitorOptions
{
    public const string SectionName = "BabyMonitor";
    public bool Enabled { get; set; }
    [Range(3, 600)] public int SessionTtlSeconds { get; set; } = 90;
    [Range(1, 300)] public int HeartbeatIntervalSeconds { get; set; } = 30;
    [Range(200, 2000)] public int EvaluatorTickMilliseconds { get; set; } = 1000;
    [Range(1, 300)] public int ProfileRefreshSeconds { get; set; } = 5;
    [Range(2, 600)] public int HealthFailingSeconds { get; set; } = 60;
    [Range(5, 300)] public int PictureProbeIntervalSeconds { get; set; } = 30;
    [Range(0, 86400)] public int PictureProbeWarmupSeconds { get; set; } = 180;
    [Range(1, 300)] public int CameraIndexRefreshSeconds { get; set; } = 10;
    [Range(1, 3600)] public int TestAlertCooldownSeconds { get; set; } = 30;
    [Range(1, 64)] public int MaxSessionsPerProfile { get; set; } = 16;
}

[OptionsValidator]
public sealed partial class BabyMonitorOptionsAnnotationsValidator : IValidateOptions<BabyMonitorOptions>;
