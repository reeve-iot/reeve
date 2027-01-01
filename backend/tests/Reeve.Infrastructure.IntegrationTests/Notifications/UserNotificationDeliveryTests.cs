using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Notifications;
using Reeve.Contracts.Automations;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Infrastructure.Notifications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Notifications;

[Collection("InfrastructureIntegration")]
public sealed class UserNotificationDeliveryTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly string database = $"usernote_{Guid.NewGuid():n}";
    private readonly Guid user = Guid.NewGuid();
    private readonly Guid channel = Guid.NewGuid();
    private readonly INotificationSink sink = Substitute.For<INotificationSink>();

    private async Task<ReeveDbContext> SeedAsync()
    {
        var db = await TestDbContextFactory.CreateAsync(database);
        await db.SeedUserAsync(user);
        db.SeedPluginInstance(channel, displayName: "Phone");
        return db;
    }

    private ReplicaHost Replica(params Guid[] running) => new(database, running.ToDictionary(id => id, _ => sink));

    [Fact]
    public async Task A_channel_that_ran_once_gets_a_row_while_it_is_down_and_the_message_once_it_is_back()
    {
        await using var db = await SeedAsync();
        await using (var before = Replica(channel)) await before.Sender.RunOnceAsync(CancellationToken.None);
        await using var down = Replica();

        var id = await down.Store.AddAsync(user, "Door", "The door is open", "warning", null);
        await down.PassAsync();

        var waiting = await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync();
        (waiting.UserNotificationId, waiting.SinkInstanceId, waiting.State, waiting.Attempts, waiting.AlertId)
            .Should().Be((id, channel, "Pending", 0, null));
        (waiting.ExpiresAtUtc - waiting.CreatedAtUtc).Should().Be(TimeSpan.FromHours(24));
        (await down.Sinks.ListAsync()).Should().Equal(new NotificationSinkEntry(channel, "Phone", false));

        await using var back = Replica(channel);
        await back.PassAsync();

        await sink.Received(1).SendNotificationAsync("Door", "The door is open", "warning", user, Arg.Any<CancellationToken>());
        (await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync()).State.Should().Be("Sent");
    }

    [Fact]
    public async Task Two_senders_deliver_each_row_once()
    {
        await using var db = await SeedAsync();
        await using var one = Replica(channel);
        await using var two = Replica(channel);
        await one.Sender.RunOnceAsync(CancellationToken.None);
        for (var i = 0; i < 10; i++) await one.Store.AddAsync(user, $"title-{i}", "message", "info", null);

        await Task.WhenAll(Task.Run(one.PassAsync), Task.Run(two.PassAsync));

        sink.ReceivedCalls().Select(call => (string)call.GetArguments()[0]!).Should().BeEquivalentTo(Enumerable.Range(0, 10).Select(i => $"title-{i}"));
        (await db.AlertDeliveryOutbox.AsNoTracking().Select(row => row.State).ToListAsync()).Should().HaveCount(10).And.OnlyContain(state => state == "Sent");
    }

    [Fact]
    public async Task A_message_claimed_by_a_replica_that_died_is_delivered_by_another_one_after_the_claim_ends()
    {
        await using var db = await SeedAsync();
        await using var dying = Replica(channel);
        await using var other = Replica(channel);
        await dying.Sender.RunOnceAsync(CancellationToken.None);
        await dying.Store.AddAsync(user, "Door", "The door is open", "warning", null);
        using (var scope = dying.Scopes.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IAlertDeliveryOutbox>().ClaimAsync([channel], [])).Should().ContainSingle();

        await other.PassAsync();
        await sink.DidNotReceiveWithAnyArgs().SendNotificationAsync(default!, default!, default, default, default);
        await db.Database.ExecuteSqlAsync($"UPDATE core.alert_delivery_outbox SET claimed_until_utc = now()");
        await other.PassAsync();

        await sink.Received(1).SendNotificationAsync("Door", "The door is open", "warning", user, Arg.Any<CancellationToken>());
        (await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync()).State.Should().Be("Sent");
    }

    [Fact]
    public async Task A_row_of_a_disabled_channel_is_skipped_and_a_new_message_makes_no_row_for_it()
    {
        await using var db = await SeedAsync();
        await using var replica = Replica(channel);
        await replica.Store.AddAsync(user, "first", "message", "info", null);
        await db.PluginInstances.Where(instance => instance.Id == channel)
            .ExecuteUpdateAsync(set => set.SetProperty(instance => instance.IsEnabled, false));

        await replica.PassAsync();
        await replica.Store.AddAsync(user, "second", "message", "info", null);

        (await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync()).State.Should().Be("Skipped");
        await sink.DidNotReceiveWithAnyArgs().SendNotificationAsync(default!, default!, default, default, default);
        (await db.UserNotifications.AsNoTracking().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task A_reader_gets_the_newest_messages_of_the_user_after_an_id_oldest_first()
    {
        await using var db = await SeedAsync();
        var stranger = Guid.NewGuid();
        await db.SeedUserAsync(stranger);
        await using var replica = Replica();
        var media = new CameraNotificationMedia(Guid.NewGuid(), "event-1", CameraNotificationMediaKind.Clip);
        (await replica.Store.LatestIdAsync(user)).Should().Be(0);
        var ids = new List<long>();
        for (var i = 0; i < 4; i++) ids.Add(await replica.Store.AddAsync(user, $"title-{i}", "message", "info", i == 3 ? media : null));
        await replica.Store.AddAsync(stranger, "not yours", "message", "info", null);

        var read = await replica.Store.ReadAsync(user, ids[0], 2);

        read.Select(message => (message.Id, message.Title, message.CameraMedia)).Should().Equal((ids[2], "title-2", null), (ids[3], "title-3", media));
        (await replica.Store.LatestIdAsync(user)).Should().Be(ids[3]);
    }

    [Fact]
    public async Task A_message_longer_than_a_channel_takes_is_cut_instead_of_lost()
    {
        await using var db = await SeedAsync();
        await using var replica = Replica(channel);

        await replica.Store.AddAsync(user, new string('t', 300), new string('m', 5000), "information-only-message", null);

        var stored = await db.UserNotifications.AsNoTracking().SingleAsync();
        (stored.Title.Length, stored.Message.Length, stored.Level.Length).Should().Be((200, 4000, 16));
        (await db.AlertDeliveryOutbox.AsNoTracking().SingleAsync()).Message.Should().Be(stored.Message);
    }

    [Fact]
    public async Task A_week_old_message_is_purged_and_a_newer_one_stays()
    {
        await using var db = await SeedAsync();
        await using var replica = Replica(channel);
        var old = await replica.Store.AddAsync(user, "old", "message", "info", null);
        var recent = await replica.Store.AddAsync(user, "recent", "message", "info", null);
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync($"UPDATE core.user_notifications SET created_at_utc = now() - interval '8 days' WHERE id = {old}"));

        await new EfAlertDeliveryOutbox(db).PurgeAsync();

        (await db.UserNotifications.AsNoTracking().Select(row => row.Id).ToListAsync()).Should().Equal(recent);
        (await db.AlertDeliveryOutbox.AsNoTracking().Select(row => row.UserNotificationId).ToListAsync()).Should().Equal(recent);
    }

    [Fact]
    public async Task A_row_without_a_parent_is_refused()
    {
        await using var db = await SeedAsync();
        db.AlertDeliveryOutbox.Add(new AlertDeliveryOutboxRow
        {
            SinkInstanceId = channel, Title = "t", Message = "m", Level = "info", State = "Pending",
        });

        var save = () => db.SaveChangesAsync();

        await save.Should().ThrowAsync<DbUpdateException>();
    }

    private sealed class ReplicaHost : IAsyncDisposable
    {
        private readonly ServiceProvider services;

        public ReplicaHost(string database, IReadOnlyDictionary<Guid, INotificationSink> running)
        {
            var plugins = Substitute.For<IPluginInstanceManager>();
            plugins.GetOutputPlugins().Returns([.. running.Select(entry => (entry.Key, (IOutputPlugin)entry.Value))]);
            plugins.GetOutputPlugin(Arg.Any<Guid>()).Returns(call => running.GetValueOrDefault(call.Arg<Guid>()));
            var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
            services = new ServiceCollection()
                .AddScoped(_ => TestDbContextFactory.CreateAsync(database, ensureFresh: false).GetAwaiter().GetResult())
                .AddScoped<IAlertDeliveryOutbox, EfAlertDeliveryOutbox>()
                .AddScoped(provider => new AlertDeliveryDispatcher(
                    provider.GetRequiredService<IAlertDeliveryOutbox>(),
                    new EfAlertDeliveryRecheck(provider.GetRequiredService<ReeveDbContext>()),
                    new PluginAlertNotificationSinkResolver(plugins), HomeConfigs.Default, time, NullLogger<AlertDeliveryDispatcher>.Instance))
                .BuildServiceProvider();
            Scopes = services.GetRequiredService<IServiceScopeFactory>();
            Sinks = new NotificationSinkCatalog(Scopes, plugins);
            Store = new EfUserNotificationStore(Scopes, Sinks);
            Sender = new OutboxSender(
                Scopes, Sinks, new OutboxKick(), new SettableConfigView<DeliveryState>(), time, NullLogger<OutboxSender>.Instance);
        }

        public IServiceScopeFactory Scopes { get; }
        public NotificationSinkCatalog Sinks { get; }
        public EfUserNotificationStore Store { get; }
        public OutboxSender Sender { get; }

        public async Task PassAsync()
        {
            await Sender.RunOnceAsync(CancellationToken.None);
            await Sender.Sending.WaitAsync(Patience);
        }

        public async ValueTask DisposeAsync()
        {
            Sender.Dispose();
            await services.DisposeAsync();
        }
    }
}
