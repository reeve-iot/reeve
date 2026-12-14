using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Application.Onboarding;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Persistence;
using Reeve.Infrastructure.Tests.Plugins.Cluster;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Onboarding;
using Xunit;

namespace Reeve.Infrastructure.Tests.Onboarding;

public sealed class DeviceOnboardingServiceTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private const string SecretPasscode = "S3CR3T-PASSCODE-DO-NOT-LOG-20495";

    [Fact]
    public async Task GetOffers_aggregates_all_live_offerable_authorized_providers()
    {
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var (b, idB) = OnboardingProvider("zwave", "Z-Wave");
        var manager = ManagerWith((a, idA), (b, idB));
        var service = Service(manager, new FakeSessionStore());

        var offers = await service.GetOffersAsync(Caller(idA, idB));

        offers.Should().HaveCount(2);
        offers.Should().ContainSingle(o => o.PluginInstanceId == idA && o.Kind == "matter" && o.DisplayName == "Matter");
        offers.Should().ContainSingle(o => o.PluginInstanceId == idB && o.Kind == "zwave" && o.DisplayName == "Z-Wave");
        offers.Should().NotBeEmpty().And.OnlyContain(o => o.Context != null && o.Context.Thread == null);
    }

    [Fact]
    public async Task GetOffers_maps_the_provider_thread_dataset_including_border_agent_id_onto_the_offer_context()
    {
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.ContextThread = new ThreadOperationalDataset("0e08DEADBEEFdatasetkey", "aabbccdd");
        var manager = ManagerWith((a, idA));
        var service = Service(manager, new FakeSessionStore());

        var offers = await service.GetOffersAsync(Caller(idA));

        var offer = offers.Should().ContainSingle(o => o.PluginInstanceId == idA).Subject;
        offer.Context.Thread.Should().NotBeNull("the provider surfaced a Thread operational dataset");
        offer.Context.Thread!.OperationalDatasetTlv.Should().Be("0e08DEADBEEFdatasetkey");
        offer.Context.Thread.BorderAgentId.Should().Be("aabbccdd", "the non-secret BorderAgentId must thread through MapContext");
    }

    [Fact]
    public void Thread_dataset_dto_carries_border_agent_id_and_redacts_the_secret_tlv_in_its_string_form()
    {
        const string secretTlv = "0e08DEADBEEFdatasetkey";
        var dto = new DeviceOnboardingThreadDatasetDto(secretTlv, BorderAgentId: "aabbccdd");

        dto.OperationalDatasetTlv.Should().Be(secretTlv);
        dto.BorderAgentId.Should().Be("aabbccdd");

        var text = dto.ToString();
        text.Should().Contain("***REDACTED***", "the TLV embeds the Thread network key and must be redacted");
        text.Should().NotContain(secretTlv, "the SECRET Thread dataset TLV must never appear in ToString()");
        text.Should().Contain("aabbccdd", "BorderAgentId is a public mDNS identifier and is safe to print");
    }

    [Fact]
    public async Task GetOffers_reports_a_throwing_provider_as_unavailable_and_leaves_the_healthy_one_alone()
    {
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var (b, idB) = OnboardingProvider("zwave", "Z-Wave");
        b.ContextFault = new InvalidOperationException("provider context blew up");
        var manager = ManagerWith((a, idA), (b, idB));
        var service = Service(manager, new FakeSessionStore());

        var offers = await service.GetOffersAsync(Caller(idA, idB));

        offers.Should().Contain(o => o.PluginInstanceId == idA && o.IsAvailable);
        var failed = offers.Should().ContainSingle(o => o.PluginInstanceId == idB).Subject;
        failed.IsAvailable.Should().BeFalse();
        failed.UnavailableReason.Should().NotBeNullOrWhiteSpace();
        failed.UnavailableReason.Should().NotContain("blew up",
            "the reason is operator-facing — it must never carry exception detail or provider internals");
    }

    [Fact]
    public async Task GetOffers_reports_a_slow_provider_as_unavailable_rather_than_dropping_it()
    {
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var (b, idB) = OnboardingProvider("zwave", "Z-Wave");
        b.HangContext = true;
        var manager = ManagerWith((a, idA), (b, idB));
        var time = new TimerLog();
        var service = Service(manager, new FakeSessionStore(), contextTimeout: TimeSpan.FromMilliseconds(100), time: time);

        var offering = service.GetOffersAsync(Caller(idA, idB));
        await time.TimerWithDue(TimeSpan.FromMilliseconds(100)).WaitAsync(Patience);
        time.Advance(TimeSpan.FromMilliseconds(100));
        await time.TimerWithDue(TimeSpan.FromMilliseconds(100)).WaitAsync(Patience);
        time.Advance(TimeSpan.FromMilliseconds(100));
        var offers = await offering.WaitAsync(Patience);

        offers.Should().Contain(o => o.PluginInstanceId == idA && o.IsAvailable);
        offers.Should().ContainSingle(o => o.PluginInstanceId == idB && !o.IsAvailable);
    }

    [Fact]
    public async Task An_unavailable_offer_carries_an_empty_context_so_a_client_cannot_act_on_stale_data()
    {
        var (b, idB) = OnboardingProvider("matter", "Matter");
        b.HangContext = true;
        var manager = ManagerWith((b, idB));
        var time = new TimerLog();
        var service = Service(manager, new FakeSessionStore(), contextTimeout: TimeSpan.FromMilliseconds(100), time: time);

        var offering = service.GetOffersAsync(Caller(idB));
        await time.TimerWithDue(TimeSpan.FromMilliseconds(100)).WaitAsync(Patience);
        time.Advance(TimeSpan.FromMilliseconds(100));
        var offers = await offering.WaitAsync(Patience);

        var offer = offers.Should().ContainSingle().Subject;
        offer.IsAvailable.Should().BeFalse();
        offer.Context.Thread.Should().BeNull(
            "no context was obtained — an unavailable offer must not imply a usable Thread dataset");
    }

    [Fact]
    public async Task GetOffers_returns_empty_for_an_unauthorized_caller()
    {
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var service = Service(manager, new FakeSessionStore());

        var offers = await service.GetOffersAsync(new OnboardingCaller(Guid.NewGuid(), new HashSet<Guid>()));

        offers.Should().BeEmpty();
    }

    [Fact]
    public async Task GetOffers_excludes_instances_the_caller_is_not_authorized_for()
    {
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var (b, idB) = OnboardingProvider("zwave", "Z-Wave");
        var manager = ManagerWith((a, idA), (b, idB));
        var service = Service(manager, new FakeSessionStore());

        var offers = await service.GetOffersAsync(Caller(idA));

        offers.Should().ContainSingle(o => o.PluginInstanceId == idA);
        offers.Should().NotContain(o => o.PluginInstanceId == idB);
    }

    [Fact]
    public async Task GetOffers_excludes_an_authorized_instance_that_is_not_an_onboarding_provider()
    {
        var plainId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetOnboardingProviders().Returns(Array.Empty<IDeviceOnboardingProvider>());
        manager.GetPlugin(plainId).Returns(new PlainPlugin());
        var service = Service(manager, new FakeSessionStore());

        var offers = await service.GetOffersAsync(Caller(plainId));

        offers.Should().BeEmpty();
    }

    [Fact]
    public async Task Initiate_creates_a_pending_session_after_checking_the_provider_can_produce_a_context()
    {
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var service = Service(manager, store);

        var result = await service.InitiateAsync(Caller(idA), new InitiateDeviceOnboardingRequest("matter", idA));

        result.Status.Should().Be(InitiateOnboardingStatus.Created);
        result.Session.Should().NotBeNull();
        result.Session!.SessionId.Should().NotBeNullOrWhiteSpace();
        result.Session.Status.Should().Be(DeviceOnboardingSessionState.Pending);
        result.Session.Kind.Should().Be("matter");
        result.Session.PluginInstanceId.Should().Be(idA);

        store.CreateCount.Should().Be(1);
        var created = store.Sessions.Single();
        created.PluginInstanceId.Should().Be(idA);
        created.Kind.Should().Be("matter");
        a.ContextRequested.Should().BeTrue(
            "initiate asks the provider for a context to prove the target is usable before the user scans anything");
    }

    [Fact]
    public async Task Initiate_is_forbidden_and_creates_no_session_when_caller_not_authorized_for_the_target()
    {
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var service = Service(manager, store);

        var result = await service.InitiateAsync(
            new OnboardingCaller(Guid.NewGuid(), new HashSet<Guid>()),
            new InitiateDeviceOnboardingRequest("matter", idA));

        result.Status.Should().Be(InitiateOnboardingStatus.Forbidden);
        result.Session.Should().BeNull();
        store.CreateCount.Should().Be(0);
    }

    [Fact]
    public async Task Initiate_reports_target_unavailable_and_creates_no_session_when_instance_not_live()
    {
        var deadId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetOnboardingProviders().Returns(Array.Empty<IDeviceOnboardingProvider>());
        manager.GetPlugin(deadId).Returns((IReevePlugin?)null);
        var store = new FakeSessionStore();
        var service = Service(manager, store);

        var result = await service.InitiateAsync(Caller(deadId), new InitiateDeviceOnboardingRequest("matter", deadId));

        result.Status.Should().Be(InitiateOnboardingStatus.TargetUnavailable);
        store.CreateCount.Should().Be(0);
    }

    [Fact]
    public async Task Initiate_reports_target_unavailable_when_instance_is_not_an_onboarding_provider()
    {
        var plainId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetOnboardingProviders().Returns(Array.Empty<IDeviceOnboardingProvider>());
        manager.GetPlugin(plainId).Returns(new PlainPlugin());
        var store = new FakeSessionStore();
        var service = Service(manager, store);

        var result = await service.InitiateAsync(Caller(plainId), new InitiateDeviceOnboardingRequest("matter", plainId));

        result.Status.Should().Be(InitiateOnboardingStatus.TargetUnavailable);
        store.CreateCount.Should().Be(0);
    }

    [Fact]
    public async Task Initiate_reports_kind_mismatch_when_the_requested_kind_is_not_the_targets_kind()
    {
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var service = Service(manager, store);

        var result = await service.InitiateAsync(Caller(idA), new InitiateDeviceOnboardingRequest("zwave", idA));

        result.Status.Should().Be(InitiateOnboardingStatus.KindMismatch);
        store.CreateCount.Should().Be(0);
    }

    [Fact]
    public async Task Initiate_reports_target_unavailable_and_creates_no_session_when_context_fetch_fails()
    {
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.ContextFault = new InvalidOperationException("cannot build context");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var service = Service(manager, store);

        var result = await service.InitiateAsync(Caller(idA), new InitiateDeviceOnboardingRequest("matter", idA));

        result.Status.Should().Be(InitiateOnboardingStatus.TargetUnavailable);
        store.CreateCount.Should().Be(0);
    }

    [Fact]
    public async Task GetSession_returns_the_status_to_the_owning_principal()
    {
        var owner = Guid.NewGuid();
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", Guid.NewGuid(), SessionPhase.Pending);
        var service = Service(Substitute.For<IPluginInstanceManager>(), store);

        var dto = await service.GetSessionAsync(session.Id, new OnboardingCaller(owner, new HashSet<Guid>()));

        dto.Should().NotBeNull();
        dto!.SessionId.Should().Be(session.Id);
        dto.Status.Should().Be(DeviceOnboardingSessionState.Pending);
    }

    [Fact]
    public async Task GetSession_returns_null_to_a_foreign_caller()
    {
        var owner = Guid.NewGuid();
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", Guid.NewGuid(), SessionPhase.Pending);
        var service = Service(Substitute.For<IPluginInstanceManager>(), store);

        var dto = await service.GetSessionAsync(session.Id, new OnboardingCaller(Guid.NewGuid(), new HashSet<Guid>()));

        dto.Should().BeNull();
    }

    [Fact]
    public async Task Complete_routes_to_the_matching_provider_and_records_the_node_without_creating_a_device()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CommissionNodeId = "node-42";
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        result.Access.Should().Be(CompleteOnboardingAccess.Ok);
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning);
        result.Session.NodeId.Should().Be("node-42");
        a.CompleteCount.Should().Be(1);
        store.SucceedCount.Should().Be(0);
        result.Session.DeviceRef.Should().BeNull();
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.None);
    }

    [Fact]
    public async Task Complete_forwards_the_network_location_and_passcode_to_the_matching_provider()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)),
            new CompleteDeviceOnboardingRequest(
                session.Id,
                new DeviceOnboardingNetworkLocationDto("192.168.1.55", 5540),
                SecretPasscode,
                new DeviceOnboardingDeviceDescriptorDto(0x1234, 0x5678, 10)));

        a.LastResult.Should().NotBeNull();
        a.LastResult!.NetworkLocation.IpAddress.Should().Be("192.168.1.55");
        a.LastResult.NetworkLocation.Port.Should().Be(5540);
        a.LastResult.Passcode.Should().Be(SecretPasscode, "the provider needs the real passcode to commission");
        a.LastResult.DeviceDescriptor.VendorId.Should().Be(0x1234);
    }

    [Fact]
    public async Task Complete_re_fetches_the_onboarding_context_from_the_live_provider()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.ContextThread = new ThreadOperationalDataset("0e08DEADBEEFdatasetkey", "aabbccdd");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        a.LastContext.Should().NotBeNull("the commission is handed a context");
        a.LastContext!.Thread.Should().NotBeNull();
        a.LastContext.Thread!.OperationalDatasetTlv.Should().Be("0e08DEADBEEFdatasetkey");
        a.ContextCount.Should().Be(1, "the seeded session carries no snapshot, so complete fetched the context itself");
    }

    [Fact]
    public async Task The_whole_flow_asks_the_provider_for_a_context_exactly_once_per_phase()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.ContextThread = new ThreadOperationalDataset("0e08DEADBEEFdatasetkey", "aabbccdd");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var service = Service(manager, store);
        var caller = new OnboardingCaller(owner, Set(idA));

        await service.GetOffersAsync(caller);
        a.ContextCount.Should().Be(1, "building the offer reads the context once per offerable provider");

        var initiated = await service.InitiateAsync(caller, new InitiateDeviceOnboardingRequest("matter", idA));
        initiated.Status.Should().Be(InitiateOnboardingStatus.Created);
        a.ContextCount.Should().Be(2, "initiate adds exactly ONE precondition read, not one per guard it evaluates");

        await service.GetSessionAsync(initiated.Session!.SessionId, caller);
        a.ContextCount.Should().Be(2, "an owner poll re-anchors the idle TTL and must never reach the provider");

        var completed = await service.CompleteAsync(caller, Complete(initiated.Session.SessionId));
        completed.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning);
        a.ContextCount.Should().Be(3,
            "the commission re-asks the live provider instead of reading a stored snapshot — three reads per flow");

        a.CompleteCount.Should().Be(1, "the extra context reads must not turn into extra commissions");
    }

    [Fact]
    public async Task Complete_commissions_with_the_current_dataset_not_the_one_the_session_started_with()
    {
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.ContextThread = new ThreadOperationalDataset("0e08STALEdatasetkey", "aabbccdd");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var service = Service(manager, store);

        var caller = Caller(idA);
        var initiated = await service.InitiateAsync(caller, new InitiateDeviceOnboardingRequest("matter", idA));
        initiated.Status.Should().Be(InitiateOnboardingStatus.Created);
        var sessionId = initiated.Session!.SessionId;

        a.ContextThread = new ThreadOperationalDataset("0e08ROTATEDdatasetkey", "aabbccdd");

        var completed = await service.CompleteAsync(caller, Complete(sessionId));
        completed.Access.Should().Be(CompleteOnboardingAccess.Ok);

        a.LastContext!.Thread!.OperationalDatasetTlv.Should().Be(
            "0e08ROTATEDdatasetkey",
            "the commission re-asks the provider, so it uses the dataset the mesh is serving now");
    }

    [Fact]
    public async Task Complete_fails_retryable_without_commissioning_when_the_provider_cannot_produce_a_context()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.ContextFault = new InvalidOperationException("border router is restarting");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        result.Access.Should().Be(CompleteOnboardingAccess.Ok);
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        result.Session.FailureKind.Should().Be(
            DeviceOnboardingFailureReasonKind.Retryable,
            "an unanswered context fetch means the provider is busy, not that the device cannot be onboarded");
        a.CompleteCount.Should().Be(0, "the commission must never run without the context it needs");
        store.Sessions.Single().NodeId.Should().BeNull("nothing was commissioned, so there is no node");
    }

    [Fact]
    public async Task Complete_context_failure_reason_carries_no_secret_and_no_provider_internals()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.ContextThread = new ThreadOperationalDataset("0e08DEADBEEFdatasetkey", "aabbccdd");
        a.ContextFault = new InvalidOperationException("otbr-agent: dbus call failed at /run/openthread.sock");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        result.Session!.FailureReason.Should().NotBeNullOrWhiteSpace();
        result.Session.FailureReason.Should().NotContain("0e08DEADBEEFdatasetkey");
        result.Session.FailureReason.Should().NotContain("openthread.sock", "provider internals must not reach a phone");
    }

    [Fact]
    public async Task Complete_fails_retryable_without_commissioning_when_the_context_fetch_times_out()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.HangContext = true;
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var time = new TimerLog();
        var service = Service(manager, store, time: time);

        var completing = service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));
        await time.TimerWithDue(TimeSpan.FromSeconds(5)).WaitAsync(Patience);
        time.Advance(TimeSpan.FromSeconds(5));
        var result = await completing.WaitAsync(Patience);

        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Retryable);
        a.CompleteCount.Should().Be(0, "a context that never arrived must not reach the commission");
    }

    [Fact]
    public async Task Complete_after_a_context_failure_reopens_and_commissions_on_the_next_attempt()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.ContextFault = new InvalidOperationException("border router is restarting");
        a.CommissionNodeId = "node-77";
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);
        var caller = new OnboardingCaller(owner, Set(idA));

        var first = await service.CompleteAsync(caller, Complete(session.Id));
        first.Session!.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Retryable);

        a.ContextFault = null;
        var second = await service.CompleteAsync(caller, Complete(session.Id));

        second.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning);
        second.Session.NodeId.Should().Be("node-77");
        store.ReopenCount.Should().Be(1, "the retryable failure was reopened rather than a new session being made");
        a.CompleteCount.Should().Be(1, "only the second attempt reached the commission");
    }

    [Fact]
    public async Task Complete_does_not_fail_a_session_a_concurrent_complete_moved_to_commissioning_mid_fetch()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        a.DuringContextFetch = () => store.BeginCommissioningAsync(session.Id).GetAwaiter().GetResult();
        a.ContextFault = new InvalidOperationException("border router is restarting");

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        result.Access.Should().Be(CompleteOnboardingAccess.Ok);
        store.Sessions.Single().Status.Should().Be(
            OnboardingSessionStatus.Commissioning,
            "the losing racer must leave the winner's commission alone, not overwrite it with Failed");
        store.Sessions.Single().FailureKind.Should().Be(
            OnboardingFailureKind.None, "no verdict belongs on a session another request is still commissioning");
    }

    [Fact]
    public async Task Complete_is_a_no_op_on_an_already_succeeded_session()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Succeeded);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        result.Access.Should().Be(CompleteOnboardingAccess.Ok);
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Succeeded);
        a.CompleteCount.Should().Be(0, "a succeeded session must not re-run the provider (idempotent)");
    }

    [Fact]
    public async Task Complete_on_a_retryable_failure_reattempts_the_commission_on_the_same_session()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CommissionNodeId = "node-retry-99";
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.FailedRetryable);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        result.Access.Should().Be(CompleteOnboardingAccess.Ok);
        a.CompleteCount.Should().Be(1, "a retryable failure must re-drive the provider on the same session");
        store.ReopenCount.Should().Be(1, "the session is reopened to Pending before the re-attempt");
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning,
            "the re-attempt drives the session back into commissioning");
        result.Session.NodeId.Should().Be("node-retry-99");
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.None,
            "the prior retryable failure is cleared on a successful re-attempt");
    }

    [Fact]
    public async Task Complete_on_a_retryable_failure_that_fails_again_stays_retryable_and_does_not_strand_the_session()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CommissionStatus = CommissionStatus.Failed;
        a.CommissionNodeId = string.Empty;
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.FailedRetryable);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        a.CompleteCount.Should().Be(1);
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Retryable,
            "a re-attempt that fails again is still retryable");
    }

    [Fact]
    public async Task Complete_on_a_terminal_failure_reports_terminal_and_does_not_reattempt()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.FailedTerminal);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        result.Access.Should().Be(CompleteOnboardingAccess.Ok);
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Terminal);
        a.CompleteCount.Should().Be(0);
    }

    [Fact]
    public async Task Complete_fails_the_session_when_the_target_instance_is_no_longer_live()
    {
        var owner = Guid.NewGuid();
        var goneId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetOnboardingProviders().Returns(Array.Empty<IDeviceOnboardingProvider>());
        manager.GetPlugin(goneId).Returns((IReevePlugin?)null);
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", goneId, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(goneId)), Complete(session.Id));

        result.Access.Should().Be(CompleteOnboardingAccess.Ok);
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        result.Session.FailureReason.Should().Contain("no longer available");
    }

    [Fact]
    public async Task Complete_routes_strictly_by_kind_and_does_not_call_a_provider_whose_kind_no_longer_matches()
    {
        var owner = Guid.NewGuid();
        var (repurposed, idA) = OnboardingProvider("zwave", "Z-Wave");
        var manager = ManagerWith((repurposed, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        repurposed.CompleteCount.Should().Be(0, "the session's kind does not match the live provider's kind");
    }

    [Fact]
    public async Task Complete_fails_retryable_when_the_provider_reports_a_failed_commission()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CommissionStatus = CommissionStatus.Failed;
        a.CommissionNodeId = string.Empty;
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Retryable);
        result.Session.NodeId.Should().BeNullOrEmpty("nothing joined, so there is no node to record");
        result.Session.FailureReason.Should().NotBe("commissioning failed",
            "the reason must name a cause; \"commissioning failed\" names nothing");
        store.SucceedCount.Should().Be(0);
    }

    [Fact]
    public async Task Complete_records_the_node_and_does_not_fail_when_a_failed_result_still_names_one()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CommissionStatus = CommissionStatus.Failed;
        a.CommissionNodeId = "2245995111443796326";
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        result.Access.Should().Be(CompleteOnboardingAccess.Ok);
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning,
            "the node is recorded and the session waits for device-sync to correlate it — exactly the "
            + "success path's state, which the lifecycle contract defines as the settled "
            + "node-recorded-awaiting-correlation answer");
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.None,
            "a node on the fabric is not a failure of any kind");
        result.Session.NodeId.Should().Be("2245995111443796326", "the commissioned node MUST be recorded");
        store.SucceedCount.Should().Be(0, "only the correlation may succeed the session");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("00")]
    [InlineData("0000000000000000")]
    [InlineData(" 0 ")]
    public async Task Complete_fails_retryable_when_a_failed_result_names_only_an_all_zero_node(string zeroNode)
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CommissionStatus = CommissionStatus.Failed;
        a.CommissionNodeId = zeroNode;
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Failed,
            "nothing reached the fabric, so the session must not sit in Commissioning waiting for a correlation "
            + "that can never happen");
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Retryable,
            "no fabric slot was burned and the hardware is untouched, so a fresh attempt is safe advice");
        result.Session.NodeId.Should().BeNullOrEmpty("an all-zero node id names no node, so there is none to record");
        store.SucceedCount.Should().Be(0);
    }

    [Fact]
    public async Task Complete_still_records_a_node_id_that_merely_contains_a_zero()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CommissionStatus = CommissionStatus.Failed;
        a.CommissionNodeId = "3030497042068142021";
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning);
        result.Session.NodeId.Should().Be("3030497042068142021");
    }

    [Fact]
    public async Task Complete_records_the_node_when_the_provider_reports_an_incomplete_interview()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CommissionStatus = CommissionStatus.NodeJoinedInterviewIncomplete;
        a.CommissionNodeId = "node-joined-1";
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning);
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.None);
        result.Session.NodeId.Should().Be("node-joined-1");
    }

    [Fact]
    public async Task Complete_does_not_assert_a_failure_when_the_commission_throws_after_the_node_may_have_joined()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CompleteFault = new InvalidOperationException(
            "The Matter adapter has no live gateway session — 'matter.cluster.read' cannot be delivered");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        result.Access.Should().Be(CompleteOnboardingAccess.Ok, "the fault must not surface as a 500");
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning,
            "an exception carries no evidence that the device failed, and the expensive guess is the one that tells "
            + "the phone to re-commission a node that may already be on the fabric");
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.None);
        result.Session.FailureReason.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task Complete_does_not_assert_a_failure_when_the_provider_times_out()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.HangComplete = true;
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var time = new TimerLog();
        var service = Service(manager, store, commissionTimeout: TimeSpan.FromMilliseconds(100), time: time);

        var completing = service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));
        await time.TimerWithDue(TimeSpan.FromMilliseconds(100)).WaitAsync(Patience);
        time.Advance(TimeSpan.FromMilliseconds(100));
        var result = await completing.WaitAsync(Patience);

        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning);
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.None);
        result.Session.NodeId.Should().BeNullOrEmpty(
            "no node was reported, so none is recorded — this is the absence of an answer, not one");
    }

    [Fact]
    public async Task Complete_returns_not_found_for_a_missing_or_foreign_session()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(Guid.NewGuid(), Set(idA)), Complete(session.Id));

        result.Access.Should().Be(CompleteOnboardingAccess.NotFound);
        a.CompleteCount.Should().Be(0);
    }

    [Fact]
    public async Task Complete_is_forbidden_when_the_owner_is_not_authorized_for_the_sessions_instance()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, new HashSet<Guid>()), Complete(session.Id));

        result.Access.Should().Be(CompleteOnboardingAccess.Forbidden);
        a.CompleteCount.Should().Be(0);
    }

    [Fact]
    public async Task Complete_rejects_a_public_address_fails_the_session_and_never_calls_the_provider()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)),
            new CompleteDeviceOnboardingRequest(
                session.Id,
                new DeviceOnboardingNetworkLocationDto("8.8.8.8", 5540),
                SecretPasscode,
                new DeviceOnboardingDeviceDescriptorDto(1, 2, 3)));

        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Terminal);
        result.Session.FailureReason.Should().Contain("invalid device address");
        a.CompleteCount.Should().Be(0, "a rejected address must never reach the provider");
    }

    [Theory]
    [InlineData("fe80::56ef:44ff:fe78:156e%47")]
    [InlineData("fe80::56ef:44ff:fe78:156e")]
    [InlineData("fe80::1")]
    [InlineData("169.254.10.20")]
    public async Task Complete_rejects_a_link_scoped_address_and_never_calls_the_provider(string ip)
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)),
            new CompleteDeviceOnboardingRequest(
                session.Id,
                new DeviceOnboardingNetworkLocationDto(ip, 5540),
                SecretPasscode,
                new DeviceOnboardingDeviceDescriptorDto(1, 2, 3)));

        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Terminal,
            "the same handoff will hand back the same unusable address, so retrying it is not the advice");
        result.Session.FailureReason.Should().Contain("setup code",
            "the reason must point at the flow that works — pairing by setup code lets the commissioner resolve the "
            + "device itself — rather than leaving the user with an address-shaped dead end");
        a.CompleteCount.Should().Be(0, "an address the commissioner cannot interpret must never reach the provider");
    }

    [Fact]
    public async Task Complete_rejects_a_scope_suffixed_ipv4_address_at_the_ssrf_gate()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)),
            new CompleteDeviceOnboardingRequest(
                session.Id,
                new DeviceOnboardingNetworkLocationDto("192.168.1.10%12", 5540),
                SecretPasscode,
                new DeviceOnboardingDeviceDescriptorDto(1, 2, 3)));

        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Terminal);
        a.CompleteCount.Should().Be(0, "a rejected address must never reach the provider");
    }

    [Fact]
    public async Task Complete_with_a_null_device_descriptor_fails_terminally_and_does_not_strand_commissioning()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)),
            new CompleteDeviceOnboardingRequest(
                session.Id,
                new DeviceOnboardingNetworkLocationDto("192.168.1.10", 5540),
                SecretPasscode,
                DeviceDescriptor: null!));

        result.Access.Should().Be(CompleteOnboardingAccess.Ok);
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Terminal);
        result.Session.FailureReason.Should().Contain("invalid device descriptor");
        a.CompleteCount.Should().Be(0, "a malformed request must never reach the provider");
    }

    [Fact]
    public async Task Complete_that_loses_the_commissioning_race_returns_current_state_rather_than_throwing()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore
        {
            BeginCommissioningFault = new DbUpdateConcurrencyException("another replica won the transition"),
        };
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var act = async () => await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        var result = await act.Should().NotThrowAsync();
        result.Which.Access.Should().Be(CompleteOnboardingAccess.Ok);
        a.CompleteCount.Should().Be(0, "the loser must not drive the provider a second time");
        result.Which.Session.Should().NotBeNull();
        result.Which.Session!.Status.Should().Be(DeviceOnboardingSessionState.Pending,
            "the loser's transition never persisted, so the reload must return the still-Pending persisted row");
        result.Which.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.None);
        result.Which.Session.NodeId.Should().BeNull();
    }

    [Theory]
    [InlineData(ContentionFailures.Ef10SaveChanges)]
    [InlineData(ContentionFailures.Ef11SaveChanges)]
    [InlineData(ContentionFailures.Ef10Query)]
    [InlineData(ContentionFailures.Ef11Query)]
    public async Task Complete_that_deadlocks_on_the_commissioning_write_returns_current_state_in_every_shape(string shape)
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore
        {
            BeginCommissioningFault = ContentionFailures.Of(shape, PostgresErrorCodes.DeadlockDetected),
        };
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var act = async () => await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        var result = await act.Should().NotThrowAsync();
        result.Which.Access.Should().Be(CompleteOnboardingAccess.Ok);
        result.Which.Session!.Status.Should().Be(DeviceOnboardingSessionState.Pending);
        a.CompleteCount.Should().Be(0);
    }

    [Theory]
    [InlineData(ContentionFailures.Ef10SaveChanges)]
    [InlineData(ContentionFailures.Ef11SaveChanges)]
    [InlineData(ContentionFailures.Ef10Query)]
    [InlineData(ContentionFailures.Ef11Query)]
    public async Task Complete_that_loses_the_connection_on_the_commissioning_write_surfaces_it_in_every_shape(string shape)
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var fault = ContentionFailures.ConnectionLost(shape);
        var store = new FakeSessionStore { BeginCommissioningFault = fault };
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var act = async () => await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(fault);
        a.CompleteCount.Should().Be(0);
    }

    public enum CompleteRejection
    {
        ProviderGone,
        PublicAddress,
        LinkScopedAddress,
        NullDescriptor
    }

    [Theory]
    [InlineData(CompleteRejection.ProviderGone)]
    [InlineData(CompleteRejection.PublicAddress)]
    [InlineData(CompleteRejection.LinkScopedAddress)]
    [InlineData(CompleteRejection.NullDescriptor)]
    public async Task Complete_rejection_does_not_fail_a_session_a_concurrent_complete_moved_to_commissioning(CompleteRejection rejection)
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = rejection == CompleteRejection.ProviderGone ? ManagerWith() : ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        store.BeforeFailAttempt = s => s.BeginCommissioning(DateTimeOffset.UtcNow);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), RequestFor(rejection, session.Id));

        result.Access.Should().Be(CompleteOnboardingAccess.Ok);
        session.Status.Should().Be(OnboardingSessionStatus.Commissioning,
            "the racer owns the session once it is Commissioning — this attempt's verdict is about ITS payload, not the row");
        session.FailureKind.Should().Be(OnboardingFailureKind.None);
        session.FailureReason.Should().BeNull();
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning,
            "the body must report the persisted truth, not the verdict this attempt wanted to write");
    }

    [Theory]
    [InlineData(CompleteRejection.ProviderGone)]
    [InlineData(CompleteRejection.PublicAddress)]
    [InlineData(CompleteRejection.LinkScopedAddress)]
    [InlineData(CompleteRejection.NullDescriptor)]
    public async Task Complete_rejection_still_fails_an_uncontended_pending_session(CompleteRejection rejection)
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = rejection == CompleteRejection.ProviderGone ? ManagerWith() : ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), RequestFor(rejection, session.Id));

        session.Status.Should().Be(OnboardingSessionStatus.Failed);
        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        session.FailureReason.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Complete_records_the_commissioned_node_when_a_retry_reopened_the_raced_session_to_pending()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CommissionNodeId = "0x1A2B3C";
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        a.DuringComplete = () =>
        {
            session.Fail(OnboardingFailureKind.Retryable, "the adapter did not report a node in time", DateTimeOffset.UtcNow);
            session.ReopenForRetry(DateTimeOffset.UtcNow);
        };

        var act = async () => await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        await act.Should().NotThrowAsync();
        session.NodeId.Should().Be("0x1A2B3C", "a reopened row still owns the commission its own earlier attempt started");
        session.Status.Should().Be(OnboardingSessionStatus.Commissioning);
        (await store.FindCommissionedForDeviceAsync(idA, "0x1A2B3C")).Should().NotBeNull();
    }

    [Fact]
    public async Task Complete_marks_the_session_non_retryable_when_a_fabric_node_cannot_be_recorded_at_all()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CommissionNodeId = "0x1A2B3C";
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore
        {
            ReclaimFault = new InvalidOperationException("the row carries a different node"),
        };
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var logger = new ListLogger<DeviceOnboardingService>();
        var service = Service(manager, store, logger: logger);

        a.DuringComplete = () => session.Fail(OnboardingFailureKind.Retryable, "raced verdict", DateTimeOffset.UtcNow);

        var act = async () => await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        var result = await act.Should().NotThrowAsync("an unrecordable node is an operator problem, not a 500");
        store.ReclaimCount.Should().Be(1);
        result.Which.Session!.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Terminal,
            "Retryable would send the client straight back into the commissioner against paired hardware");
        result.Which.Session.FailureReason.Should().Contain("do not retry");
        logger.Records.Should().Contain(r => r.Level == LogLevel.Error && r.Message.Contains("0x1A2B3C"),
            "a paired node with no session tracking it is exactly what an operator has to be told about");
        logger.Entries.Should().NotContain(e => e.Contains(SecretPasscode));
    }

    [Theory]
    [InlineData(OnboardingFailureKind.Retryable)]
    [InlineData(OnboardingFailureKind.Terminal)]
    public async Task Complete_records_the_commissioned_node_when_a_racer_failed_the_session_mid_commission(OnboardingFailureKind racedKind)
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CommissionNodeId = "0x1A2B3C";
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var logger = new ListLogger<DeviceOnboardingService>();
        var service = Service(manager, store, logger: logger);

        a.DuringComplete = () => session.Fail(racedKind, "raced verdict", DateTimeOffset.UtcNow);

        var act = async () => await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        var result = await act.Should().NotThrowAsync();
        session.NodeId.Should().Be("0x1A2B3C",
            "the node IS paired — dropping its id orphans hardware that no correlation pass can ever find again");
        session.Status.Should().Be(OnboardingSessionStatus.Commissioning,
            "the fabric outranks the raced verdict: the session must wait for device-sync, not sit terminal");
        session.FailureKind.Should().Be(OnboardingFailureKind.None);
        session.CompletedAtUtc.Should().BeNull();

        var correlatable = await store.FindCommissionedForDeviceAsync(idA, "0x1A2B3C");
        correlatable.Should().NotBeNull("an unrecorded node is invisible to the correlation lookup");

        result.Which.Access.Should().Be(CompleteOnboardingAccess.Ok);
        result.Which.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning,
            "answering Failed(Retryable) makes the mobile client re-run the commissioner against already-paired hardware");
        result.Which.Session.NodeId.Should().Be("0x1A2B3C");
        logger.Records.Should().Contain(r => r.Level == LogLevel.Warning && r.Message.Contains("0x1A2B3C"),
            "a raced commission is worth a line, but a race the reclaim healed is not operator work");
        logger.Records.Should().NotContain(r => r.Level == LogLevel.Error,
            "Error is reserved for the give-up, where a paired node really is left with no session");
        logger.Entries.Should().NotContain(e => e.Contains(SecretPasscode));
    }

    [Fact]
    public async Task Complete_reattempt_that_loses_the_reopen_race_on_an_already_reopened_row_is_an_idempotent_no_op()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore
        {
            ReopenForRetryFault = new InvalidOperationException("the session was already reopened by a concurrent attempt"),
        };
        var session = store.Seed(owner, "matter", idA, SessionPhase.FailedRetryable);
        var service = Service(manager, store);

        var act = async () => await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        var result = await act.Should().NotThrowAsync();
        result.Which.Access.Should().Be(CompleteOnboardingAccess.Ok);
        result.Which.Session.Should().NotBeNull();
        result.Which.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning,
            "the winning re-attempt already drove the session into commissioning");
        a.CompleteCount.Should().Be(0, "the loser must not drive the provider a second time");
    }

    [Fact]
    public async Task Complete_reattempt_that_loses_the_reopen_race_on_the_version_token_is_an_idempotent_no_op()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore
        {
            ReopenForRetryFault = new DbUpdateConcurrencyException("another replica reopened the session first"),
        };
        var session = store.Seed(owner, "matter", idA, SessionPhase.FailedRetryable);
        var service = Service(manager, store);

        var act = async () => await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)), Complete(session.Id));

        var result = await act.Should().NotThrowAsync();
        result.Which.Access.Should().Be(CompleteOnboardingAccess.Ok);
        result.Which.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning);
        a.CompleteCount.Should().Be(0, "the loser must not drive the provider a second time");
    }

    [Fact]
    public async Task Store_read_reflects_the_persisted_row_not_a_dirty_uncommitted_tracked_entity()
    {
        var owner = Guid.NewGuid();
        var clock = new MutableClock { UtcNow = new DateTimeOffset(2026, 7, 16, 12, 0, 0, TimeSpan.Zero) };
        await using var db = NewDb(Guid.NewGuid().ToString());
        var store = NewStore(db, clock);
        var created = await store.CreateAsync(owner, "matter", Guid.NewGuid(), CancellationToken.None);

        var tracked = await db.OnboardingSessions.FirstAsync(s => s.Id == created.Id, CancellationToken.None);
        tracked.BeginCommissioning(clock.UtcNow);
        db.Entry(tracked).State.Should().Be(EntityState.Modified, "sanity: the tracked entity is dirty and unsaved");

        var owned = await store.GetAsync(created.Id, owner, CancellationToken.None);
        var system = await store.GetForSystemAsync(created.Id, CancellationToken.None);

        owned!.Status.Should().Be(OnboardingSessionStatus.Pending,
            "GetAsync must reflect the PERSISTED row, never a dirty uncommitted in-memory tracked entity");
        system!.Status.Should().Be(OnboardingSessionStatus.Pending,
            "GetForSystemAsync must also be an AsNoTracking read of the persisted row");
    }

    [Fact]
    public async Task GetSession_touches_a_pending_session_to_re_anchor_the_idle_ttl()
    {
        var owner = Guid.NewGuid();
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", Guid.NewGuid(), SessionPhase.Pending);
        var service = Service(Substitute.For<IPluginInstanceManager>(), store);

        await service.GetSessionAsync(session.Id, new OnboardingCaller(owner, new HashSet<Guid>()));

        store.TouchCount.Should().Be(1, "an owner poll of a pending session is activity that pushes out the idle TTL");
        store.LastTouchedId.Should().Be(session.Id);
    }

    [Fact]
    public async Task GetSession_does_not_touch_a_terminal_session()
    {
        var owner = Guid.NewGuid();
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", Guid.NewGuid(), SessionPhase.Succeeded);
        var service = Service(Substitute.For<IPluginInstanceManager>(), store);

        await service.GetSessionAsync(session.Id, new OnboardingCaller(owner, new HashSet<Guid>()));

        store.TouchCount.Should().Be(0, "a terminal session has no idle TTL to advance");
    }

    [Fact]
    public async Task No_emitted_log_contains_the_passcode_even_when_the_provider_throws()
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CompleteFault = new InvalidOperationException("commissioning adapter exploded");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var logs = new ListLogger<DeviceOnboardingService>();
        var service = Service(manager, store, logger: logs);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)),
            new CompleteDeviceOnboardingRequest(
                session.Id,
                new DeviceOnboardingNetworkLocationDto("10.0.0.9", 5540),
                SecretPasscode,
                new DeviceOnboardingDeviceDescriptorDto(1, 2, 3)));

        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning);
        logs.Entries.Should().NotBeEmpty("the service should log the fault");
        logs.Entries.Should().NotBeEmpty().And.OnlyContain(e => !e.Contains(SecretPasscode), "the passcode must never be logged");
    }

    public static TheoryData<string> NothingRanCodes => new()
    {
        "gone", "not-host", "host_fenced", "not-admitted", "build_mismatch", "forward_not_taken", "forward_too_large",
    };

    [Theory]
    [MemberData(nameof(NothingRanCodes))]
    public async Task A_commission_the_host_never_ran_fails_the_session_as_retryable_with_the_reason_and_is_not_left_commissioning(string code)
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CompleteFault = new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginCallException(code, "nothing ran");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)),
            new CompleteDeviceOnboardingRequest(
                session.Id,
                new DeviceOnboardingNetworkLocationDto("10.0.0.9", 5540),
                SecretPasscode,
                new DeviceOnboardingDeviceDescriptorDto(1, 2, 3)));

        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Failed);
        result.Session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Retryable);
        result.Session.FailureReason.Should().Contain(code);
    }

    [Theory]
    [InlineData("forward_failed")]
    [InlineData("plugin_failed")]
    public async Task A_commission_whose_forward_failed_may_have_run_and_stays_commissioning(string code)
    {
        var owner = Guid.NewGuid();
        var (a, idA) = OnboardingProvider("matter", "Matter");
        a.CompleteFault = new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginCallException(code, "may have run");
        var manager = ManagerWith((a, idA));
        var store = new FakeSessionStore();
        var session = store.Seed(owner, "matter", idA, SessionPhase.Pending);
        var service = Service(manager, store);

        var result = await service.CompleteAsync(new OnboardingCaller(owner, Set(idA)),
            new CompleteDeviceOnboardingRequest(
                session.Id,
                new DeviceOnboardingNetworkLocationDto("10.0.0.9", 5540),
                SecretPasscode,
                new DeviceOnboardingDeviceDescriptorDto(1, 2, 3)));

        result.Session!.Status.Should().Be(DeviceOnboardingSessionState.Commissioning);
    }

    [Fact]
    public void Complete_request_ToString_redacts_the_passcode()
    {
        var request = new CompleteDeviceOnboardingRequest(
            "session-id",
            new DeviceOnboardingNetworkLocationDto("10.0.0.9", 5540),
            SecretPasscode,
            new DeviceOnboardingDeviceDescriptorDto(1, 2, 3));

        request.ToString().Should().NotContain(SecretPasscode);
        request.ToString().Should().Contain("REDACTED");
    }

    private static OnboardingCaller Caller(params Guid[] authorized) =>
        new(Guid.NewGuid(), new HashSet<Guid>(authorized));

    private static HashSet<Guid> Set(params Guid[] ids) => new(ids);

    private static CompleteDeviceOnboardingRequest Complete(string sessionId) =>
        new(sessionId,
            new DeviceOnboardingNetworkLocationDto("192.168.1.10", 5540),
            SecretPasscode,
            new DeviceOnboardingDeviceDescriptorDto(1, 2, 3));

    private static (FakeOnboardingProvider Provider, Guid InstanceId) OnboardingProvider(string kind, string displayName)
        => (new FakeOnboardingProvider(kind, displayName), Guid.NewGuid());

    private static CompleteDeviceOnboardingRequest RequestFor(CompleteRejection rejection, string sessionId) => rejection switch
    {
        CompleteRejection.PublicAddress => new CompleteDeviceOnboardingRequest(
            sessionId, new DeviceOnboardingNetworkLocationDto("8.8.8.8", 5540), SecretPasscode, new DeviceOnboardingDeviceDescriptorDto(1, 2, 3)),
        CompleteRejection.LinkScopedAddress => new CompleteDeviceOnboardingRequest(
            sessionId, new DeviceOnboardingNetworkLocationDto("fe80::1", 5540), SecretPasscode, new DeviceOnboardingDeviceDescriptorDto(1, 2, 3)),
        CompleteRejection.NullDescriptor => new CompleteDeviceOnboardingRequest(
            sessionId, new DeviceOnboardingNetworkLocationDto("192.168.1.10", 5540), SecretPasscode, DeviceDescriptor: null!),
        _ => Complete(sessionId),
    };

    private sealed class MutableClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; }
    }

    private static ReeveDbContext NewDb(string name) =>
        new(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(name)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private static OnboardingSessionStore NewStore(ReeveDbContext db, MutableClock clock) =>
        new(db, clock, Options.Create(new OnboardingSessionOptions()));

    private static IPluginInstanceManager ManagerWith(params (FakeOnboardingProvider Provider, Guid InstanceId)[] providers)
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetOnboardingProviders().Returns(providers.Select(p => (IDeviceOnboardingProvider)p.Provider).ToArray());
        foreach (var (provider, id) in providers)
        {
            manager.GetPlugin(id).Returns(provider);
        }
        return manager;
    }

    private static DeviceOnboardingService Service(
        IPluginInstanceManager manager,
        IOnboardingSessionStore store,
        TimeSpan? contextTimeout = null,
        TimeSpan? commissionTimeout = null,
        ILogger<DeviceOnboardingService>? logger = null,
        TimeProvider? time = null)
    {
        var options = Options.Create(new DeviceOnboardingServiceOptions
        {
            ProviderContextTimeout = contextTimeout ?? TimeSpan.FromSeconds(5),
            ProviderCommissionTimeout = commissionTimeout ?? TimeSpan.FromSeconds(5),
        });
        return new DeviceOnboardingService(
            manager, store, new NoOpCorrelation(), options, logger ?? new ListLogger<DeviceOnboardingService>(), time ?? TimeProvider.System);
    }

    private sealed class NoOpCorrelation : IOnboardingCorrelationService
    {
        public Task CorrelateDeviceAsync(Guid pluginInstanceId, string deviceExternalId, string deviceRef, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task CorrelateCommissionedNodeAsync(Guid pluginInstanceId, string nodeId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class PlainPlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeOnboardingProvider(string kind, string displayName) : IReevePlugin, IDeviceOnboardingProvider
    {
        public string OnboardingKind { get; } = kind;
        public string DisplayName { get; } = displayName;

        public Exception? ContextFault { get; set; }
        public bool HangContext { get; set; }
        public ThreadOperationalDataset? ContextThread { get; set; }
        public Exception? CompleteFault { get; set; }
        public bool HangComplete { get; set; }

        public Action? DuringComplete { get; set; }
        public CommissionStatus CommissionStatus { get; set; } = CommissionStatus.Commissioned;
        public string CommissionNodeId { get; set; } = "node-default";

        public bool ContextRequested { get; private set; }
        public int ContextCount { get; private set; }
        public int CompleteCount { get; private set; }
        public OnboardingResult? LastResult { get; private set; }

        public OnboardingContext? LastContext { get; private set; }

        public Action? DuringContextFetch { get; set; }

        public async Task<OnboardingContext> GetContextAsync(CancellationToken ct)
        {
            ContextRequested = true;
            ContextCount++;
            DuringContextFetch?.Invoke();
            if (ContextFault != null) throw ContextFault;
            if (HangContext) await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return new OnboardingContext { Thread = ContextThread };
        }

        public async Task<CommissionResult> CompleteOnboardingAsync(OnboardingResult result, OnboardingContext context, CancellationToken ct)
        {
            CompleteCount++;
            LastResult = result;
            LastContext = context;
            DuringComplete?.Invoke();
            if (CompleteFault != null) throw CompleteFault;
            if (HangComplete) await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return new CommissionResult(CommissionNodeId, "fabric-1", CommissionStatus);
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private enum SessionPhase { Pending, Commissioning, Succeeded, FailedRetryable, FailedTerminal }

    private sealed class FakeSessionStore : IOnboardingSessionStore
    {
        private readonly ConcurrentDictionary<string, OnboardingSession> _sessions = new();

        public int CreateCount { get; private set; }
        public int SucceedCount { get; private set; }
        public int ReopenCount { get; private set; }
        public int CancelCount { get; private set; }
        public int ReclaimCount { get; private set; }

        public Exception? ReclaimFault { get; set; }
        public int TouchCount { get; private set; }
        public string? LastTouchedId { get; private set; }

        public Exception? BeginCommissioningFault { get; set; }

        public Exception? ReopenForRetryFault { get; set; }

        public Action<OnboardingSession>? BeforeFailAttempt { get; set; }

        public IReadOnlyCollection<OnboardingSession> Sessions => _sessions.Values.ToList();

        public OnboardingSession Seed(Guid principalId, string kind, Guid instanceId, SessionPhase phase)
        {
            var now = DateTimeOffset.UtcNow;
            var session = OnboardingSession.Create(NewId(), principalId, kind, instanceId, now);
            switch (phase)
            {
                case SessionPhase.Commissioning:
                    session.BeginCommissioning(now);
                    break;
                case SessionPhase.Succeeded:
                    session.BeginCommissioning(now);
                    session.RecordCommissionedNode("seeded-node", now);
                    session.Succeed("device-1", now);
                    break;
                case SessionPhase.FailedRetryable:
                    session.Fail(OnboardingFailureKind.Retryable, "seeded retryable", now);
                    break;
                case SessionPhase.FailedTerminal:
                    session.Fail(OnboardingFailureKind.Terminal, "seeded terminal", now);
                    break;
                case SessionPhase.Pending:
                default:
                    break;
            }

            _sessions[session.Id] = session;
            return session;
        }

        public Task<OnboardingSession> CreateAsync(Guid principalId, string kind, Guid pluginInstanceId, CancellationToken cancellationToken = default)
        {
            CreateCount++;
            var session = OnboardingSession.Create(NewId(), principalId, kind, pluginInstanceId, DateTimeOffset.UtcNow);
            _sessions[session.Id] = session;
            return Task.FromResult(session);
        }

        public Task<OnboardingSession?> GetAsync(string sessionId, Guid principalId, CancellationToken cancellationToken = default)
        {
            _sessions.TryGetValue(sessionId, out var s);
            return Task.FromResult(s is not null && s.PrincipalId == principalId ? s : null);
        }

        public Task<OnboardingSession?> GetForSystemAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            _sessions.TryGetValue(sessionId, out var s);
            return Task.FromResult(s);
        }

        public Task BeginCommissioningAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            if (BeginCommissioningFault is not null)
            {
                return Task.FromException(BeginCommissioningFault);
            }

            Require(sessionId).BeginCommissioning(DateTimeOffset.UtcNow);
            return Task.CompletedTask;
        }

        public Task ReopenForRetryAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            if (ReopenForRetryFault is not null)
            {
                var winner = Require(sessionId);
                if (winner.Status == OnboardingSessionStatus.Failed)
                {
                    winner.ReopenForRetry(DateTimeOffset.UtcNow);
                    winner.BeginCommissioning(DateTimeOffset.UtcNow);
                }

                return Task.FromException(ReopenForRetryFault);
            }

            ReopenCount++;
            Require(sessionId).ReopenForRetry(DateTimeOffset.UtcNow);
            return Task.CompletedTask;
        }

        public Task TouchAsync(string sessionId, Guid principalId, CancellationToken cancellationToken = default)
        {
            _sessions.TryGetValue(sessionId, out var s);
            if (s is null || s.PrincipalId != principalId)
            {
                return Task.CompletedTask;
            }

            TouchCount++;
            LastTouchedId = sessionId;
            s.Touch(DateTimeOffset.UtcNow);
            return Task.CompletedTask;
        }

        public Task CancelAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            CancelCount++;
            Require(sessionId).Cancel(DateTimeOffset.UtcNow);
            return Task.CompletedTask;
        }

        public Task RecordCommissionedNodeAsync(string sessionId, string nodeId, CancellationToken cancellationToken = default)
        {
            Require(sessionId).RecordCommissionedNode(nodeId, DateTimeOffset.UtcNow);
            return Task.CompletedTask;
        }

        public Task ReclaimForCommissionedNodeAsync(string sessionId, string nodeId, CancellationToken cancellationToken = default)
        {
            ReclaimCount++;
            if (ReclaimFault is not null)
            {
                return Task.FromException(ReclaimFault);
            }

            Require(sessionId).ReclaimForCommissionedNode(nodeId, DateTimeOffset.UtcNow);
            return Task.CompletedTask;
        }

        public Task EscalateRetryableFailureToTerminalAsync(string sessionId, string reason, CancellationToken cancellationToken = default)
        {
            Require(sessionId).EscalateRetryableFailureToTerminal(reason, DateTimeOffset.UtcNow);
            return Task.CompletedTask;
        }

        public Task SucceedAsync(string sessionId, string deviceRef, CancellationToken cancellationToken = default)
        {
            SucceedCount++;
            Require(sessionId).Succeed(deviceRef, DateTimeOffset.UtcNow);
            return Task.CompletedTask;
        }

        public Task<OnboardingSession?> FindCommissionedForDeviceAsync(
            Guid pluginInstanceId, string deviceExternalId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(deviceExternalId))
            {
                return Task.FromResult<OnboardingSession?>(null);
            }

            var externalId = deviceExternalId.Trim();
            var match = _sessions.Values
                .Where(s => s.Status == OnboardingSessionStatus.Commissioning
                            && s.PluginInstanceId == pluginInstanceId
                            && s.NodeId is not null
                            && NodeIdBoundary.Matches(externalId, s.NodeId!))
                .OrderByDescending(s => s.NodeCommissionedAtUtc)
                .FirstOrDefault();

            return Task.FromResult<OnboardingSession?>(match);
        }

        public Task FailAsync(string sessionId, OnboardingFailureKind kind, string reason, CancellationToken cancellationToken = default)
        {
            var session = Require(sessionId);
            RunBeforeFailAttempt(session);
            session.Fail(kind, reason, DateTimeOffset.UtcNow);
            return Task.CompletedTask;
        }

        public Task<bool> FailIfPendingAsync(string sessionId, OnboardingFailureKind kind, string reason, CancellationToken cancellationToken = default)
        {
            var session = Require(sessionId);
            RunBeforeFailAttempt(session);
            if (session.Status != OnboardingSessionStatus.Pending)
            {
                return Task.FromResult(false);
            }

            session.Fail(kind, reason, DateTimeOffset.UtcNow);
            return Task.FromResult(true);
        }

        public Task<int> ExpireIdlePendingAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> TimeOutStuckCommissioningAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> TimeOutUncorrelatedCommissioningAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> PurgeTerminalAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

        private void RunBeforeFailAttempt(OnboardingSession session)
        {
            var hook = BeforeFailAttempt;
            BeforeFailAttempt = null;
            hook?.Invoke(session);
        }

        private OnboardingSession Require(string sessionId) =>
            _sessions.TryGetValue(sessionId, out var s) ? s : throw new InvalidOperationException($"session {sessionId} not found");

        private static string NewId() => Guid.NewGuid().ToString("N");
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Entries { get; } = new();

        public List<(LogLevel Level, string Message)> Records { get; } = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var line = formatter(state, exception);
            if (exception != null) line += " | " + exception;
            Entries.Add(line);
            Records.Add((logLevel, line));
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}
