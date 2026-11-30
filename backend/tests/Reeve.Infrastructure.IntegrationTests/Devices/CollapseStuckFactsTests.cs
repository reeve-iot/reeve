using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class CollapseStuckFactsTests
{
    [Fact]
    public async Task The_facts_name_the_reporting_source_the_device_and_the_replaced_devices_that_still_exist()
    {
        var pluginId = Guid.NewGuid();
        await using var db = await TestDbContextFactory.CreateAsync();
        db.SeedPluginInstance(pluginId);
        var strip = new DeviceSource(pluginId, "strip", "Light", null, DateTimeOffset.UtcNow);
        var plug = new DeviceSource(pluginId, "plug-a", "Light", null, DateTimeOffset.UtcNow);
        var stripDevice = new LogicalDevice(Guid.NewGuid(), "Light", "Strip device", null, strip, DateTimeOffset.UtcNow);
        db.LogicalDevices.Add(stripDevice);
        db.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Plug device", null, plug, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var facts = await new EfCollapseStuckFacts(db).ReadAsync(strip.Id, ["plug-a", "plug-gone"], CancellationToken.None);

        facts.Should().NotBeNull();
        facts!.PluginInstanceId.Should().Be(pluginId);
        facts.PluginSourceId.Should().Be("strip");
        facts.DeviceName.Should().Be("Strip device");
        facts.ReplacedNames.Should().Equal("plug-a");
    }

    [Fact]
    public async Task A_removed_reporting_source_reads_as_nothing()
    {
        await using var db = await TestDbContextFactory.CreateAsync();

        var facts = await new EfCollapseStuckFacts(db).ReadAsync(Guid.NewGuid(), [], CancellationToken.None);

        facts.Should().BeNull();
    }

    [Fact]
    public async Task The_device_named_is_the_one_that_owns_the_source_now_not_the_one_the_row_was_enqueued_for()
    {
        var pluginId = Guid.NewGuid();
        await using var db = await TestDbContextFactory.CreateAsync();
        db.SeedPluginInstance(pluginId);
        var strip = new DeviceSource(pluginId, "strip", "Light", null, DateTimeOffset.UtcNow);
        db.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Current owner", null, strip, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var facts = await new EfCollapseStuckFacts(db).ReadAsync(strip.Id, [], CancellationToken.None);

        facts!.DeviceName.Should().Be("Current owner");
    }

    [Fact]
    public async Task A_row_is_live_only_while_it_is_queued_or_running_and_its_source_exists()
    {
        var pluginId = Guid.NewGuid();
        await using var db = await TestDbContextFactory.CreateAsync();
        db.SeedPluginInstance(pluginId);
        var withSource = new DeviceSource(pluginId, "with-source", "Light", null, DateTimeOffset.UtcNow);
        db.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "with-source", null, withSource, DateTimeOffset.UtcNow));
        var queued = Collapse(withSource.Id);
        var running = Collapse(withSource.Id);
        var done = Collapse(withSource.Id);
        var sourceGone = Collapse(Guid.NewGuid());
        db.DeviceModelJobs.AddRange(queued, running, done, sourceGone);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET state = 'running', lease_until = now() - interval '1 minute' WHERE id = {running.Id}");
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET state = 'done' WHERE id = {done.Id}");

        var live = await new EfCollapseStuckFacts(db).ReadLiveJobIdsAsync([queued.Id, running.Id, done.Id, sourceGone.Id], CancellationToken.None);

        live.Should().BeEquivalentTo([queued.Id, running.Id]);
    }

    [Fact]
    public async Task A_stuck_row_has_the_attempts_and_no_worker_running_it()
    {
        var pluginId = Guid.NewGuid();
        await using var db = await TestDbContextFactory.CreateAsync();
        db.SeedPluginInstance(pluginId);
        var source = new DeviceSource(pluginId, "strip", "Light", null, DateTimeOffset.UtcNow);
        db.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Strip", null, source, DateTimeOffset.UtcNow));
        var waiting = Collapse(source.Id);
        var expired = Collapse(source.Id);
        var held = Collapse(source.Id);
        var fewAttempts = Collapse(source.Id);
        var sourceGone = Collapse(Guid.NewGuid());
        db.DeviceModelJobs.AddRange(waiting, expired, held, fewAttempts, sourceGone);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE core.device_model_jobs SET attempts = 5 WHERE id IN ({waiting.Id}, {expired.Id}, {held.Id}, {sourceGone.Id})");
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET state = 'running', lease_until = now() - interval '1 minute' WHERE id = {expired.Id}");
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET state = 'running', lease_until = now() + interval '1 minute' WHERE id = {held.Id}");

        var stuck = await new EfCollapseStuckFacts(db).ReadStuckJobsAsync(5, DateTimeOffset.UtcNow, CancellationToken.None);

        stuck.Select(job => job.Id).Should().BeEquivalentTo([waiting.Id, expired.Id]);
    }

    private static DeviceModelJob Collapse(Guid sourceId)
        => new(Guid.NewGuid(), DeviceModelJobKinds.Collapse, sourceId, Guid.NewGuid(), "{}", null, null, null, DateTimeOffset.UtcNow);
}
