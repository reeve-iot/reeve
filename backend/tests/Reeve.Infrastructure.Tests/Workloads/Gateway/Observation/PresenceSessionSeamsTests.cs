using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Tests.Plugins.Workloads;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Core;
using Reeve.Workloads.Core.HealthGate;
using Reeve.Workloads.Domain;
using Xunit;
using Reeve.Tests.Shared;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class PresenceSessionSeamsTests
{
    private static readonly Guid Instance = Guid.Parse("0f2b1a9c-3d4e-4f50-8a6b-7c8d9e0f1a2b");
    private static readonly DateTimeOffset Applied = new(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly WorkloadProtocol OneToOne = new() { Version = "1", MinSupported = "1" };

    [Fact]
    public void The_right_thing_answering_is_a_clean_candidate()
    {
        var candidate = RolloutCertification.Certify(Session(), Expected(), Applied.AddSeconds(10));

        candidate.IdentityFailure.Should().BeNull();
        candidate.Stale.Should().BeFalse();
        candidate.ObservedSinceUtc.Should().Be(Applied.AddSeconds(5));
    }

    [Fact]
    public void A_spec_hash_that_is_not_the_applied_one_is_fatal_and_reported_first()
    {
        var candidate = RolloutCertification.Certify(
            Session(specHash: "spec-a", appVersion: "1.0.0", apiSchema: "1", protocol: ("9", "9")),
            Expected(apiSchema: "2"),
            Applied.AddSeconds(10));

        candidate.IdentityFailure.Should().Be(SessionIdentityFailures.SpecHashMismatch);
        candidate.Detail.Should().Contain("spec-a").And.Contain("spec-b");
    }

    [Fact]
    public void A_session_on_the_outgoing_spec_is_the_old_workload_answering_and_no_other_check_applies()
    {
        var candidate = RolloutCertification.Certify(
            Session(specHash: "spec-a", appVersion: "1.0.0", apiSchema: "1", protocol: ("9", "9")),
            Expected(apiSchema: "2", outgoing: "spec-a"),
            Applied.AddSeconds(10));

        candidate.IsOutgoing.Should().BeTrue();
        candidate.IdentityFailure.Should().BeNull();
        candidate.ObservedSinceUtc.Should().Be(Applied.AddSeconds(5));
    }

    [Fact]
    public void The_applied_spec_wins_over_an_outgoing_one_that_names_the_same_hash()
    {
        var candidate = RolloutCertification.Certify(Session(), Expected(outgoing: "spec-b"), Applied.AddSeconds(10));

        candidate.IsOutgoing.Should().BeFalse();
        candidate.IdentityFailure.Should().BeNull();
    }

    [Fact]
    public void A_spec_hash_that_is_neither_the_applied_nor_the_outgoing_one_is_still_fatal()
    {
        var candidate = RolloutCertification.Certify(
            Session(specHash: "spec-c"), Expected(outgoing: "spec-a"), Applied.AddSeconds(10));

        candidate.IsOutgoing.Should().BeFalse();
        candidate.IdentityFailure.Should().Be(SessionIdentityFailures.SpecHashMismatch);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void No_outgoing_spec_leaves_a_mismatch_fatal(string? outgoing)
    {
        var candidate = RolloutCertification.Certify(
            Session(specHash: ""), Expected(outgoing: outgoing), Applied.AddSeconds(10));

        candidate.IsOutgoing.Should().BeFalse();
        candidate.IdentityFailure.Should().Be(SessionIdentityFailures.SpecHashMismatch);
    }

    [Fact]
    public void A_spec_hash_that_differs_only_in_case_is_not_the_applied_one()
    {
        RolloutCertification.Certify(Session(specHash: "SPEC-B"), Expected(), Applied.AddSeconds(10))
            .IdentityFailure.Should().Be(SessionIdentityFailures.SpecHashMismatch);
    }

    [Fact]
    public void A_wrong_app_version_is_fatal_when_the_plan_named_one_and_outranks_the_pair_and_protocol()
    {
        var candidate = RolloutCertification.Certify(
            Session(appVersion: "1.9.9", apiSchema: "1", protocol: ("9", "9")), Expected(apiSchema: "2"),
            Applied.AddSeconds(10));

        candidate.IdentityFailure.Should().Be(SessionIdentityFailures.AppVersionMismatch);
    }

    [Fact]
    public void No_ToVersion_gates_nothing_on_the_app_version()
    {
        var candidate = RolloutCertification.Certify(
            Session(appVersion: "anything"), Expected(toVersion: null), Applied.AddSeconds(10));

        candidate.IdentityFailure.Should().BeNull();
    }

    [Fact]
    public void A_mixed_pair_is_fatal_says_so_and_outranks_the_protocol()
    {
        var candidate = RolloutCertification.Certify(
            Session(apiSchema: "1", protocol: ("9", "9")), Expected(apiSchema: "2"), Applied.AddSeconds(10));

        candidate.IdentityFailure.Should().Be(SessionIdentityFailures.ApiSchemaMismatch);
        candidate.Detail.Should().Contain("mixed pair");
    }

    [Fact]
    public void A_session_that_reports_no_pair_contract_fails_a_declared_one()
    {
        RolloutCertification.Certify(Session(apiSchema: null), Expected(apiSchema: "2"), Applied.AddSeconds(10))
            .IdentityFailure.Should().Be(SessionIdentityFailures.ApiSchemaMismatch);
    }

    [Theory]
    [InlineData("3", "3", "1", "1", "1", "1")]
    [InlineData("1", "1", "3", "3", "1", "1")]
    [InlineData("1", "1", "1", "1", "3", "3")]
    [InlineData("1", "1", "", "", "1", "1")]
    [InlineData("1", "1", "1", "1", "x", "1")]
    public void A_protocol_that_does_not_overlap_both_modules_is_fatal(
        string sessionVersion, string sessionMin, string currentVersion, string currentMin,
        string candidateVersion, string candidateMin)
    {
        var candidate = RolloutCertification.Certify(
            Session(protocol: (sessionVersion, sessionMin)),
            Expected() with
            {
                CurrentProtocol = new() { Version = currentVersion, MinSupported = currentMin },
                CandidateProtocol = new() { Version = candidateVersion, MinSupported = candidateMin },
            },
            Applied.AddSeconds(10));

        candidate.IdentityFailure.Should().Be(SessionIdentityFailures.ProtocolIncompatible);
    }

    [Fact]
    public void A_protocol_that_overlaps_both_modules_passes()
    {
        RolloutCertification.Certify(
                Session(protocol: ("3", "2")),
                Expected() with
                {
                    CurrentProtocol = new() { Version = "2", MinSupported = "1" },
                    CandidateProtocol = new() { Version = "3", MinSupported = "2" },
                },
                Applied.AddSeconds(10))
            .IdentityFailure.Should().BeNull();
    }

    [Fact]
    public void A_quiet_session_is_stale_rather_than_failed()
    {
        var candidate = RolloutCertification.Certify(Session(), Expected(), Applied.AddSeconds(5).AddSeconds(91));

        candidate.Stale.Should().BeTrue();
        candidate.IdentityFailure.Should().BeNull();
    }

    [Fact]
    public void A_failed_candidate_still_reports_its_staleness()
    {
        RolloutCertification.Certify(Session(specHash: "spec-a"), Expected(), Applied.AddSeconds(5).AddSeconds(91))
            .Stale.Should().BeTrue();
    }

    [Fact]
    public void Staleness_follows_the_sessions_own_cadence()
    {
        var at = Applied.AddSeconds(5).AddSeconds(120);

        RolloutCertification.Certify(Session(heartbeatSeconds: 30), Expected(), at).Stale.Should().BeTrue();
        RolloutCertification.Certify(Session(heartbeatSeconds: 60), Expected(), at).Stale.Should().BeFalse();
    }

    [Fact]
    public void The_pair_contract_is_the_candidates_and_each_protocol_is_its_own_sides()
    {
        var expected = SessionIdentityExpectation.From(Request(
            current: """{"reeve":{"protocol":{"version":"1","minSupported":"1"},"apiSchema":"2"}}""",
            candidate: """{"reeve":{"protocol":{"version":"3","minSupported":"2"},"apiSchema":"3"}}"""));

        expected.ExpectedApiSchema.Should().Be("3");
        expected.CurrentProtocol.Should().Be(new WorkloadProtocol { Version = "1", MinSupported = "1" });
        expected.CandidateProtocol.Should().Be(new WorkloadProtocol { Version = "3", MinSupported = "2" });
        expected.ExpectedSpecHash.Should().Be("spec-b");
        expected.ToVersion.Should().Be("2.0.0");
    }

    [Fact]
    public void A_candidate_without_a_pair_contract_gates_nothing_even_when_the_current_side_declares_one()
    {
        SessionIdentityExpectation.From(Request(
                current: """{"reeve":{"protocol":{"version":"1","minSupported":"1"},"apiSchema":"2"}}""",
                candidate: """{"reeve":{"protocol":{"version":"1","minSupported":"1"}}}"""))
            .ExpectedApiSchema.Should().BeNull();
    }

    [Theory]
    [InlineData("""{"reeve":{"protocol":"1"}}""")]
    [InlineData("""{"reeve":{}}""")]
    [InlineData("""{}""")]
    [InlineData("""{"reeve":{"protocol":{"version":1,"minSupported":1}}}""")]
    public void An_unreadable_protocol_reads_as_unset_and_no_session_passes_it(string candidate)
    {
        var expected = SessionIdentityExpectation.From(Request(
            current: """{"reeve":{"protocol":{"version":"1","minSupported":"1"}}}""", candidate: candidate));

        RolloutCertification.Certify(Session(), expected, Applied.AddSeconds(10))
            .IdentityFailure.Should().Be(SessionIdentityFailures.ProtocolIncompatible);
    }

    [Fact]
    public async Task Liveness_is_true_only_for_a_definite_read_of_a_session()
    {
        (await new PresenceExternalLiveness(Reader(Present())).IsLiveAsync(Instance)).Should().BeTrue();
        (await new PresenceExternalLiveness(Reader(new WorkloadPresenceStoreFake())).IsLiveAsync(Instance))
            .Should().BeFalse();
    }

    [Fact]
    public async Task A_single_replica_reconnect_replaces_presence_left_by_the_previous_process_before_returning()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1",
        }).Build();
        var store = new WorkloadPresenceStoreFake();
        store.SeedWithAppVersion(Instance, "old-process-spec", "0.9.0", "previous-process");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        services.RemoveAll<StackExchange.Redis.IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<StackExchange.Redis.IConnectionMultiplexer>());
        services.RemoveAll<IWorkloadPresenceStore>();
        services.AddSingleton<IWorkloadPresenceStore>(store);
        services.RemoveAll<Reeve.Infrastructure.Cluster.IReplicaIdentity>();
        var replica = Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>();
        replica.ReplicaId.Returns("replica-test");
        services.AddSingleton(replica);
        services.RemoveAll<IWorkloadClusterBus>();
        services.AddSingleton<IWorkloadClusterBus>(new FakeClusterBus());
        services.RemoveAll<Reeve.Workloads.Abstractions.IWorkloadClock>();
        var clock = Substitute.For<Reeve.Workloads.Abstractions.IWorkloadClock>();
        clock.UtcNow.Returns(Applied);
        services.AddSingleton(clock);
        services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService))
            .Should().Contain(descriptor => descriptor.ImplementationType == typeof(WorkloadSessionClusterListener));
        services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService))
            .Should().Contain(descriptor => descriptor.ImplementationType == typeof(WorkloadSessionReconcileService));

        await using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IWorkloadSessionRegistry>();
        provider.GetRequiredService<IWorkloadSessionTerminator>().Should().BeSameAs(registry);
        provider.GetRequiredService<IWorkloadLocalSessionEvacuator>().Should().BeSameAs(registry);
        provider.GetRequiredService<IWorkloadCommandResponseHandler>().Should().BeSameAs(registry);
        await registry.RegisterAsync(new CompositionHandle(Instance, Guid.NewGuid()));

        var liveness = provider.GetRequiredService<IWorkloadExternalLiveness>();
        (await liveness.IsLiveAsync(Instance)).Should().BeTrue();
        var versionReader = provider.GetRequiredService<Reeve.Workloads.Core.Update.IObservedWorkloadVersionReader>();
        (await versionReader.GetObservedAppVersionAsync(Instance)).Should().Be("2.4.0");
        var health = provider.GetRequiredService<IWorkloadHealthContributor>();
        var healthContribution = await health.ObserveAsync(AdapterSession());
        healthContribution.Presence.Kind.Should().Be(WorkloadPresenceSignalKind.PresentMatching);
        healthContribution.RunningVersion.Should().Be("2.4.0");
        var certifier = provider.GetRequiredService<Reeve.Workloads.Core.HealthGate.IRolloutCertifier>();
        (await certifier.CertifyAsync(new Reeve.Workloads.Core.HealthGate.RolloutCertificationRequest
        {
            InstanceId = Instance,
            ExpectedSpecHash = "spec-b",
            ToVersion = "2.0.0",
            CurrentExtensions = Extensions("""{"reeve":{"protocol":{"version":"1","minSupported":"1"}}}"""),
            CandidateExtensions = Extensions("""{"reeve":{"protocol":{"version":"1","minSupported":"1"}}}"""),
        }, Applied.AddSeconds(10))).Should().NotBe(Reeve.Workloads.Core.HealthGate.RolloutEvidence.NoCandidate);
    }

    [Fact]
    public async Task An_unreadable_store_is_not_a_live_session_and_does_not_throw()
    {
        (await new PresenceExternalLiveness(Reader(Faulted())).IsLiveAsync(Instance)).Should().BeFalse();
    }

    [Fact]
    public async Task The_observed_version_is_the_reported_one_or_null()
    {
        (await new PresenceObservedVersionReader(Reader(Present(appVersion: "2.4.0"))).GetObservedAppVersionAsync(Instance))
            .Should().Be("2.4.0");
        (await new PresenceObservedVersionReader(Reader(new WorkloadPresenceStoreFake())).GetObservedAppVersionAsync(Instance))
            .Should().BeNull();
    }

    [Theory]
    [InlineData("spec-a", true)]
    [InlineData("spec-x", false)]
    [InlineData(null, false)]
    public async Task Rollout_certifier_marks_only_the_matching_outgoing_hash(string? outgoingHash, bool expectedOutgoing)
    {
        var certifier = new PresenceRolloutCertifier(
            new WorkloadPresenceReader(Present(specHash: "spec-a"), NullLogger<WorkloadPresenceReader>.Instance));
        var result = await ((IRolloutCertifier)certifier).CertifyAsync(new RolloutCertificationRequest
        {
            InstanceId = Instance,
            ExpectedSpecHash = "spec-b",
            OutgoingSpecHash = outgoingHash,
            CurrentExtensions = Extensions("""{"reeve":{"protocol":{"version":"1","minSupported":"1"}}}"""),
            CandidateExtensions = Extensions("""{"reeve":{"protocol":{"version":"1","minSupported":"1"}}}"""),
        }, Applied.AddSeconds(10));

        result.Evidence.Should().Be(RolloutEvidence.Kind.Candidate);
        result.Candidate!.IsOutgoing.Should().Be(expectedOutgoing);
        result.Candidate.IdentityFailure.Should().Be(expectedOutgoing ? null : SessionIdentityFailures.SpecHashMismatch);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_reported_version_reads_as_unknown(string reported)
    {
        (await new PresenceObservedVersionReader(Reader(Present(appVersion: reported))).GetObservedAppVersionAsync(Instance))
            .Should().BeNull();
    }

    [Fact]
    public async Task An_unreadable_store_reads_as_an_unknown_version()
    {
        (await new PresenceObservedVersionReader(Reader(Faulted())).GetObservedAppVersionAsync(Instance))
            .Should().BeNull();
    }

    [Fact]
    public async Task Health_under_a_library_owned_mode_contributes_nothing()
    {
        var contribution = await new PresenceHealthContributor(Reader(Faulted())).ObserveAsync(
            new WorkloadHealthObservation { InstanceId = Instance, HealthMode = WorkloadHealthMode.Http });

        contribution.Should().Be(WorkloadHealthContribution.None);
    }

    [Fact]
    public async Task Health_under_a_mode_it_does_not_observe_falls_back_to_provider_readiness()
    {
        var contribution = await new PresenceHealthContributor(Reader(Faulted())).ObserveAsync(
            new WorkloadHealthObservation { InstanceId = Instance, HealthMode = new WorkloadHealthMode("scan") });

        contribution.Presence.Kind.Should().Be(WorkloadPresenceSignalKind.PresentMatching);
    }

    [Theory]
    [InlineData("spec-b", WorkloadPresenceSignalKind.PresentMatching)]
    [InlineData("spec-a", WorkloadPresenceSignalKind.PresentMismatched)]
    public async Task Health_compares_the_live_session_with_the_desired_spec(
        string sessionSpec, WorkloadPresenceSignalKind expected)
    {
        var contribution = await Contributor(Present(specHash: sessionSpec)).ObserveAsync(AdapterSession());

        contribution.Presence.Kind.Should().Be(expected);
    }

    [Fact]
    public async Task Health_reports_absent_when_no_session_is_there()
    {
        var contribution = await Contributor(new WorkloadPresenceStoreFake()).ObserveAsync(AdapterSession());

        contribution.Presence.Kind.Should().Be(WorkloadPresenceSignalKind.Absent);
        contribution.RunningVersion.Should().BeNull();
        contribution.RunningVersionIsOlder.Should().BeFalse();
    }

    [Fact]
    public async Task Health_reports_unknown_on_a_fault_and_never_absent()
    {
        var contribution = await Contributor(Faulted()).ObserveAsync(AdapterSession());

        contribution.Presence.Kind.Should().Be(WorkloadPresenceSignalKind.Unknown);
    }

    [Theory]
    [InlineData("1.0.0", "1.1.0", true)]
    [InlineData("1.1.0", "1.1.0", false)]
    [InlineData("1.2.0", "1.1.0", false)]
    [InlineData("1.0.0", null, false)]
    public async Task Health_reports_the_running_version_and_whether_it_is_behind_the_module(
        string running, string? installed, bool older)
    {
        var contribution = await Contributor(Present(appVersion: running))
            .ObserveAsync(AdapterSession() with { InstalledGroupVersion = installed });

        contribution.RunningVersion.Should().Be(running);
        contribution.RunningVersionIsOlder.Should().Be(older);
    }

    [Fact]
    public async Task Health_reports_a_blank_running_version_as_unknown()
    {
        (await Contributor(Present(appVersion: " ")).ObserveAsync(AdapterSession())).RunningVersion.Should().BeNull();
    }

    [Fact]
    public async Task A_store_fault_pauses_the_gate_rather_than_counting_against_it()
    {
        var evidence = await new PresenceRolloutCertifier(Reader(Faulted()))
            .CertifyAsync(Request(), Applied.AddSeconds(10));

        evidence.Evidence.Should().Be(SessionEvidence.Kind.Unavailable);
        evidence.Candidate.Should().BeNull();
    }

    [Fact]
    public async Task Nothing_connected_yet_counts_toward_the_timeout()
    {
        var evidence = await new PresenceRolloutCertifier(Reader(new WorkloadPresenceStoreFake()))
            .CertifyAsync(Request(), Applied.AddSeconds(10));

        evidence.Evidence.Should().Be(SessionEvidence.Kind.NoCandidate);
    }

    [Fact]
    public async Task A_session_that_answered_is_carried_with_its_verdict()
    {
        var certifier = new PresenceRolloutCertifier(Reader(Present(appVersion: "2.0.0")));

        var clean = await certifier.CertifyAsync(Request(), Applied.AddSeconds(10));
        var wrong = await certifier.CertifyAsync(Request() with { ToVersion = "3.0.0" }, Applied.AddSeconds(10));

        clean.Evidence.Should().Be(SessionEvidence.Kind.Candidate);
        clean.Candidate!.IdentityFailure.Should().BeNull();
        wrong.Candidate!.IdentityFailure.Should().Be(SessionIdentityFailures.AppVersionMismatch);
    }

    [Fact]
    public async Task The_certifier_reads_the_requested_instance()
    {
        var evidence = await new PresenceRolloutCertifier(Reader(Present()))
            .CertifyAsync(Request() with { InstanceId = Guid.NewGuid() }, Applied.AddSeconds(10));

        evidence.Evidence.Should().Be(SessionEvidence.Kind.NoCandidate);
    }

    [Fact]
    public void Only_adapter_session_requires_the_evidence_and_is_observed()
    {
        var reader = Reader(new WorkloadPresenceStoreFake());

        new PresenceRolloutCertifier(reader).RequiredModes.Should().BeEquivalentTo([ReeveHealthModes.AdapterSession]);
        new PresenceHealthContributor(reader).ObservedModes.Should().BeEquivalentTo([ReeveHealthModes.AdapterSession]);
    }

    [Fact]
    public async Task A_cancelled_read_is_rethrown_and_not_reported_as_a_fault()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var read = () => new WorkloadPresenceReader(new CancellingStore(), NullLogger<WorkloadPresenceReader>.Instance)
            .ReadAsync(Instance, cancelled.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_cancellation_nobody_asked_for_is_a_fault()
    {
        var read = await new WorkloadPresenceReader(new CancellingStore(), NullLogger<WorkloadPresenceReader>.Instance)
            .ReadAsync(Instance, CancellationToken.None);

        read.Should().Be(PresenceRead.Unreadable);
    }

    private static SessionIdentityExpectation Expected(
        string specHash = "spec-b", string? toVersion = "2.0.0", string? apiSchema = null, string? outgoing = null) => new()
        {
            ExpectedSpecHash = specHash,
            ToVersion = toVersion,
            OutgoingSpecHash = outgoing,
            CurrentProtocol = OneToOne,
            CandidateProtocol = OneToOne,
            ExpectedApiSchema = apiSchema,
        };

    private static WorkloadPresenceEntry Session(
        string specHash = "spec-b", string appVersion = "2.0.0", string? apiSchema = null,
        (string Version, string MinSupported)? protocol = null, int heartbeatSeconds = 30)
        => new(
            Instance,
            "replica-a",
            Guid.Parse("3e1f9b2c-0d4a-4b6e-8c7f-1a2b3c4d5e6f"),
            specHash,
            appVersion,
            apiSchema,
            protocol?.Version ?? "1",
            protocol?.MinSupported ?? "1",
            Applied.AddSeconds(5),
            Applied.AddSeconds(5),
            heartbeatSeconds);

    private static SessionCertificationRequest Request(
        string current = """{"reeve":{"protocol":{"version":"1","minSupported":"1"}}}""",
        string candidate = """{"reeve":{"protocol":{"version":"1","minSupported":"1"}}}""") => new()
        {
            InstanceId = Instance,
            ExpectedSpecHash = "spec-b",
            ToVersion = "2.0.0",
            CurrentExtensions = Extensions(current),
            CandidateExtensions = Extensions(candidate),
        };

    private static WorkloadExtensions Extensions(string json)
    {
        using var document = JsonDocument.Parse(json);
        var byNamespace = document.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
        return byNamespace.Count == 0 ? WorkloadExtensions.None : new WorkloadExtensions { ByNamespace = byNamespace };
    }

    private static WorkloadHealthObservation AdapterSession() => new()
    {
        InstanceId = Instance,
        HealthMode = ReeveHealthModes.AdapterSession,
        DesiredSpecHash = "spec-b",
    };

    private static WorkloadPresenceStoreFake Present(string specHash = "spec-b", string appVersion = "1.0.0")
    {
        var store = new WorkloadPresenceStoreFake();
        store.SeedWithAppVersion(Instance, specHash, appVersion);
        return store;
    }

    private static WorkloadPresenceStoreFake Faulted() => new() { FaultReads = true };

    private static WorkloadPresenceReader Reader(IWorkloadPresenceStore store)
        => new(store, NullLogger<WorkloadPresenceReader>.Instance);

    private static PresenceHealthContributor Contributor(IWorkloadPresenceStore store) => new(Reader(store));

    private sealed class CompositionHandle(Guid instanceId, Guid sessionId) : IWorkloadSessionHandle
    {
        public CancellationToken ClosingToken => CancellationToken.None;

        public Guid InstanceId { get; } = instanceId;
        public Guid SessionId { get; } = sessionId;
        public WorkloadSessionInfo Info { get; } = new(
            instanceId, sessionId, "spec-b", new ProtocolRange("1", "1"), "2.4.0", "2", Applied, Applied);

        public ValueTask<bool> SendCommandAsync(AdapterCommand command, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(true);
        public ValueTask<bool> SendAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(true);
        public ValueTask CloseAsync(string reason, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Directory.GetCurrentDirectory();
    }

    private sealed class CancellingStore : IWorkloadPresenceStore
    {
        public ValueTask<WorkloadPresenceEntry?> TryGetAsync(Guid instanceId, CancellationToken cancellationToken = default)
            => throw new OperationCanceledException();

        public ValueTask UpsertAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> UpsertIfSessionAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> TryCreateAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<WorkloadPresenceEntry>> GetAllAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask RemoveAsync(Guid instanceId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> RemoveIfSessionAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
