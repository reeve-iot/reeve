using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.Fixtures;
using Reeve.Application.Onboarding;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.PluginAbstractions.Onboarding;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class DeviceOnboardingApiTests : IDisposable
{
    private const string BaseRoute = "api/onboarding";
    private const string Matter = "matter";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly List<Guid> registeredInstances = new();

    public DeviceOnboardingApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
    }

    public void Dispose()
    {
        foreach (var id in registeredInstances)
        {
            factory.UnregisterOnboardingProviderForTests(id);
        }

        TestAuthHandler.UserId = defaultUserId;
        factory.Clock.Reset();
    }

    private async Task ArrangePermittedAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesOnboardAsync();
    }

    private async Task<Guid> RegisterAsync(FakeOnboardingPlugin plugin, string pluginTypeId = "fake-onboarding")
    {
        var id = await factory.RegisterFakeOnboardingProviderAsync(plugin, pluginTypeId);
        registeredInstances.Add(id);
        return id;
    }

    private static DeviceOnboardingNetworkLocationDto Lan(string ip = "192.168.1.50", int port = 5540) => new(ip, port);

    private static DeviceOnboardingDeviceDescriptorDto Descriptor() => new(0x1234, 0x5678, 10);

    private async Task<DeviceOnboardingSessionDto> InitiateAsync(Guid instanceId, string kind = Matter)
    {
        var response = await client.PostAsJsonAsync(
            $"{BaseRoute}/initiate", new InitiateDeviceOnboardingRequest(kind, instanceId));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var session = await response.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        session.Should().NotBeNull();
        return session!;
    }

    private async Task<int> SessionCountForDefaultUserAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.OnboardingSessions.CountAsync(s => s.PrincipalId == TestAuthHandler.UserId);
    }

    [Fact]
    public async Task Offers_returns_single_offer_for_healthy_provider()
    {
        await ArrangePermittedAsync();
        var plugin = new FakeOnboardingPlugin(displayName: "Kitchen Matter Hub");
        var instanceId = await RegisterAsync(plugin);

        var response = await client.GetAsync($"{BaseRoute}/offers");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var offers = await response.Content.ReadFromJsonAsync<IReadOnlyList<DeviceOnboardingOfferDto>>();
        offers.Should().ContainSingle();
        var offer = offers!.Single();
        offer.Kind.Should().Be(Matter);
        offer.PluginInstanceId.Should().Be(instanceId);
        offer.DisplayName.Should().Be("Kitchen Matter Hub");
        offer.Context.Should().NotBeNull();
        offer.Context.Thread.Should().BeNull();
    }

    [Fact]
    public async Task Offers_shows_provider_whose_context_throws_as_unavailable_beside_the_healthy_one()
    {
        await ArrangePermittedAsync();
        var healthy = new FakeOnboardingPlugin(displayName: "Healthy Hub");
        var healthyId = await RegisterAsync(healthy);
        var throwing = new FakeOnboardingPlugin(displayName: "Broken Hub") { ThrowOnGetContext = true };
        var throwingId = await RegisterAsync(throwing, pluginTypeId: "fake-onboarding-broken");

        var response = await client.GetAsync($"{BaseRoute}/offers");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var offers = await response.Content.ReadFromJsonAsync<IReadOnlyList<DeviceOnboardingOfferDto>>();
        offers.Should().HaveCount(2);

        var healthyOffer = offers!.Single(o => o.PluginInstanceId == healthyId);
        healthyOffer.IsAvailable.Should().BeTrue();
        healthyOffer.UnavailableReason.Should().BeNull();

        var brokenOffer = offers!.Single(o => o.PluginInstanceId == throwingId);
        brokenOffer.IsAvailable.Should().BeFalse("a provider whose context throws cannot be onboarded against");
        brokenOffer.UnavailableReason.Should().NotBeNullOrWhiteSpace(
            "the operator needs to be told WHY it is disabled, which is the whole point of showing it");
    }

    [Fact]
    public async Task Offers_forbidden_for_authenticated_but_unpermissioned_principal()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await RegisterAsync(new FakeOnboardingPlugin());

        var response = await client.GetAsync($"{BaseRoute}/offers");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Offers_empty_when_permitted_but_no_live_provider()
    {
        await ArrangePermittedAsync();

        var response = await client.GetAsync($"{BaseRoute}/offers");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var offers = await response.Content.ReadFromJsonAsync<IReadOnlyList<DeviceOnboardingOfferDto>>();
        offers.Should().BeEmpty();
    }

    [Fact]
    public async Task Initiate_creates_pending_session_for_valid_target()
    {
        await ArrangePermittedAsync();
        var instanceId = await RegisterAsync(new FakeOnboardingPlugin());

        var session = await InitiateAsync(instanceId);

        session.SessionId.Should().NotBeNullOrWhiteSpace();
        session.Kind.Should().Be(Matter);
        session.PluginInstanceId.Should().Be(instanceId);
        session.Status.Should().Be(DeviceOnboardingSessionState.Pending);
        session.NodeId.Should().BeNull();
    }

    [Fact]
    public async Task Initiate_rejects_unknown_instance_and_creates_no_session()
    {
        await ArrangePermittedAsync();
        await RegisterAsync(new FakeOnboardingPlugin());

        var response = await client.PostAsJsonAsync(
            $"{BaseRoute}/initiate", new InitiateDeviceOnboardingRequest(Matter, Guid.NewGuid()));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await SessionCountForDefaultUserAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Initiate_rejects_kind_mismatch_and_creates_no_session()
    {
        await ArrangePermittedAsync();
        var instanceId = await RegisterAsync(new FakeOnboardingPlugin(onboardingKind: Matter));

        var response = await client.PostAsJsonAsync(
            $"{BaseRoute}/initiate", new InitiateDeviceOnboardingRequest("zwave", instanceId));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await SessionCountForDefaultUserAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Initiate_rejects_enabled_instance_that_is_not_a_live_provider()
    {
        await ArrangePermittedAsync();
        var instanceId = await factory.CreatePluginInstanceAsync("not-a-provider", "No Provider", isEnabled: true);

        var response = await client.PostAsJsonAsync(
            $"{BaseRoute}/initiate", new InitiateDeviceOnboardingRequest(Matter, instanceId));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SessionCountForDefaultUserAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Complete_re_fetches_the_thread_dataset_and_uses_the_current_one()
    {
        await ArrangePermittedAsync();
        var plugin = new FakeOnboardingPlugin(commissionedNodeId: "node-thread1")
        {
            ContextThread = new ThreadOperationalDataset("0e08STALEdatasetkey", "aabbccdd"),
        };
        var instanceId = await RegisterAsync(plugin);
        var session = await InitiateAsync(instanceId);
        var contextCallsAfterInitiate = plugin.ContextCallCount;

        plugin.ContextThread = new ThreadOperationalDataset("0e08ROTATEDdatasetkey", "aabbccdd");

        var response = await client.PostAsJsonAsync(
            $"{BaseRoute}/complete",
            new CompleteDeviceOnboardingRequest(session.SessionId, Lan(), "20202021", Descriptor()));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        plugin.ContextCallCount.Should().BeGreaterThan(
            contextCallsAfterInitiate, "complete re-asks the provider because nothing was persisted");
        plugin.LastCompleteContext!.Thread!.OperationalDatasetTlv.Should().Be(
            "0e08ROTATEDdatasetkey", "the commission must use the dataset the mesh serves now");
    }

    [Fact]
    public async Task Initiate_persists_no_thread_network_key_on_the_session_row()
    {
        await ArrangePermittedAsync();
        const string secretNetworkKey = "0e08SECRETTHREADNETWORKKEY";
        var plugin = new FakeOnboardingPlugin(commissionedNodeId: "node-thread2")
        {
            ContextThread = new ThreadOperationalDataset(secretNetworkKey, "aabbccdd"),
        };
        var instanceId = await RegisterAsync(plugin);
        await InitiateAsync(instanceId);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.OnboardingSessions.AsNoTracking().SingleAsync();

        var persisted = db.Entry(row).Properties
            .Select(property => property.CurrentValue?.ToString() ?? string.Empty)
            .ToArray();

        persisted.Should().NotBeEmpty();
        persisted.Should().NotContain(
            value => value.Contains(secretNetworkKey, StringComparison.Ordinal),
            "the Thread network key is a credential for the owner's mesh and is never written to a row");
    }

    [Fact]
    public async Task Complete_happy_path_commissions_records_node_and_leaves_session_commissioning()
    {
        await ArrangePermittedAsync();
        var plugin = new FakeOnboardingPlugin(commissionedNodeId: "node-abc123");
        var instanceId = await RegisterAsync(plugin);
        var session = await InitiateAsync(instanceId);

        var response = await client.PostAsJsonAsync(
            $"{BaseRoute}/complete",
            new CompleteDeviceOnboardingRequest(session.SessionId, Lan(), "20202021", Descriptor()));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var completed = await response.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        completed.Should().NotBeNull();
        completed!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning);
        completed.NodeId.Should().Be("node-abc123");
        completed.DeviceRef.Should().BeNull();

        plugin.CompleteCallCount.Should().Be(1);
        plugin.LastCompleteResult.Should().NotBeNull();
        plugin.LastCompleteResult!.NetworkLocation.IpAddress.Should().Be("192.168.1.50");

        var getResponse = await client.GetAsync($"{BaseRoute}/session/{session.SessionId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var fetched = await getResponse.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        fetched!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning);
        fetched.NodeId.Should().Be("node-abc123");
    }

    [Fact]
    public async Task Complete_rejects_public_network_location_without_invoking_provider()
    {
        await ArrangePermittedAsync();
        var plugin = new FakeOnboardingPlugin();
        var instanceId = await RegisterAsync(plugin);
        var session = await InitiateAsync(instanceId);

        var response = await client.PostAsJsonAsync(
            $"{BaseRoute}/complete",
            new CompleteDeviceOnboardingRequest(session.SessionId, Lan("8.8.8.8"), "20202021", Descriptor()));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var completed = await response.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        completed!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        completed.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Terminal);
        plugin.CompleteCallCount.Should().Be(0);
    }

    [Fact]
    public async Task Complete_is_idempotent_and_does_not_double_commission()
    {
        await ArrangePermittedAsync();
        var plugin = new FakeOnboardingPlugin(commissionedNodeId: "node-dup");
        var instanceId = await RegisterAsync(plugin);
        var session = await InitiateAsync(instanceId);

        var first = await client.PostAsJsonAsync(
            $"{BaseRoute}/complete",
            new CompleteDeviceOnboardingRequest(session.SessionId, Lan(), "20202021", Descriptor()));
        first.StatusCode.Should().Be(HttpStatusCode.OK);

        var second = await client.PostAsJsonAsync(
            $"{BaseRoute}/complete",
            new CompleteDeviceOnboardingRequest(session.SessionId, Lan(), "20202021", Descriptor()));

        second.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await second.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        body!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning);
        body.NodeId.Should().Be("node-dup");
        plugin.CompleteCallCount.Should().Be(1);
    }

    [Fact]
    public async Task Complete_fails_when_target_instance_removed_mid_onboarding()
    {
        await ArrangePermittedAsync();
        var instanceId = await RegisterAsync(new FakeOnboardingPlugin());
        var session = await InitiateAsync(instanceId);

        factory.UnregisterOnboardingProviderForTests(instanceId);
        registeredInstances.Remove(instanceId);

        var response = await client.PostAsJsonAsync(
            $"{BaseRoute}/complete",
            new CompleteDeviceOnboardingRequest(session.SessionId, Lan(), "20202021", Descriptor()));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var completed = await response.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        completed!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        completed.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Retryable);
    }

    [Fact]
    public async Task Complete_on_a_failed_retryable_session_reattempts_the_commission_on_the_same_session()
    {
        await ArrangePermittedAsync();
        var plugin = new FakeOnboardingPlugin(commissionedNodeId: "node-retry");
        plugin.CommissionResultFactory = _ => plugin.CompleteCallCount == 1
            ? new CommissionResult(string.Empty, string.Empty, CommissionStatus.Failed)
            : new CommissionResult("node-retry", "fabric-retry", CommissionStatus.Commissioned);
        var instanceId = await RegisterAsync(plugin);
        var session = await InitiateAsync(instanceId);

        var first = await client.PostAsJsonAsync(
            $"{BaseRoute}/complete",
            new CompleteDeviceOnboardingRequest(session.SessionId, Lan(), "20202021", Descriptor()));
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        var firstBody = await first.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        firstBody!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        firstBody.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Retryable);
        plugin.CompleteCallCount.Should().Be(1);

        var second = await client.PostAsJsonAsync(
            $"{BaseRoute}/complete",
            new CompleteDeviceOnboardingRequest(session.SessionId, Lan(), "20202021", Descriptor()));

        second.StatusCode.Should().Be(HttpStatusCode.OK);
        var secondBody = await second.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        secondBody!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning);
        secondBody.NodeId.Should().Be("node-retry");
        secondBody.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.None);
        plugin.CompleteCallCount.Should().Be(2, "the re-complete on a failed(retryable) session re-drives the provider");
    }

    [Fact]
    public async Task GetSession_returns_status_to_owner()
    {
        await ArrangePermittedAsync();
        var instanceId = await RegisterAsync(new FakeOnboardingPlugin());
        var session = await InitiateAsync(instanceId);

        var response = await client.GetAsync($"{BaseRoute}/session/{session.SessionId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var fetched = await response.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        fetched!.SessionId.Should().Be(session.SessionId);
        fetched.Status.Should().Be(DeviceOnboardingSessionState.Pending);
    }

    [Fact]
    public async Task GetSession_returns_404_for_a_different_principal()
    {
        await ArrangePermittedAsync();
        var instanceId = await RegisterAsync(new FakeOnboardingPlugin());
        var session = await InitiateAsync(instanceId);

        var otherUserId = await factory.CreateUserAsync($"onboard-other-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = otherUserId;

        var response = await client.GetAsync($"{BaseRoute}/session/{session.SessionId}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetSession_returns_404_for_unknown_id()
    {
        await ArrangePermittedAsync();

        var response = await client.GetAsync($"{BaseRoute}/session/does-not-exist");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static readonly HttpStatusCode[] UnrecoverableRefusalCodes =
    {
        HttpStatusCode.BadRequest,
        HttpStatusCode.NotFound,
        HttpStatusCode.MethodNotAllowed,
        HttpStatusCode.Conflict,
        HttpStatusCode.Gone,
        HttpStatusCode.UnprocessableEntity,
    };

    [Fact]
    public async Task Cancel_terminates_a_pending_session_and_the_session_endpoint_reports_cancelled()
    {
        await ArrangePermittedAsync();
        var instanceId = await RegisterAsync(new FakeOnboardingPlugin());
        var session = await InitiateAsync(instanceId);

        var response = await client.PostAsync($"{BaseRoute}/session/{session.SessionId}/cancel", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var cancelled = await response.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        cancelled!.Status.Should().Be(DeviceOnboardingSessionState.Cancelled);
        cancelled.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.None, "a cancel is not a failure");

        var getResponse = await client.GetAsync($"{BaseRoute}/session/{session.SessionId}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var fetched = await getResponse.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        fetched!.Status.Should().Be(DeviceOnboardingSessionState.Cancelled);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.OnboardingSessions.AsNoTracking().SingleAsync(s => s.Id == session.SessionId);
        row.Status.Should().Be(OnboardingSessionStatus.Cancelled);
        row.CompletedAtUtc.Should().NotBeNull("Cancel reuses CompletedAtUtc as the retention anchor");
    }

    [Fact]
    public async Task Cancel_reports_the_new_status_as_the_wire_string_never_an_ordinal()
    {
        await ArrangePermittedAsync();
        var instanceId = await RegisterAsync(new FakeOnboardingPlugin());
        var session = await InitiateAsync(instanceId);
        await client.PostAsync($"{BaseRoute}/session/{session.SessionId}/cancel", content: null);

        var raw = await client.GetStringAsync($"{BaseRoute}/session/{session.SessionId}");

        raw.Should().Contain("\"status\":\"Cancelled\"");
        raw.Should().NotContain("\"status\":4", "the session state is a wire STRING, not an ordinal");
        raw.Should().NotMatchRegex("\"status\":\\d");
    }

    [Fact]
    public async Task Cancel_is_refused_from_commissioning_with_an_unrecoverable_status_code()
    {
        await ArrangePermittedAsync();
        var plugin = new FakeOnboardingPlugin(commissionedNodeId: "node-cancel-refused");
        var instanceId = await RegisterAsync(plugin);
        var session = await InitiateAsync(instanceId);
        var completed = await client.PostAsJsonAsync(
            $"{BaseRoute}/complete",
            new CompleteDeviceOnboardingRequest(session.SessionId, Lan(), "20202021", Descriptor()));
        completed.StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.PostAsync($"{BaseRoute}/session/{session.SessionId}/cancel", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        response.StatusCode.Should().BeOneOf(UnrecoverableRefusalCodes);
        var body = await response.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        body!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning, "the refusal returns the CURRENT state");

        var fetched = await (await client.GetAsync($"{BaseRoute}/session/{session.SessionId}"))
            .Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        fetched!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning);
        fetched.NodeId.Should().Be("node-cancel-refused");
    }

    [Fact]
    public async Task Cancel_is_refused_from_a_terminal_failure_with_an_unrecoverable_status_code()
    {
        await ArrangePermittedAsync();
        var instanceId = await RegisterAsync(new FakeOnboardingPlugin());
        var session = await InitiateAsync(instanceId);
        var failed = await client.PostAsJsonAsync(
            $"{BaseRoute}/complete",
            new CompleteDeviceOnboardingRequest(session.SessionId, Lan("8.8.8.8"), "20202021", Descriptor()));
        (await failed.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>())!
            .Status.Should().Be(DeviceOnboardingSessionState.Failed);

        var response = await client.PostAsync($"{BaseRoute}/session/{session.SessionId}/cancel", content: null);

        response.StatusCode.Should().BeOneOf(UnrecoverableRefusalCodes);
        var body = await response.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        body!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
    }

    [Fact]
    public async Task Cancel_twice_refuses_the_second_call()
    {
        await ArrangePermittedAsync();
        var instanceId = await RegisterAsync(new FakeOnboardingPlugin());
        var session = await InitiateAsync(instanceId);

        var first = await client.PostAsync($"{BaseRoute}/session/{session.SessionId}/cancel", content: null);
        first.StatusCode.Should().Be(HttpStatusCode.OK);

        var second = await client.PostAsync($"{BaseRoute}/session/{session.SessionId}/cancel", content: null);

        second.StatusCode.Should().BeOneOf(UnrecoverableRefusalCodes);
        var body = await second.Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        body!.Status.Should().Be(DeviceOnboardingSessionState.Cancelled);
    }

    [Fact]
    public async Task Cancel_forbidden_for_authenticated_but_unpermissioned_principal()
    {
        await ArrangePermittedAsync();
        var instanceId = await RegisterAsync(new FakeOnboardingPlugin());
        var session = await InitiateAsync(instanceId);

        var unpermissioned = await factory.CreateUserAsync($"onboard-noperm-{Guid.NewGuid():N}", SeedIds.GuestRoleId);
        TestAuthHandler.UserId = unpermissioned;

        var response = await client.PostAsync($"{BaseRoute}/session/{session.SessionId}/cancel", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        TestAuthHandler.UserId = defaultUserId;
        var fetched = await (await client.GetAsync($"{BaseRoute}/session/{session.SessionId}"))
            .Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        fetched!.Status.Should().Be(DeviceOnboardingSessionState.Pending);
    }

    [Fact]
    public async Task Cancel_returns_404_for_a_different_principal_and_leaves_the_session_pending()
    {
        await ArrangePermittedAsync();
        var instanceId = await RegisterAsync(new FakeOnboardingPlugin());
        var session = await InitiateAsync(instanceId);
        var owner = TestAuthHandler.UserId;

        var otherUserId = await factory.CreateUserAsync($"onboard-other-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = otherUserId;

        var response = await client.PostAsync($"{BaseRoute}/session/{session.SessionId}/cancel", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        TestAuthHandler.UserId = owner;
        var fetched = await (await client.GetAsync($"{BaseRoute}/session/{session.SessionId}"))
            .Content.ReadFromJsonAsync<DeviceOnboardingSessionDto>();
        fetched!.Status.Should().Be(DeviceOnboardingSessionState.Pending, "a foreign cancel must be a no-op");
    }

    [Fact]
    public async Task Cancel_returns_404_for_unknown_id()
    {
        await ArrangePermittedAsync();

        var response = await client.PostAsync($"{BaseRoute}/session/does-not-exist/cancel", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Created_session_is_durable_and_readable_through_a_fresh_store_scope()
    {
        await ArrangePermittedAsync();
        var instanceId = await RegisterAsync(new FakeOnboardingPlugin());
        var session = await InitiateAsync(instanceId);

        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IOnboardingSessionStore>();
        var reloaded = await store.GetAsync(session.SessionId, TestAuthHandler.UserId);

        reloaded.Should().NotBeNull();
        reloaded!.Id.Should().Be(session.SessionId);
        reloaded.PluginInstanceId.Should().Be(instanceId);
        reloaded.Status.Should().Be(OnboardingSessionStatus.Pending);
    }
}
