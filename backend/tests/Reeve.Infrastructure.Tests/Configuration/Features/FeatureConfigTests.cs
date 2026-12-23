using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Security;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Configuration.Features;

public sealed class FeatureConfigTests
{
    [Fact]
    public void A_read_answers_the_loaded_snapshot()
    {
        var snapshot = new EgressAllowlistSnapshot([], [], new HashSet<IPAddress>());

        Egress(snapshot).TryGet().Should().BeSameAs(snapshot);
    }

    [Fact]
    public void A_read_before_the_first_load_answers_null() => Egress().TryGet().Should().BeNull();

    [Fact]
    public void A_database_backed_feature_is_writable()
    {
        Egress().Invoking(c => c.EnsureWritable()).Should().NotThrow();
    }

    [Fact]
    public void Resolving_a_database_backed_feature_builds_no_view()
    {
        var built = 0;
        var services = new ServiceCollection();
        services.AddSingleton<IConfigView<EgressAllowlistSnapshot>>(_ =>
        {
            built++;
            return Substitute.For<IConfigView<EgressAllowlistSnapshot>>();
        });
        services.AddFeatureConfig<EgressAllowlistSnapshot>(FeatureKeys.Egress);

        var config = services.BuildServiceProvider().GetRequiredService<IFeatureConfig<EgressAllowlistSnapshot>>();
        config.IsManaged.Should().BeFalse();
        config.EnsureWritable();

        built.Should().Be(0);
    }

    [Fact]
    public void The_view_is_built_once_on_the_first_read()
    {
        var built = 0;
        var services = new ServiceCollection();
        services.AddTransient<IConfigView<EgressAllowlistSnapshot>>(_ =>
        {
            built++;
            return Substitute.For<IConfigView<EgressAllowlistSnapshot>>();
        });
        services.AddFeatureConfig<EgressAllowlistSnapshot>(FeatureKeys.Egress);
        var config = services.BuildServiceProvider().GetRequiredService<IFeatureConfig<EgressAllowlistSnapshot>>();

        built.Should().Be(0);
        config.TryGet();
        config.TryGet();

        built.Should().Be(1);
    }

    [Fact]
    public void A_view_that_failed_to_build_is_retried_on_the_next_read()
    {
        var attempts = 0;
        var services = new ServiceCollection();
        services.AddSingleton<IConfigView<EgressAllowlistSnapshot>>(_ =>
        {
            if (++attempts == 1) throw new InvalidOperationException("cluster not ready");
            return Substitute.For<IConfigView<EgressAllowlistSnapshot>>();
        });
        services.AddFeatureConfig<EgressAllowlistSnapshot>(FeatureKeys.Egress);
        var config = services.BuildServiceProvider().GetRequiredService<IFeatureConfig<EgressAllowlistSnapshot>>();

        config.Invoking(c => c.TryGet()).Should().Throw<InvalidOperationException>();
        config.Invoking(c => c.TryGet()).Should().NotThrow();
    }

    private static IFeatureConfig<EgressAllowlistSnapshot> Egress(EgressAllowlistSnapshot? loaded = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfigView<EgressAllowlistSnapshot>>(new SettableConfigView<EgressAllowlistSnapshot>(loaded));
        services.AddFeatureConfig<EgressAllowlistSnapshot>(FeatureKeys.Egress);
        return services.BuildServiceProvider().GetRequiredService<IFeatureConfig<EgressAllowlistSnapshot>>();
    }
}
