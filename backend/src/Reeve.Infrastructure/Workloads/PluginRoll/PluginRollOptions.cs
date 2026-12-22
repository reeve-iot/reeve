using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

public sealed class PluginRollOptions
{
    public const string SectionName = "Workloads:PluginRoll";

    public int TurnBudgetSeconds { get; set; } = 300;

    public int NudgeRetrySeconds { get; set; } = 30;

    public int TurnLeaseSeconds { get; set; } = 30;

    public int ReplicaLivenessSeconds { get; set; } = 30;

    public int TurnDrainSeconds { get; set; } = 10;

    public TimeSpan TurnBudget => TimeSpan.FromSeconds(TurnBudgetSeconds);

    public TimeSpan NudgeRetry => TimeSpan.FromSeconds(NudgeRetrySeconds);

    public TimeSpan TurnLease => TimeSpan.FromSeconds(TurnLeaseSeconds);

    public TimeSpan ReplicaLiveness => TimeSpan.FromSeconds(ReplicaLivenessSeconds);

    public TimeSpan TurnDrain => TimeSpan.FromSeconds(TurnDrainSeconds);
}

public sealed class PluginRollOptionsValidator(IOptions<HostingOptions> hosting)
    : IValidateOptions<PluginRollOptions>
{
    public ValidateOptionsResult Validate(string? name, PluginRollOptions options)
    {
        var failures = new List<string>();
        foreach (var (key, seconds) in new[]
                 {
                     (nameof(PluginRollOptions.TurnBudgetSeconds), options.TurnBudgetSeconds),
                     (nameof(PluginRollOptions.NudgeRetrySeconds), options.NudgeRetrySeconds),
                     (nameof(PluginRollOptions.TurnLeaseSeconds), options.TurnLeaseSeconds),
                     (nameof(PluginRollOptions.ReplicaLivenessSeconds), options.ReplicaLivenessSeconds),
                     (nameof(PluginRollOptions.TurnDrainSeconds), options.TurnDrainSeconds),
                 })
        {
            if (seconds <= 0)
                failures.Add($"{PluginRollOptions.SectionName}:{key} must be positive (it is {seconds}).");
        }

        if (options.TurnBudgetSeconds <= options.TurnLeaseSeconds)
            failures.Add(
                $"{PluginRollOptions.SectionName}:TurnBudgetSeconds ({options.TurnBudgetSeconds}) must be greater than "
                + $"TurnLeaseSeconds ({options.TurnLeaseSeconds}): a turn renews its lease until the budget ends it.");

        if (hosting.TryRead(out var hostingOptions) && options.TurnDrainSeconds * 2L > hostingOptions.ShutdownTimeoutSeconds)
            failures.Add(
                $"{PluginRollOptions.SectionName}:TurnDrainSeconds ({options.TurnDrainSeconds}) must be at most half of "
                + $"{HostingOptions.SectionName}:ShutdownTimeoutSeconds ({hostingOptions.ShutdownTimeoutSeconds}), which every hosted service shares.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

public static class PluginRollOptionsRegistration
{
    public static IServiceCollection AddPluginRollOptions(this IServiceCollection services)
    {
        services.AddSingleton<IValidateOptions<PluginRollOptions>, PluginRollOptionsValidator>();
        services.AddOptions<PluginRollOptions>()
            .BindConfiguration(PluginRollOptions.SectionName)
            .ValidateOnStart();
        return services;
    }
}
