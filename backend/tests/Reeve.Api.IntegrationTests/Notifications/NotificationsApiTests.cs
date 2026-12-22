using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Contracts.Automations;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests.Notifications;

[Collection("IntegrationTests")]
public sealed class NotificationsApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public NotificationsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    private Task<Guid> UserAsync(string name) =>
        factory.CreateUserAsync(name, SeedIds.AdministratorRoleId, isBuiltInAdministrator: false);

    private static async Task SendAsync(WebApplicationFactory<Program> host, Guid userId, string title, CameraNotificationMedia? media = null)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAutomationNotificationService>()
            .SendNotificationAsync(userId, title, "Something happened.", null, media);
    }

    private async Task<UserNotificationListResponse> ListAsync(string query = "") =>
        (await client.GetFromJsonAsync<UserNotificationListResponse>($"/api/notifications{query}"))!;

    [Fact]
    public async Task A_new_client_gets_only_the_latest_id_and_from_there_the_messages_it_missed()
    {
        var user = await UserAsync("reader");
        TestAuthHandler.UserId = user;
        (await ListAsync()).Should().BeEquivalentTo(new UserNotificationListResponse([], 0));
        await SendAsync(factory, user, "Before");
        var start = await ListAsync();
        var media = new CameraNotificationMedia(Guid.NewGuid(), "1755940123.456789-abc123", CameraNotificationMediaKind.Clip);
        await SendAsync(factory, user, "First missed");
        await SendAsync(factory, user, "Second missed", media);

        var missed = await ListAsync($"?after={start.LatestId}");

        start.Items.Should().BeEmpty();
        start.LatestId.Should().BePositive();
        missed.Items.Select(item => item.Title).Should().Equal("First missed", "Second missed");
        missed.Items[1].CameraMedia.Should().Be(media);
        missed.LatestId.Should().Be(missed.Items[1].Id);
        (await ListAsync($"?after={missed.LatestId}")).Should().BeEquivalentTo(new UserNotificationListResponse([], missed.LatestId));
    }

    [Fact]
    public async Task A_limit_keeps_the_newest_messages()
    {
        var user = await UserAsync("limited");
        TestAuthHandler.UserId = user;
        foreach (var title in new[] { "1", "2", "3" }) await SendAsync(factory, user, title);

        (await ListAsync("?after=0&limit=2")).Items.Select(item => item.Title).Should().Equal("2", "3");
    }

    [Fact]
    public async Task Nobody_reads_the_messages_of_another_user()
    {
        var owner = await UserAsync("owner");
        await SendAsync(factory, owner, "Private");
        TestAuthHandler.UserId = await UserAsync("stranger");

        (await ListAsync("?after=0")).Items.Should().BeEmpty();
        (await ListAsync()).LatestId.Should().Be(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public async Task A_limit_outside_1_to_50_is_refused(int limit)
    {
        (await client.GetAsync($"/api/notifications?after=0&limit={limit}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_failing_channel_does_not_fail_the_sender_and_the_message_stays_readable()
    {
        var channel = await factory.CreatePluginInstanceAsync("sink-type", "Phone");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = Substitute.For<INotificationSink>();
        sink.SendNotificationAsync(default!, default!, default, default, default)
            .ThrowsAsyncForAnyArgs(_ => { asked.TrySetResult(); return new HttpRequestException("ntfy unreachable"); });
        var plugins = Substitute.For<IPluginInstanceManager>();
        plugins.GetOutputPlugins().Returns(new (Guid InstanceId, IOutputPlugin Plugin)[] { (channel, sink) });
        plugins.GetOutputPlugin(channel).Returns(sink);
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPluginInstanceManager>();
            services.AddSingleton(plugins);
        }));
        var user = await UserAsync("notified");
        TestAuthHandler.UserId = user;

        await SendAsync(host, user, "Leak");

        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        (await ListAsync("?after=0")).Items.Select(item => item.Title).Should().Equal("Leak");
    }
}
