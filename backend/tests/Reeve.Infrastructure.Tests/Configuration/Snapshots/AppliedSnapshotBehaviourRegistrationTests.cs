using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Observability;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotBehaviourRegistrationTests
{
    private static ServiceProvider Build(bool managed, IAppliedSnapshotDescriptorLike feature)
    {
        var configuration = managed
            ? new ConfigurationBuilder().AddInMemoryCollection([new KeyValuePair<string, string?>("Managed:SnapshotTest:Name", "a")]).Build()
            : new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        services.AddSingleton(ManagedDirectoryState.None);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(new KnownSecretRegistry(8, null, 20_000, new FakeTimeProvider()));
        services.AddSingleton<IKnownSecretRegistry>(sp => sp.GetRequiredService<KnownSecretRegistry>());
        services.AddSingleton<ISecretResolver>(new AppliedSnapshotResolver());
        services.AddSingleton<IConfigView<AppliedSnapshotState>>(new AppliedSnapshotView());
        services.AddAppliedSnapshotKernel();
        feature.Register(services, configuration);
        return services.BuildServiceProvider();
    }

    private interface IAppliedSnapshotDescriptorLike
    {
        void Register(IServiceCollection services, IConfiguration configuration);
    }

    private sealed class WithEffects(AppliedSnapshotTestFeature feature) : IAppliedSnapshotDescriptorLike
    {
        public void Register(IServiceCollection services, IConfiguration configuration) =>
            services.AddAppliedSnapshotFeature(configuration, feature, c => c.Get<AppliedSnapshotTestConfig>(), _ => () => AppliedSnapshotTestFeature.VersionZero);
    }

    private sealed class WithoutBehaviour : IAppliedSnapshotDescriptorLike
    {
        public void Register(IServiceCollection services, IConfiguration configuration) =>
            services.AddAppliedSnapshotFeature(
                configuration, new AppliedSnapshotShapeDescriptor<AppliedSnapshotTestConfig>(["Token"]), c => c.Get<AppliedSnapshotTestConfig>(), _ => () => AppliedSnapshotTestFeature.VersionZero);
    }

    private static AppliedSnapshotVersionRecord Version() =>
        new("snapshot-test", 1, new string('a', 64), """{"config":{"Name":"a"},"schema":1}""", DateTimeOffset.UnixEpoch, null);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_effects_of_an_activated_version_run_on_a_replica_whether_or_not_it_manages_the_feature(bool managed)
    {
        var feature = new AppliedSnapshotTestFeature();
        await using var provider = Build(managed, new WithEffects(feature));

        await provider.GetServices<IAppliedSnapshotExecution>().Single().RunEffectsAsync(Version(), CancellationToken.None);

        feature.EffectsRun.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_feature_that_registers_no_behaviour_is_refused_whether_or_not_it_manages_the_feature(bool managed)
    {
        await using var provider = Build(managed, new WithoutBehaviour());

        var resolve = () => provider.GetServices<IAppliedSnapshotExecution>().ToArray();

        resolve.Should().Throw<InvalidOperationException>();
    }
}
