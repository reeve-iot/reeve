using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration.Managed;

internal sealed record ManagedConfigurationRoot(IConfiguration Configuration);

internal sealed class ManagedFeaturesStartupValidator(
    IEnumerable<IManagedFeatureRuntime> features,
    IEnumerable<ManagedSectionAtBoot> sections,
    ManagedRestartWatch restartWatch,
    ManagedConfigurationRoot root,
    ILogger<ManagedFeaturesStartupValidator> logger) : IAsyncStartupValidator
{
    public Task ValidateAsync(CancellationToken cancellationToken = default)
    {
        foreach (var feature in features) feature.Start();
        restartWatch.Start();
        var known = sections.Select(section => section.Section).Append(nameof(ManagedOptions.Directory)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ManagedSections.ChildNames(root.Configuration).Where(name => !known.Contains(name)))
            logger.LogWarning("Managed:{Section} is not a feature this build manages and is ignored.", name);
        return Task.CompletedTask;
    }
}
