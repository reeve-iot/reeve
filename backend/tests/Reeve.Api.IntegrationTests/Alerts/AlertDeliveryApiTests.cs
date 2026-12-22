using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.Notifications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests.Alerts;

[Collection("IntegrationTests")]
public sealed class AlertDeliveryApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public AlertDeliveryApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.ExcludedPermissions.Clear();
    }

    private async Task<Guid> SignInAsync(string name)
    {
        var id = await factory.CreateUserAsync(name, SeedIds.AdministratorRoleId, isBuiltInAdministrator: false);
        TestAuthHandler.UserId = id;
        TestAuthHandler.ExcludedPermissions.Clear();
        return id;
    }

    private async Task StoreAsync(AlertDeliverySettings settings)
    {
        using var scope = factory.Services.CreateScope();
        await settings.WriteAsync(scope.ServiceProvider.GetRequiredService<IRuntimeSettingsStore>());
    }

    private async Task<AlertDeliverySettings> StoredAsync()
    {
        using var scope = factory.Services.CreateScope();
        return await AlertDeliverySettings.ReadAsync(scope.ServiceProvider.GetRequiredService<ReeveDbContext>());
    }

    private WebApplicationFactory<Program> WithLiveSink(Guid instanceId)
    {
        var sink = Substitute.For<INotificationSink>();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetOutputPlugins().Returns(new (Guid InstanceId, IOutputPlugin Plugin)[] { (instanceId, sink) });
        return factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPluginInstanceManager>();
            services.AddSingleton(manager);
        }));
    }

    [Fact]
    public async Task A_save_persists_the_selection_and_writes_the_audit_entry()
    {
        var sink = await factory.CreatePluginInstanceAsync("sink-type", "Phone");
        var admin = await SignInAsync("delivery-saver");
        using var host = WithLiveSink(sink);
        using var live = host.CreateClient();

        var response = await live.PutAsJsonAsync("/api/alerts/delivery", new AlertDeliverySettingsDto("Warning", [sink]));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await response.Content.ReadFromJsonAsync<AlertDeliveryResponse>())!;
        body.Settings.SinkInstanceIds.Should().Equal(sink);
        body.AvailableSinks.Should().ContainSingle().Which.Should().Be(new AlertDeliverySinkDto(sink, "Phone", true, false));
        (await StoredAsync()).Should().BeEquivalentTo(new AlertDeliverySettings(IssueSeverity.Warning, [sink]), "the stored value reads back as saved");
        using var scope = factory.Services.CreateScope();
        var audit = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().AuditEntries.AsNoTracking()
            .SingleAsync(entry => entry.EventType == "alerts.delivery_changed");
        audit.UserId.Should().Be(admin);
        audit.MetadataJson.Should().Contain(sink.ToString()).And.Contain("Warning");
    }

    [Fact]
    public async Task A_sink_that_is_not_a_known_instance_is_refused_and_nothing_is_stored()
    {
        await SignInAsync("delivery-unknown");

        var response = await client.PutAsJsonAsync("/api/alerts/delivery", new AlertDeliverySettingsDto("Error", [Guid.NewGuid()]));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await StoredAsync()).SinkInstanceIds.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sink_that_was_seen_running_can_be_selected_while_it_is_down()
    {
        var sink = await factory.CreatePluginInstanceAsync("sink-type", "Restarting phone");
        await SignInAsync("delivery-restarting");
        using (var host = WithLiveSink(sink))
        using (var live = host.CreateClient())
            (await live.GetAsync("/api/alerts/delivery")).EnsureSuccessStatusCode();

        var response = await client.PutAsJsonAsync("/api/alerts/delivery", new AlertDeliverySettingsDto("Error", [sink]));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await response.Content.ReadFromJsonAsync<AlertDeliveryResponse>())!;
        body.AvailableSinks.Should().ContainSingle().Which.Should().Be(new AlertDeliverySinkDto(sink, "Restarting phone", false, false));
    }

    [Fact]
    public async Task A_user_notification_that_failed_is_not_a_failed_alert_delivery()
    {
        var sink = await factory.CreatePluginInstanceAsync("sink-type", "Phone");
        var user = await SignInAsync("delivery-user-failure");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var notification = new UserNotificationRow { UserId = user, Title = "t", Message = "m", Level = "info" };
            db.UserNotifications.Add(notification);
            await db.SaveChangesAsync();
            db.AlertDeliveryOutbox.Add(new AlertDeliveryOutboxRow
            {
                UserNotificationId = notification.Id, SinkInstanceId = sink, Title = "t", Message = "m", Level = "info",
                State = "Failed", CompletedAtUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var body = (await client.GetFromJsonAsync<AlertDeliveryResponse>("/api/alerts/delivery"))!;

        body.LastFailureAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task An_instance_that_was_never_a_running_sink_cannot_be_newly_selected()
    {
        var notASink = await factory.CreatePluginInstanceAsync("not-a-sink", "Thermostat");
        await SignInAsync("delivery-not-a-sink");

        var response = await client.PutAsJsonAsync("/api/alerts/delivery", new AlertDeliverySettingsDto("Error", [notASink]));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("Warning,Error")]
    [InlineData("Info")]
    public async Task A_threshold_that_is_not_one_of_the_three_names_is_refused(string severity)
    {
        await SignInAsync("delivery-severity");

        var response = await client.PutAsJsonAsync("/api/alerts/delivery", new AlertDeliverySettingsDto(severity, []));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_sink_that_stopped_running_stays_selected_and_can_be_saved_again()
    {
        var sink = await factory.CreatePluginInstanceAsync("sink-type", "Stopped phone");
        await StoreAsync(new AlertDeliverySettings(IssueSeverity.Error, [sink]));
        await SignInAsync("delivery-stopped");

        var response = await client.PutAsJsonAsync("/api/alerts/delivery", new AlertDeliverySettingsDto("Critical", [sink]));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await response.Content.ReadFromJsonAsync<AlertDeliveryResponse>())!;
        body.AvailableSinks.Should().ContainSingle().Which.Should().Be(new AlertDeliverySinkDto(sink, "Stopped phone", false, false));
    }

    [Fact]
    public async Task A_selected_sink_whose_instance_is_gone_is_listed_as_removed_and_delivery_can_still_be_turned_off()
    {
        var ghost = Guid.NewGuid();
        await StoreAsync(new AlertDeliverySettings(IssueSeverity.Error, [ghost]));
        await SignInAsync("delivery-ghost");

        var shown = (await (await client.GetAsync("/api/alerts/delivery")).Content.ReadFromJsonAsync<AlertDeliveryResponse>())!;
        var off = await client.PutAsJsonAsync("/api/alerts/delivery", new AlertDeliverySettingsDto("Error", []));

        shown.Settings.SinkInstanceIds.Should().Equal(ghost);
        shown.AvailableSinks.Should().ContainSingle(sink => sink.Id == ghost && sink.Removed && !sink.Running);
        off.StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredAsync()).SinkInstanceIds.Should().BeEmpty();
    }

    [Fact]
    public async Task A_removed_sink_that_is_sent_back_with_the_other_selections_is_dropped_not_refused()
    {
        var kept = await factory.CreatePluginInstanceAsync("sink-type", "Kept phone");
        var ghost = Guid.NewGuid();
        await StoreAsync(new AlertDeliverySettings(IssueSeverity.Error, [kept, ghost]));
        await SignInAsync("delivery-drop-ghost");

        var response = await client.PutAsJsonAsync("/api/alerts/delivery", new AlertDeliverySettingsDto("Error", [kept, ghost]));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredAsync()).SinkInstanceIds.Should().Equal(kept);
    }
}
