using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Configuration;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Cluster;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Kubernetes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadStorageClassSeedTests
{
    [Fact]
    public async Task A_configured_class_is_offered_as_settings_holding_only_that_class()
    {
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();
        writer.SeedIfNeverSavedAsync(Arg.Any<WorkloadOrchestratorSettings>(), Arg.Any<CancellationToken>()).Returns(true);

        await Job(writer, " longhorn ").RunAsync(new TestOwnedContext(WorkloadStorageClassSeedJob.Key), CancellationToken.None);

        await writer.Received(1).SeedIfNeverSavedAsync(
            Arg.Is<WorkloadOrchestratorSettings>(settings =>
                KubernetesProviderSettings.From(settings).DefaultStorageClassName == "longhorn"
                && settings.Providers.Count == 1
                && settings.Provider == null),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task No_configured_class_writes_nothing(string? configured)
    {
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();

        await Job(writer, configured).RunAsync(new TestOwnedContext(WorkloadStorageClassSeedJob.Key), CancellationToken.None);

        writer.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_that_lost_the_kind_offers_nothing()
    {
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();
        var context = new TestOwnedContext(WorkloadStorageClassSeedJob.Key);
        context.Revoke();

        var run = () => Job(writer, "longhorn").RunAsync(context, CancellationToken.None);

        await run.Should().ThrowAsync<OwnershipLostException>();
        writer.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public void The_option_binds_from_the_workloads_section()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workloads:DefaultStorageClassName"] = "longhorn",
                ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
                ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
                ["REPLICA_ID"] = "test-replica",
                ["Authentication:Jwt:SigningKey"] = new string('j', 64),
                ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
                ["Redis:ConnectionString"] = "127.0.0.1:1",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<WorkloadStorageClassSeedOptions>>().Value.DefaultStorageClassName
            .Should().Be("longhorn");
    }

    [Fact]
    public async Task A_configured_class_is_not_offered_while_the_provider_list_is_managed()
    {
        var writer = Substitute.For<IWorkloadOrchestratorSettingsWriter>();

        await Job(writer, "longhorn", providersManaged: true).RunAsync(new TestOwnedContext(WorkloadStorageClassSeedJob.Key), CancellationToken.None);

        writer.ReceivedCalls().Should().BeEmpty();
    }

    private static WorkloadStorageClassSeedJob Job(IWorkloadOrchestratorSettingsWriter writer, string? configured, bool providersManaged = false)
    {
        var providers = Substitute.For<IFeatureConfig<WorkloadProvidersConfig>>();
        providers.IsManaged.Returns(providersManaged);
        var services = new ServiceCollection();
        services.AddSingleton(writer);
        var provider = services.BuildServiceProvider();
        return new WorkloadStorageClassSeedJob(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new WorkloadStorageClassSeedOptions { DefaultStorageClassName = configured }),
            providers,
            NullLogger<WorkloadStorageClassSeedJob>.Instance);
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Directory.GetCurrentDirectory();
    }
}
