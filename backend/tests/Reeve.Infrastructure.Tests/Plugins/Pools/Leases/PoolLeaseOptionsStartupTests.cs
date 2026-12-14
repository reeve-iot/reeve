using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Leases;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

public sealed class PoolLeaseOptionsStartupTests
{
    [Theory]
    [InlineData("Plugins:Pools:Default:Token")]
    [InlineData("Plugins:Pools:Default:RequiredProcesses")]
    public async Task A_refused_pools_setting_is_reported_once_and_not_again_by_the_grace_check(string key)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new(key, "x")]).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddOptions<ClusterOptions>();
        services.AddOptions<PluginPoolsOptions>().Bind(configuration.GetSection(PluginPoolsOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<PluginPoolsOptions>, PluginPoolsOptionsValidator>();
        services.AddOptions<ClusterMutexOptions>();
        services.AddPoolLeases();
        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<OptionsValidationException>())
            .Which.Failures.Should().ContainSingle()
            .Which.Should().Be(PluginPoolsOptionsValidator.LeftoverDefaultSettingsText);
    }

    [Fact]
    public void The_grace_check_is_skipped_when_the_pools_options_are_refused()
    {
        var services = new ServiceCollection();
        services.AddOptions<ClusterOptions>();
        services.AddOptions<PluginPoolsOptions>().Validate(_ => false, "refused");
        using var provider = services.BuildServiceProvider();
        var validator = new PoolGraceMutexOptionsValidator(
            provider.GetRequiredService<IOptions<ClusterOptions>>(),
            provider.GetRequiredService<IOptions<PluginPoolsOptions>>());

        var result = validator.Validate(null, new ClusterMutexOptions());

        result.Skipped.Should().BeTrue();
    }
}
