using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ClusterCapture;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstanceLifecycleCaptureTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    private static readonly DateTimeOffset Moment = new(2026, 4, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Disabling_and_enabling_an_instance_each_append_exactly_its_plugin_instance_entry()
    {
        var id = await NewInstanceAsync();
        var disabled = await world.CapturedByServicesAsync(sp => Writer(sp).DisableAsync(id, Moment, CancellationToken.None));
        var enabled = await world.CapturedByServicesAsync(sp => Writer(sp).EnableAsync(id, Moment, CancellationToken.None));

        disabled.Should().Equal(Entry(id));
        enabled.Should().Equal(Entry(id));
        (await world.ScalarAsync($"SELECT \"IsEnabled\" FROM integration.plugin_instances WHERE \"Id\" = '{id}'")).Should().Be(true);
    }

    [Fact]
    public async Task Marking_clearing_beginning_and_recording_a_deletion_each_append_exactly_one_entry()
    {
        var id = await NewInstanceAsync();
        var marked = await world.CapturedByServicesAsync(sp => Writer(sp).MarkDeletionAsync(id, "holder", CancellationToken.None));
        var cleared = await world.CapturedByServicesAsync(sp => Writer(sp).ClearDeletionMarkAsync(id, "holder", null, CancellationToken.None));
        var begun = await world.CapturedByServicesAsync(sp => Writer(sp).BeginDeletingAsync(id, "holder", Moment, CancellationToken.None));
        var recorded = await world.CapturedByServicesAsync(sp => Writer(sp).RecordDeletionCauseAsync(id, "cause", "holder", Moment, CancellationToken.None));

        marked.Should().Equal(Entry(id));
        cleared.Should().Equal(Entry(id));
        begun.Should().Equal(Entry(id));
        recorded.Should().Equal(Entry(id));
    }

    private static (string Type, string? Key) Entry(Guid id) => ("plugin_instance", id.ToString());

    private async Task<Guid> NewInstanceAsync()
    {
        var id = Guid.NewGuid();
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginInstances.Add(new PluginInstance(id, "capture-plugin", "Lifecycle", true, Moment));
        await db.SaveChangesAsync();
        return id;
    }

    private static IPluginInstanceLifecycleWriter Writer(IServiceProvider sp) => sp.GetRequiredService<IPluginInstanceLifecycleWriter>();
}
