using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Security;

[Collection("InfrastructureIntegration")]
public sealed class BlockedEgressWriterAlertTests
{
    private static (BlockedEgressWriter Writer, BlockedEgressRecorder Recorder, OpenEgressAlerts Open) Build(ReeveDbContext db)
    {
        var options = new EgressLogOptions { FlushBatchSize = 100, PerHostPerWindowCap = 50 };
        var recorder = new BlockedEgressRecorder(Options.Create(options));
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddKeyedSingleton<IAlertRegistry>(CoalescingAlertRegistry.StoreKey, new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>()));
        var open = new OpenEgressAlerts();
        var writer = new BlockedEgressWriter(
            recorder, services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), Options.Create(options),
            new TestClock(DateTimeOffset.UtcNow), NullLogger<BlockedEgressWriter>.Instance, open);
        return (writer, recorder, open);
    }

    private static BlockedEgressSignal Signal(string type, Guid? instance, string host, int port = 443) =>
        new(host, port, null, "10.0.0.7", "BlockedPrivateIp", "plugin", type, instance, null, null);

    [Fact]
    public async Task A_refused_address_of_a_type_scope_raises_its_alert()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (writer, recorder, open) = Build(db);
        recorder.Record(Signal("acme.x", null, "internal.example"));
        recorder.Record(Signal("acme.y", null, "internal.example"));

        await writer.FlushOnceAsync(CancellationToken.None);

        var alerts = await db.AlertRows.AsNoTracking().OrderBy(row => row.ParametersJson).ToListAsync();
        alerts.Should().HaveCount(2, "each plugin type has its own alert for the host and port");
        alerts.Should().OnlyContain(row => row.Kind == "egress.denied" && row.PluginInstanceId == null && row.Active);
        alerts.Select(row => row.Message).Should().Contain(message => message.Contains("acme.x", StringComparison.Ordinal))
            .And.Contain(message => message.Contains("acme.y", StringComparison.Ordinal));
        var rows = await db.BlockedEgressEvents.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(2).And.OnlyContain(row => row.Subsystem == "plugin" && row.PluginInstanceId == null);
        open.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_refused_address_of_an_existing_instance_raises_its_alert_against_the_instance()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        db.SeedPluginInstance(instance, "acme.x");
        var (writer, recorder, _) = Build(db);
        recorder.Record(Signal("acme.x", instance, "internal.example"));

        await writer.FlushOnceAsync(CancellationToken.None);

        var alert = await db.AlertRows.AsNoTracking().SingleAsync();
        alert.PluginInstanceId.Should().Be(instance);
        alert.Kind.Should().Be("egress.denied");
    }
}
