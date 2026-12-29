using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Generations;
using Reeve.Application.Workloads;
using Reeve.Domain.Applications;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;

namespace Reeve.Infrastructure.IntegrationTests.Cameras.MediaPlane;

[Collection("InfrastructureIntegration")]
public sealed class MediaPlaneLocationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private readonly IWorkloadInstanceRepository rows = Substitute.For<IWorkloadInstanceRepository>();

    private readonly IWorkloadGatewaySettingsReader gatewaySettings = Substitute.For<IWorkloadGatewaySettingsReader>();

    public MediaPlaneLocationTests()
    {
        gatewaySettings.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(new GatewaySettingsRow(null, null, "cameras-workloads", null));
    }

    [Fact]
    public async Task A_deployed_plane_is_reached_at_its_workloads_name_with_the_password_reeve_generated()
    {
        var name = nameof(A_deployed_plane_is_reached_at_its_workloads_name_with_the_password_reeve_generated);
        var application = await DeployedAsync(name);
        Row(application.Id, new Dictionary<string, string>
        {
            [MediaPlaneApplication.ReadTimeoutParameter] = "12",
            [MediaPlaneApplication.EncoderParameter] = "vaapi",
        });
        var (location, credentials) = await LocationAsync(name, new CameraMediaPlaneOptions { IngestAddress = new Uri("http://reeve.invalid:8080/") });

        await location.RefreshAsync(CancellationToken.None);

        var settings = location.Current;
        var secrets = await credentials.ReadAsync(CancellationToken.None);
        settings.IsConfigured.Should().BeTrue();
        settings.IsRemuxConfigured.Should().BeTrue();
        settings.ServesIngest.Should().BeTrue();
        settings.ControlAddress!.Host.Should().NotBeEmpty().And.Be(settings.SignallingAddress!.Host).And.Be(settings.RemuxAddress!.Host);
        settings.ControlAddress.Port.Should().Be(MediaPlaneApplication.ControlPort);
        settings.SignallingAddress.Port.Should().Be(MediaPlaneApplication.SignallingPort);
        settings.RemuxAddress.Port.Should().Be(MediaPlaneApplication.RemuxPort);
        settings.RtspAddress.Should().Be(MediaPlaneApplication.RtspAddress);
        settings.Username.Should().Be(MediaPlaneApplication.Username);
        settings.Password.Should().Be(secrets!.Password);
        settings.IngestSecret.Should().Be(secrets.IngestSecret).And.NotBe(secrets.Password);
        settings.PlaneReadTimeout.Should().Be(TimeSpan.FromSeconds(12));
        settings.EncoderHardware.Should().Be("vaapi");
    }

    [Fact]
    public async Task A_plane_on_kubernetes_is_reached_through_the_namespace_its_workloads_run_in()
    {
        var name = nameof(A_plane_on_kubernetes_is_reached_through_the_namespace_its_workloads_run_in);
        var application = await DeployedAsync(name);
        var row = Row(application.Id, new Dictionary<string, string>());
        var (location, _) = await LocationAsync(name);

        row.SetProvider(KubernetesProvider.Id, Now);
        await location.RefreshAsync(CancellationToken.None);
        var kubernetesHost = location.Current.ControlAddress!.Host;

        row.SetProvider(DockerProvider.Id, Now);
        await location.RefreshAsync(CancellationToken.None);

        location.Current.ControlAddress!.Host.Should().NotContain(".");
        kubernetesHost.Should().Be($"{location.Current.ControlAddress.Host}.cameras-workloads.svc");
    }

    [Fact]
    public async Task A_plane_deployed_with_no_encoder_and_the_default_timeout_reads_as_such()
    {
        var name = nameof(A_plane_deployed_with_no_encoder_and_the_default_timeout_reads_as_such);
        var application = await DeployedAsync(name);
        Row(application.Id, new Dictionary<string, string> { [MediaPlaneApplication.EncoderParameter] = "none" });
        var (location, _) = await LocationAsync(name);

        await location.RefreshAsync(CancellationToken.None);

        location.Current.EncoderHardware.Should().BeNull();
        location.Current.PlaneReadTimeout.Should().Be(MediaPlaneSettings.DefaultReadTimeout);
    }

    [Fact]
    public async Task A_plane_whose_credentials_were_never_provisioned_is_not_reached_and_none_are_created()
    {
        var name = nameof(A_plane_whose_credentials_were_never_provisioned_is_not_reached_and_none_are_created);
        var application = await DeployedAsync(name);
        Row(application.Id, new Dictionary<string, string>());
        var (location, credentials) = await LocationAsync(name, provisioned: false);

        await location.RefreshAsync(CancellationToken.None);

        location.Current.IsConfigured.Should().BeFalse();
        (await credentials.ReadAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task No_plane_is_reached_while_none_is_deployed_and_the_operators_settings_still_apply()
    {
        var name = nameof(No_plane_is_reached_while_none_is_deployed_and_the_operators_settings_still_apply);
        await using (TestDbContextFactory.Create(name))
        {
        }

        var (location, _) = await LocationAsync(name, new CameraMediaPlaneOptions { IngestCapacity = 5, ViewerStunUrls = ["stun:stun.example.test:3478"] });

        await location.RefreshAsync(CancellationToken.None);

        location.Current.IsConfigured.Should().BeFalse();
        location.Current.IngestCapacity.Should().Be(5);
        location.Current.ViewerStunUrls.Should().Equal("stun:stun.example.test:3478");
    }

    [Fact]
    public async Task A_stopped_application_or_a_workload_being_torn_down_is_no_longer_reached()
    {
        var name = nameof(A_stopped_application_or_a_workload_being_torn_down_is_no_longer_reached);
        var application = await DeployedAsync(name);
        var row = Row(application.Id, new Dictionary<string, string>());
        var (location, _) = await LocationAsync(name);
        await location.RefreshAsync(CancellationToken.None);
        location.Current.IsConfigured.Should().BeTrue();

        row.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, Now);
        await location.RefreshAsync(CancellationToken.None);
        location.Current.IsConfigured.Should().BeFalse();

        Row(application.Id, new Dictionary<string, string>());
        await using (var db = TestDbContextFactory.Create(name, ensureFresh: false))
        {
            var stored = await db.WorkloadApplications.FindAsync(application.Id);
            stored!.SetEnabled(false, Now);
            await db.SaveChangesAsync();
        }

        await location.RefreshAsync(CancellationToken.None);
        location.Current.IsConfigured.Should().BeFalse();
    }

    [Fact]
    public async Task A_change_of_the_deployments_or_of_the_workload_settings_refreshes_the_location()
    {
        var name = nameof(A_change_of_the_deployments_or_of_the_workload_settings_refreshes_the_location);
        var application = await DeployedAsync(name);
        var credentials = Credentials(name, new EphemeralDataProtectionProvider());
        await credentials.EnsureAsync(CancellationToken.None);
        var deployments = new FakeConfigView<DeploymentState>();
        var settings = new FakeConfigView<WorkloadSettingsSnapshot>();
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(TimeProvider.System)
            .AddSingleton(Options.Create(new CameraMediaPlaneOptions()))
            .AddSingleton<IMediaPlaneCredentials>(credentials)
            .AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(name, ensureFresh: false))
            .AddSingleton(rows)
            .AddSingleton(gatewaySettings)
            .AddSingleton<IConfigView<DeploymentState>>(deployments)
            .AddSingleton<IConfigView<WorkloadSettingsSnapshot>>(settings)
            .AddMediaPlaneLocation()
            .BuildServiceProvider();
        var location = services.GetRequiredService<MediaPlaneLocation>();
        var reactions = services.GetServices<IHostedService>().ToList();
        foreach (var reaction in reactions)
        {
            await reaction.StartAsync(CancellationToken.None);
        }

        var row = Row(application.Id, new Dictionary<string, string>());
        deployments.Publish(DeploymentStates.Of());
        await Spin.UntilAsync(() => Task.FromResult(location.Current.IsConfigured), TimeSpan.FromSeconds(30), "the location was not refreshed");

        row.SetProvider(KubernetesProvider.Id, Now);
        gatewaySettings.ReadAsync(Arg.Any<CancellationToken>()).Returns(new GatewaySettingsRow(null, null, "moved-workloads", null));
        settings.Publish(new WorkloadSettingsSnapshot(WorkloadSettingsDefaults.Initial(), GatewaySettingsRow.Empty));
        await Spin.UntilAsync(
            () => Task.FromResult(location.Current.ControlAddress!.Host.EndsWith(".moved-workloads.svc", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(30), "the moved namespace was not followed");

        row.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, Now);
        deployments.Publish(DeploymentStates.Of());
        await Spin.UntilAsync(() => Task.FromResult(!location.Current.IsConfigured), TimeSpan.FromSeconds(30), "the teardown was not followed");

        foreach (var reaction in reactions)
        {
            await reaction.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_refresh_that_started_later_is_the_one_that_stays()
    {
        var name = nameof(A_refresh_that_started_later_is_the_one_that_stays);
        var application = await DeployedAsync(name);
        var row = Row(application.Id, new Dictionary<string, string>());
        row.SetProvider(KubernetesProvider.Id, Now);
        var slow = new TaskCompletionSource<GatewaySettingsRow>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gatewaySettings.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            asked.TrySetResult();
            return slow.Task;
        });
        var (location, _) = await LocationAsync(name);

        var first = location.RefreshAsync(CancellationToken.None);
        await asked.Task;
        row.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, Now);
        var second = location.RefreshAsync(CancellationToken.None);
        slow.SetResult(new GatewaySettingsRow(null, null, "cameras-workloads", null));
        await Task.WhenAll(first, second);

        location.Current.IsConfigured.Should().BeFalse();
    }

    [Fact]
    public async Task The_credentials_are_generated_once_and_survive_a_restart()
    {
        var name = nameof(The_credentials_are_generated_once_and_survive_a_restart);
        await using (TestDbContextFactory.Create(name))
        {
        }

        var keys = new EphemeralDataProtectionProvider();
        var first = Credentials(name, keys);
        var concurrent = await Task.WhenAll(
            first.EnsureAsync(CancellationToken.None), Credentials(name, keys).EnsureAsync(CancellationToken.None));
        var afterRestart = await Credentials(name, keys).EnsureAsync(CancellationToken.None);

        concurrent[0].Should().Be(concurrent[1]);
        afterRestart.Should().Be(concurrent[0]);
        await using var db = TestDbContextFactory.Create(name, ensureFresh: false);
        db.IntegrationSettings.Single().ValueJson.Should().NotContain(afterRestart.Password).And.NotContain(afterRestart.IngestSecret);
    }

    [Fact]
    public async Task Credentials_another_key_ring_protected_are_refused_with_the_remedy()
    {
        var name = nameof(Credentials_another_key_ring_protected_are_refused_with_the_remedy);
        await using (TestDbContextFactory.Create(name))
        {
        }

        await Credentials(name, new EphemeralDataProtectionProvider()).EnsureAsync(CancellationToken.None);

        var read = () => Credentials(name, new EphemeralDataProtectionProvider()).EnsureAsync(CancellationToken.None);

        (await read.Should().ThrowAsync<MediaPlaneCredentialsUnreadableException>())
            .Which.Message.Should().Contain("deploy it again");
    }

    private static async Task<WorkloadApplication> DeployedAsync(string name)
    {
        await using var db = TestDbContextFactory.Create(name);
        var application = new WorkloadApplication(
            Guid.NewGuid(), MediaPlaneApplication.TypeId, "Media plane",
            new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)),
            null, Now);
        db.WorkloadApplications.Add(application);
        await db.SaveChangesAsync();
        return application;
    }

    private WorkloadInstance Row(Guid applicationId, IReadOnlyDictionary<string, string> parameters)
    {
        var row = WorkloadInstance.Create(
            Guid.NewGuid(), applicationId, MediaPlaneApplication.TypeId, MediaPlaneApplication.WorkloadId, Now);
        row.SetResolvedParameters(parameters, Now);
        rows.GetByWorkloadAsync(applicationId, MediaPlaneApplication.WorkloadId, Arg.Any<CancellationToken>()).Returns(row);
        return row;
    }

    private static IServiceScopeFactory Scopes(
        string name, IWorkloadInstanceRepository? rows = null, IWorkloadGatewaySettingsReader? gatewaySettings = null)
    {
        var services = new ServiceCollection()
            .AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(name, ensureFresh: false));
        if (rows is not null)
        {
            services.AddSingleton(rows);
        }

        if (gatewaySettings is not null)
        {
            services.AddSingleton(gatewaySettings);
        }

        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static MediaPlaneCredentials Credentials(string name, IDataProtectionProvider keys) =>
        new(Scopes(name), keys, TimeProvider.System);

    private async Task<(MediaPlaneLocation Location, MediaPlaneCredentials Credentials)> LocationAsync(
        string name, CameraMediaPlaneOptions? options = null, bool provisioned = true)
    {
        var credentials = Credentials(name, new EphemeralDataProtectionProvider());
        if (provisioned)
        {
            await credentials.EnsureAsync(CancellationToken.None);
        }

        var location = new MediaPlaneLocation(
            Scopes(name, rows, gatewaySettings), credentials, Options.Create(options ?? new CameraMediaPlaneOptions()),
            NullLogger<MediaPlaneLocation>.Instance);
        return (location, credentials);
    }
}
