using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Reeve.Infrastructure.Configuration.Features;

namespace Reeve.Infrastructure.Configuration.Managed;

internal sealed record ManagedSectionAtBoot(string Feature, string Section, string? Fingerprint)
{
    public bool Present => Fingerprint is not null;

    public static ManagedSectionAtBoot Read(IConfiguration configuration, string feature, string section)
    {
        var snapshot = ManagedSections.Snapshot(configuration, section);
        return new ManagedSectionAtBoot(feature, section, snapshot.Present ? snapshot.Fingerprint : null);
    }
}

internal static class ManagedSectionRegistration
{
    public static bool AddManagedSection(this IServiceCollection services, IConfiguration configuration, string feature, string section)
    {
        services.AddManagedFeatureServices(configuration);
        var atBoot = ManagedSectionAtBoot.Read(configuration, feature, section);
        services.AddSingleton(atBoot);
        return atBoot.Present;
    }
}

internal sealed partial class ManagedRestartWatch(
    IEnumerable<ManagedSectionAtBoot> sections,
    IEnumerable<IManagedFeatureRuntime> runtimes,
    ManagedConfigurationRoot root,
    ManagedDirectoryState directory,
    ManagedConfigurationReporter reporter,
    ILogger<ManagedRestartWatch> logger) : IDisposable
{
    private readonly object gate = new();
    private readonly IReadOnlyList<ManagedSectionAtBoot> atBoot = sections.ToArray();
    private readonly HashSet<string> readLive = runtimes.Where(runtime => runtime.ReadLive).Select(runtime => runtime.Feature).ToHashSet(StringComparer.Ordinal);
    private IDisposable? registration;

    public void Start()
    {
        lock (gate)
        {
            if (registration is not null) return;
            registration = ChangeToken.OnChange(root.Configuration.GetReloadToken, Evaluate);
        }

        Evaluate();
    }

    public void Dispose()
    {
        lock (gate)
        {
            registration?.Dispose();
        }
    }

    private void Evaluate()
    {
        lock (gate)
        {
            if (directory.Fault is not null) return;
            foreach (var section in atBoot)
            {
                if (WaitingReason(section) is { } reason)
                {
                    if (reporter.RestartNeeded(section.Feature, reason))
                        logger.LogWarning("The managed configuration of {Feature} is not applied: {Reason}.", section.Feature, reason);
                }
                else if (reporter.RestartNotNeeded(section.Feature))
                {
                    LogMatchesStartAgain(logger, section.Feature);
                }
            }
        }
    }

    private string? WaitingReason(ManagedSectionAtBoot section)
    {
        var path = ManagedSections.PathOf(section.Section);
        var now = ManagedSections.Snapshot(root.Configuration, section.Section);
        if (!section.Present)
            return now.Present ? $"{path} was added after the start; it applies at the next restart" : null;
        if (readLive.Contains(section.Feature)) return null;
        if (!now.Present) return $"{path} was removed after the start; it is read when the host starts, so the removal applies at the next restart";
        return string.Equals(now.Fingerprint, section.Fingerprint, StringComparison.Ordinal)
            ? null
            : $"{path} changed after the start; it is read when the host starts, so the change applies at the next restart";
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The managed configuration of {Feature} matches the one read at start again.")]
    private static partial void LogMatchesStartAgain(ILogger logger, string feature);
}
