using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Security.Reconciling;

namespace Reeve.Infrastructure.Tests.Configuration.Features;

public sealed class FeatureConfigTests
{
    private readonly IClusterGenerations generations = Substitute.For<IClusterGenerations>();
    private readonly IClusterScopeAccessor scopes = Substitute.For<IClusterScopeAccessor>();

    public FeatureConfigTests()
    {
        scopes.Current.Returns(Substitute.For<IClusterScope>());
    }

    [Fact]
    public void A_read_answers_the_snapshot_of_the_pinned_generation()
    {
        var snapshot = new EgressAllowlistSnapshot([], [], new HashSet<IPAddress>());
        var generation = Substitute.For<IGeneration>();
        generation.Get<EgressAllowlistSnapshot>(EgressReconciler.Type).Returns(snapshot);
        generations.TryPin().Returns(generation);

        Egress().TryGet().Should().BeSameAs(snapshot);
    }

    [Fact]
    public void A_read_answers_null_on_a_replica_that_does_not_serve()
    {
        generations.TryPin().Returns((IGeneration?)null);

        Egress().TryGet().Should().BeNull();
    }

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

    private IFeatureConfig<EgressAllowlistSnapshot> Egress()
    {
        var services = new ServiceCollection();
        services.AddSingleton(scopes);
        services.AddSingleton(generations);
        services.AddConfigView<EgressAllowlistSnapshot>(EgressReconciler.Type);
        services.AddFeatureConfig<EgressAllowlistSnapshot>(FeatureKeys.Egress);
        return services.BuildServiceProvider().GetRequiredService<IFeatureConfig<EgressAllowlistSnapshot>>();
    }
}
