using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Xunit;
using static Reeve.Infrastructure.Tests.Workloads.HostSettings.WorkloadSettingsKit;

namespace Reeve.Infrastructure.Tests.Workloads.HostSettings;

public sealed class DatabaseWorkloadSettingsSourceTests
{
    private readonly IWorkloadSettingsStore store = Substitute.For<IWorkloadSettingsStore>();
    private readonly DatabaseWorkloadSettingsSource source;

    public DatabaseWorkloadSettingsSourceTests()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => store);
        source = new DatabaseWorkloadSettingsSource(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
    }

    private static WorkloadOrchestratorSettings WithUrls() =>
        GatewayUrlsInDocument.With(Installation(), new GatewaySettingsRow("ws://docker", "ws://kubernetes", null, "ws://manual"));

    [Fact]
    public async Task The_library_is_served_the_document_without_the_gateway_urls_and_the_host_reads_them_apart()
    {
        store.LoadAsync(Arg.Any<CancellationToken>()).Returns(WithUrls());

        var served = await source.GetAsync();
        var snapshot = await source.SnapshotAsync();

        GatewayUrlsInDocument.Read(served).Should().Be(new GatewaySettingsRow(null, null, "reeve", null));
        Entry(served, DockerProvider.Id)["registryCredentials"]![0]!["token"]!.GetValue<string>().Should().Be(DockerToken);
        served.ConfiguredProviders.Should().BeNull("every compiled-in provider stays present in the database source");
        snapshot.Gateway.Should().Be(new GatewaySettingsRow("ws://docker", "ws://kubernetes", "reeve", "ws://manual"));
    }

    [Fact]
    public async Task Settings_never_saved_are_all_defaults_with_no_url()
    {
        store.LoadAsync(Arg.Any<CancellationToken>()).Returns((WorkloadOrchestratorSettings?)null);

        var served = await source.GetAsync();

        Same(served, new WorkloadOrchestratorSettings { AllowUnpinnedImages = true }).Should().BeTrue();
        served.AllowUnpinnedImages.Should().BeTrue();
        (await source.SnapshotAsync()).Gateway.Should().Be(GatewaySettingsRow.Empty);
    }

    [Fact]
    public async Task A_stored_document_that_turned_unpinned_images_off_keeps_them_off()
    {
        store.LoadAsync(Arg.Any<CancellationToken>()).Returns(Installation() with { AllowUnpinnedImages = false });

        (await source.GetAsync()).AllowUnpinnedImages.Should().BeFalse();
    }

    [Fact]
    public async Task The_document_is_kept_in_memory_until_it_is_refreshed()
    {
        store.LoadAsync(Arg.Any<CancellationToken>()).Returns(Installation(), Installation() with { AllowUnpinnedImages = false });

        var first = await source.GetAsync();
        var again = await source.GetAsync();
        first.AllowUnpinnedImages.Should().BeTrue();
        again.AllowUnpinnedImages.Should().BeTrue();
        await store.Received(1).LoadAsync(Arg.Any<CancellationToken>());

        await source.RefreshAsync();

        (await source.GetAsync()).AllowUnpinnedImages.Should().BeFalse();
        await store.Received(2).LoadAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refresh_that_fails_keeps_serving_the_last_document()
    {
        store.LoadAsync(Arg.Any<CancellationToken>()).Returns(
            Task.FromResult<WorkloadOrchestratorSettings?>(Installation()),
            Task.FromException<WorkloadOrchestratorSettings?>(new InvalidOperationException("database down")));
        await source.GetAsync();

        var refresh = () => source.RefreshAsync();

        await refresh.Should().ThrowAsync<InvalidOperationException>();
        (await source.GetAsync()).AllowUnpinnedImages.Should().BeTrue();
    }

    [Fact]
    public async Task The_gateway_reader_answers_the_urls_of_the_snapshot()
    {
        store.LoadAsync(Arg.Any<CancellationToken>()).Returns(WithUrls());

        var row = await new WorkloadGatewaySettingsReader(source).ReadAsync();

        row.Should().Be(new GatewaySettingsRow("ws://docker", "ws://kubernetes", "reeve", "ws://manual"));
    }
}
