using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed class WorkloadGatewayOptions
{
    public const string SectionName = "Workloads:Gateway";

    [Range(1, 120)]
    public int HelloTimeoutSeconds { get; set; } = 10;

    [Range(1, 60)]
    public int ServerPingSeconds { get; set; } = 25;

    [Range(1, 10_000)]
    public int HandshakeRateLimitPermits { get; set; } = 20;

    [Range(1, 3600)]
    public int HandshakeRateLimitWindowSeconds { get; set; } = 60;

    [Range(30, 86_400)]
    public int ReauthWindowSeconds { get; set; } = 300;

    [Range(1, 300)]
    public int CommandTimeoutSeconds { get; set; } = 30;

    [Range(50, 10_000)]
    public int CommandPollIntervalMilliseconds { get; set; } = 250;

    [Range(5, 600)]
    public int PresenceSweepSeconds { get; set; } = 30;

    [Range(1, 8_760)]
    public int CompletedCommandRetentionHours { get; set; } = 24;

    [Range(1, 600)]
    public int InstallEvacuationTimeoutSeconds { get; set; } = 15;

    [Range(1, 3_600)]
    public int InstallFenceMaxHoldSeconds { get; set; } = 120;

    public TimeSpan HelloTimeout => TimeSpan.FromSeconds(HelloTimeoutSeconds);
    public TimeSpan ServerPingInterval => TimeSpan.FromSeconds(ServerPingSeconds);
    public TimeSpan HandshakeRateLimitWindow => TimeSpan.FromSeconds(HandshakeRateLimitWindowSeconds);
    public TimeSpan ReauthWindow => TimeSpan.FromSeconds(ReauthWindowSeconds);
    public TimeSpan CommandTimeout => TimeSpan.FromSeconds(CommandTimeoutSeconds);
    public TimeSpan CommandPollInterval => TimeSpan.FromMilliseconds(CommandPollIntervalMilliseconds);
    public TimeSpan PresenceSweepInterval => TimeSpan.FromSeconds(PresenceSweepSeconds);
    public TimeSpan CompletedCommandRetention => TimeSpan.FromHours(CompletedCommandRetentionHours);
    public TimeSpan InstallEvacuationTimeout => TimeSpan.FromSeconds(InstallEvacuationTimeoutSeconds);
    public TimeSpan InstallFenceMaxHold => TimeSpan.FromSeconds(InstallFenceMaxHoldSeconds);

    [Range(1, 8_760)]
    public int RecentHandshakeFailureWindowHours { get; set; } = 24;

    public TimeSpan RecentHandshakeFailureWindow => TimeSpan.FromHours(RecentHandshakeFailureWindowHours);
}

public sealed class WorkloadGatewayOptionsValidator : IValidateOptions<WorkloadGatewayOptions>
{
    public ValidateOptionsResult Validate(string? name, WorkloadGatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.InstallFenceMaxHoldSeconds <= options.InstallEvacuationTimeoutSeconds
            ? ValidateOptionsResult.Fail(
                "InstallFenceMaxHoldSeconds must exceed InstallEvacuationTimeoutSeconds, or the reload runs "
                + "unfenced for the difference.")
            : ValidateOptionsResult.Success;
    }
}

[OptionsValidator]
public sealed partial class WorkloadGatewayOptionsAnnotationsValidator : IValidateOptions<WorkloadGatewayOptions>;
