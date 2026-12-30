using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;
using CallResult = Reeve.PluginHost.Grains.CallResult;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledTypeVerificationTests
{
    private const string TypeId = "verified-type";
    private const string EchoId = "pool-fixture.echo";
    private const string Sha = "a1b2c3";
    private const string PoolId = "garage";
    private const string BackendReplica = "backend-1";
    private const string KeptSentence = "This verdict is kept until the type is installed again or the backend restarts; a restart of the pool does not clear it.";

    private static readonly PluginDeclaration Installed = WithBlock(Block());
    private static readonly PluginDeclaration Changed = WithBlock(Block() with { DisplayName = "Changed" });

    private readonly PluginRuntimeRecords records = TestPluginRuntimeRecords.Create();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly List<PooledTypeRefusal> raised = [];
    private readonly FakeTimeProvider clock = new();
    private readonly ScriptedGrains grains = new();
    private readonly Registrations registrations = new();
    private readonly RecordingLog<PooledTypeVerification> log = new();
    private readonly FakeFileLists lists = new();
    private readonly CancellationTokenSource lost = new();
    private readonly PooledTypeVerification verification;
    private PoolClientResult? clientResult;

    public PooledTypeVerificationTests()
    {
        grains.Answer(Described(PooledFactories.MinimalDeclaration));
        registrations.Release();
        verification = Build(lists, log);
    }

    private PooledTypeVerification Build(FakeFileLists fileLists, ILogger<PooledTypeVerification> logger, IAuditWriter? writer = null, IPluginBuilds? builds = null)
    {
        var clients = Substitute.For<IPoolClients>();
        clients.For(PoolId).Returns(_ => clientResult ?? new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>(), lost.Token));
        var callers = new GrainPoolCallers(clients, new PooledBindings(), "backend-test", clock, _ => grains);
        var provider = new ServiceCollection().AddSingleton(writer ?? audit).BuildServiceProvider();
        var built = new PooledTypeVerification(
            clock, new PoolFailures(), builds ?? TestPluginBuilds.Over(fileLists), () => records, provider.GetRequiredService<IServiceScopeFactory>(), () => callers, () => registrations, BackendReplica, logger);
        built.Refused += raised.Add;
        return built;
    }

    private Task Ensure(PluginDeclaration declared, string sha = Sha, CancellationToken cancellationToken = default) =>
        verification.EnsureAsync(PoolId, Source(declared, sha), cancellationToken);

    private Task<PooledPluginCallException> Refusal(PluginDeclaration declared, string sha = Sha) =>
        Assert.ThrowsAsync<PooledPluginCallException>(() => Ensure(declared, sha));

    [Fact]
    public async Task A_pool_whose_client_is_not_connected_refuses_the_verification_without_asking_it()
    {
        clientResult = new PoolClientResult.NotConnected("down");

        var failure = await Refusal(PooledFactories.MinimalDeclaration).GuardedAsync("the verification");

        failure.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        failure.Message.Should().Contain(PoolId).And.Contain(PoolFailures.NotConnectedWords);
        PooledCallFailures.MetNoPool(failure).Should().BeTrue();
        failure.IsVerificationVerdict.Should().BeFalse();
        grains.Requests.Should().BeEmpty();
        lists.Calls.Should().Be(0);
        raised.Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_that_is_not_registered_with_the_pool_in_time_refuses_the_verification_and_keeps_nothing()
    {
        var blocked = new Registrations();
        var waiting = BuildWith(blocked, lists);
        var use = Assert.ThrowsAsync<PooledPluginCallException>(() => waiting.EnsureAsync(PoolId, Source(PooledFactories.MinimalDeclaration), CancellationToken.None));
        await blocked.Asked.WaitAsync(TimeSpan.FromSeconds(60));
        use.IsCompleted.Should().BeFalse("the registration wait has not elapsed");

        clock.Advance(PooledTypeVerification.RegistrationWait);
        var failure = await use.GuardedAsync("the registration wait");

        failure.Message.Should().Contain("not registered with the pool").And.Contain(PoolId).And.Contain(TypeId);
        failure.IsVerificationVerdict.Should().BeFalse();
        grains.Requests.Should().BeEmpty();
        lists.Calls.Should().Be(0);
        blocked.Release();
        await waiting.EnsureAsync(PoolId, Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the verification after the registration");
        grains.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_describe_that_outlasts_its_budget_is_the_overrun_that_met_a_pool_and_is_no_verdict()
    {
        grains.HoldUntilNever();
        var describing = Refusal(PooledFactories.MinimalDeclaration);
        await grains.Arrived.WaitAsync(TimeSpan.FromSeconds(60));
        clock.Advance(PooledTypeVerification.DescribeBudget);
        var overran = await describing.GuardedAsync("the overrun");

        overran.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        overran.Message.Should().Contain(TypeId).And.Contain($"the pool '{PoolId}' did not describe it within 30 s").And.NotContain("not running");
        PooledCallFailures.MetNoPool(overran).Should().BeFalse();
        overran.IsVerificationVerdict.Should().BeFalse();

        raised.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_that_ends_during_the_describe_ends_the_verification_as_such_and_keeps_no_verdict()
    {
        grains.Fail(new CallResult.Unreachable());

        var ended = await Refusal(PooledFactories.MinimalDeclaration).GuardedAsync("the failed describe");
        grains.Answer(Described(PooledFactories.MinimalDeclaration));
        await Ensure(PooledFactories.MinimalDeclaration).GuardedAsync("the verification after the pool came back");

        ended.Message.Should().Contain("ended while the type was described");
        ended.Code.Should().Be(PoolCallCodes.SessionEnded);
        grains.Requests.Should().HaveCount(2);
        raised.Should().BeEmpty();
        records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_matching_assembly_is_described_once_per_pool_with_the_digest_the_entry_and_the_verifying_replica()
    {
        await Ensure(PooledFactories.MinimalDeclaration).GuardedAsync("the first verification");
        await Ensure(PooledFactories.MinimalDeclaration).GuardedAsync("the second verification");

        grains.Requests.Should().ContainSingle().Which.Should().Be(new TypeDescribe(TypeId, FakeFileLists.EntryInBuild, FakeFileLists.Digest, BackendReplica));
        raised.Should().BeEmpty();
    }

    [Fact]
    public async Task Sixteen_concurrent_first_uses_describe_once()
    {
        var answer = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        grains.AnswerWhen(answer.Task);

        var uses = Enumerable.Range(0, 16).Select(_ => Ensure(PooledFactories.MinimalDeclaration)).ToList();
        await grains.Arrived.WaitAsync(TimeSpan.FromSeconds(60));

        uses.Should().OnlyContain(use => !use.IsCompleted);
        answer.SetResult(Ok(Described(PooledFactories.MinimalDeclaration)));
        await Task.WhenAll(uses).GuardedAsync("the sixteen first uses");
        grains.Requests.Should().ContainSingle();
        lists.Calls.Should().Be(1);
    }

    [Fact]
    public async Task A_build_is_a_candidate_of_the_verifying_pool_exactly_while_its_describe_is_open()
    {
        var id = PoolHostObservers.IdOf(BackendReplica, PoolId);
        var answer = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        grains.AnswerWhen(answer.Task);
        verification.CandidatesOf(TypeId, id).Should().BeEmpty();

        var use = Ensure(PooledFactories.MinimalDeclaration);
        await grains.Arrived.WaitAsync(TimeSpan.FromSeconds(60));

        verification.CandidatesOf(TypeId.ToUpperInvariant(), id).Should().Equal(Candidate);
        verification.CandidatesOf(TypeId, PoolHostObservers.IdOf(BackendReplica, "other")).Should().BeEmpty("another pool's describe is not this one's");
        answer.SetResult(Ok(Described(PooledFactories.MinimalDeclaration)));
        await use.GuardedAsync("the verification");
        verification.CandidatesOf(TypeId, id).Should().BeEmpty();
    }

    [Fact]
    public async Task A_stored_build_of_a_type_no_pool_is_assigned_to_is_served_to_exactly_the_pool_that_describes_it_and_only_until_it_answered()
    {
        await using var stored = new StoredBuild();
        var answer = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        grains.AnswerWhen(answer.Task);
        var first = Build(lists, log, builds: stored.Builds);
        var observers = new PoolHostObservers(() => [], BackendReplica, clock, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        var served = new Reeve.Infrastructure.Plugins.Pools.Supervision.RegistryPooledTypeBuilds(
            new PluginRegistry(new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])),
            stored.Builds, Substitute.For<IInstalledPluginBuilds>(), new FixedPoolAssignments(), () => observers, () => first, _ => null);
        await using var rig = new Files.FilesRig(builds: stored.Builds, served: served);
        var chosen = await rig.ConnectAsync(observers.For(PoolId).ReplicaId);
        var other = await rig.ConnectAsync(observers.For("other").ReplicaId);
        var digest = (await stored.Builds.OpenAsync(stored.Artifact, CancellationToken.None)).Files.Digest;
        var source = new PooledTypeSource(StoredBuild.TypeId, stored.Artifact.Version, stored.Artifact, stored.Artifact.AssemblySha256, PooledFactories.MinimalDeclaration);

        var check = first.EnsureAsync(PoolId, source, CancellationToken.None);
        await grains.Arrived.WaitAsync(TimeSpan.FromSeconds(60));

        (await Files.FilesRig.ListAsync(chosen, StoredBuild.TypeId, digest)).Files.Should().HaveCount(2);
        await AssertNotOfferedAsync(other);
        answer.SetResult(Ok(Described(PooledFactories.MinimalDeclaration)));
        await check.GuardedAsync("the verification");
        await AssertNotOfferedAsync(chosen);

        async Task AssertNotOfferedAsync(Reeve.PluginHost.Protocol.Tests.LoopbackPair pair) =>
            (await Assert.ThrowsAsync<PoolCallException>(() => Files.FilesRig.ListAsync(pair, StoredBuild.TypeId, digest)))
                .Code.Should().Be(PluginFilesCodes.NotOffered);
    }

    [Fact]
    public async Task Files_that_cannot_be_listed_fail_the_describe_without_a_kept_refusal_an_audit_entry_or_a_withdrawn_part()
    {
        lists.Fail(new Reeve.Application.Plugins.PluginFilesUnreadableException("The file 'bin/Verified.dll' of the plugin build cannot be read."));

        var failure = await Assert.ThrowsAsync<Reeve.Application.Plugins.PluginFilesUnreadableException>(() => Ensure(PooledFactories.MinimalDeclaration)).GuardedAsync("the failed listing");

        failure.Message.Should().Contain("bin/Verified.dll");
        grains.Requests.Should().BeEmpty();
        raised.Should().BeEmpty("no part is withdrawn");
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        lists.Recover();
        await Ensure(PooledFactories.MinimalDeclaration).GuardedAsync("the verification after the files can be listed");
        grains.Requests.Should().ContainSingle("nothing was kept from the failed listing");
    }

    [Fact]
    public async Task A_pool_that_answers_files_unavailable_is_not_a_verdict_and_nothing_is_withdrawn()
    {
        grains.Fail(new CallResult.Failed(new Fault(PluginCallCodes.FilesUnavailable, "The pool could not fetch 'bin/Verified.dll'.", new Dictionary<string, string>())));

        var failure = await Refusal(PooledFactories.MinimalDeclaration).GuardedAsync("the failed describe");

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.VerificationProblem.Should().BeNull();
        raised.Should().BeEmpty("no part is withdrawn");
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        grains.Answer(Described(PooledFactories.MinimalDeclaration));
        await Ensure(PooledFactories.MinimalDeclaration).GuardedAsync("the verification after the fetch works");
        grains.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_handler_fault_keeps_no_verdict()
    {
        grains.Fail(new CallResult.Failed(new Fault(PoolCallCodes.HandlerFailed, "The handler failed.", new Dictionary<string, string>())));

        var fault = await Refusal(PooledFactories.MinimalDeclaration).GuardedAsync("the handler fault");
        grains.Answer(Described(PooledFactories.MinimalDeclaration));
        await Ensure(PooledFactories.MinimalDeclaration).GuardedAsync("the verification after the handler fault");

        fault.Code.Should().Be(PoolCallCodes.HandlerFailed);
        grains.Requests.Should().HaveCount(2);
        raised.Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_refused_for_the_python_of_its_pool_is_accepted_once_the_pool_has_a_fitting_one()
    {
        grains.Fail(new CallResult.Failed(new Fault(PluginCallCodes.PythonUnfit, "The pool 'garage' has no Python.", new Dictionary<string, string>())));

        var refused = await Refusal(PooledFactories.MinimalDeclaration).GuardedAsync("the refusal");
        grains.Answer(Described(PooledFactories.MinimalDeclaration));
        await Ensure(PooledFactories.MinimalDeclaration).GuardedAsync("the verification after the pool got its Python");

        refused.Code.Should().Be(PluginCallCodes.PythonUnfit);
        refused.Message.Should().Be("The pool 'garage' has no Python.");
        grains.Requests.Should().HaveCount(2);
        raised.Should().BeEmpty("no part is withdrawn");
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task A_difference_refuses_and_names_the_member_path_and_no_value()
    {
        grains.Answer(Described(WithBlock(Block() with { DisplayName = "Changed Display Name" })));

        var refused = await Refusal(WithBlock(Block() with { DisplayName = "Original Display Name" })).GuardedAsync("the refusal");

        refused.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        refused.Message.Should().Contain("parts.blocks[0].displayName").And.NotContain("Original Display Name").And.NotContain("Changed Display Name");
    }

    [Fact]
    public async Task A_refused_type_is_not_described_again_and_the_refusal_is_recorded_audited_and_raised_once()
    {
        grains.Answer(Described(Changed));
        await Refusal(Installed).GuardedAsync("the first refusal");

        var again = await Refusal(Installed).GuardedAsync("the second refusal");

        again.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        grains.Requests.Should().ContainSingle();
        raised.Should().ContainSingle().Which.Should().Match<PooledTypeRefusal>(refusal =>
            refusal.PluginTypeId == TypeId && refusal.Code == PluginCallCodes.DeclarationMismatch && refusal.Version == "1.2.0");
        var occurrence = records.Occurrences.ForType(TypeId).Should().ContainSingle().Subject;
        occurrence.Count.Should().Be(1);
        occurrence.LatestReason.Should().StartWith($"{PluginCallCodes.DeclarationMismatch}: ");
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.load.rejected" && entry.EntityType == "PluginType"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refusal_names_the_pool_once_and_ends_with_the_kept_sentence_and_the_occurrence_leaves_the_sentence_out()
    {
        grains.Fail(new CallResult.Failed(new Fault(PluginCallCodes.TypeNotFound, "The assembly Verified exports no plugin type 'verified-type'.", new Dictionary<string, string>())));

        var refused = await Refusal(PooledFactories.MinimalDeclaration).GuardedAsync("the refusal");

        refused.Message.Should().EndWith($"Refused by the pool '{PoolId}'. {KeptSentence}");
        refused.Message.Split($"'{PoolId}'").Should().HaveCount(2);
        refused.Message.Should().Be($"{refused.Code}: {refused.VerificationProblem}");
        records.Occurrences.ForType(TypeId).Single().LatestReason.Should().Be($"{refused.Code}: {raised.Single().Problem}").And.NotContain(KeptSentence);
        var line = log.At(LogLevel.Error).Should().ContainSingle().Subject;
        line.Should().Contain(PluginCallCodes.TypeNotFound).And.Contain(TypeId);
        line.Split($"'{PoolId}'").Should().HaveCount(2);
    }

    [Fact]
    public async Task A_type_that_uses_a_missing_host_type_is_refused_with_its_names_and_not_described_again()
    {
        grains.Fail(new CallResult.Failed(new Fault(
            PluginCallCodes.HostTypeMissing, "The plugin uses Some.Missing.Type, Other.Missing.Type, which this host does not provide.", new Dictionary<string, string>())));

        var refused = await Refusal(PooledFactories.MinimalDeclaration).GuardedAsync("the refusal");
        var again = await Refusal(PooledFactories.MinimalDeclaration).GuardedAsync("the second refusal");

        refused.Code.Should().Be(PluginCallCodes.HostTypeMissing);
        refused.Message.Should().Contain("Some.Missing.Type").And.Contain("Other.Missing.Type");
        again.Message.Should().Be(refused.Message);
        grains.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_refusal_does_not_hold_for_a_replaced_file_and_a_pass_for_it_leaves_the_kept_refusal()
    {
        grains.Answer(Described(Changed));
        var kept = await Refusal(Installed).GuardedAsync("the refusal");

        grains.Answer(Described(Installed));
        await Ensure(Installed, sha: "replaced").GuardedAsync("the verification of the replaced file");
        var again = await Refusal(Installed).GuardedAsync("the kept refusal");

        again.Message.Should().Be(kept.Message);
        grains.Requests.Should().HaveCount(2, "the kept refusal answers without a pool call");
    }

    [Fact]
    public async Task A_refusal_of_one_declaration_does_not_answer_for_another_declaration_of_the_same_file()
    {
        grains.Answer(Described(Installed));

        await Refusal(Changed).GuardedAsync("the refusal of the update");
        await Ensure(Installed).GuardedAsync("the verification of the installed declaration");
        var again = await Refusal(Changed).GuardedAsync("the kept refusal of the update");

        again.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        grains.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Forget_lets_a_verified_type_and_a_refused_type_be_verified_again()
    {
        grains.Answer(Described(Installed));
        await Ensure(Installed).GuardedAsync("the verification");
        await Refusal(Changed).GuardedAsync("the refusal");
        grains.Requests.Should().HaveCount(2);

        verification.Forget(TypeId);
        grains.Answer(Described(Changed));
        await Ensure(Changed).GuardedAsync("the verification of the update after the forgetting");
        grains.Answer(Described(Installed));
        await Ensure(Installed).GuardedAsync("the verification of the installed declaration after the forgetting");

        grains.Requests.Should().HaveCount(4);
    }

    [Fact]
    public async Task A_later_schema_member_the_backend_does_not_know_is_no_difference()
    {
        var later = PooledFactories.MinimalDeclaration with { SchemaVersion = PluginDeclarationSchema.Current + 1 };

        await Ensure(later).GuardedAsync("the verification of a later schema version");

        raised.Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_that_gives_up_leaves_the_describe_for_the_others()
    {
        var answer = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        grains.AnswerWhen(answer.Task);
        using var giveUp = new CancellationTokenSource();
        var leaving = Ensure(PooledFactories.MinimalDeclaration, cancellationToken: giveUp.Token);
        var staying = Ensure(PooledFactories.MinimalDeclaration);

        await giveUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving).GuardedAsync("the caller that gave up");
        await grains.Arrived.WaitAsync(TimeSpan.FromSeconds(60));
        answer.SetResult(Ok(Described(PooledFactories.MinimalDeclaration)));
        await staying.GuardedAsync("the caller that stayed");

        grains.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_failed_audit_write_is_logged_as_a_warning()
    {
        var logs = new RecordingLoggerProvider();
        using var loggers = LoggerFactory.Create(builder => builder.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var failing = Substitute.For<IAuditWriter>();
        failing.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("the store is down")));
        var auditing = Build(new FakeFileLists(), loggers.CreateLogger<PooledTypeVerification>(), failing);
        grains.Answer(Described(Changed));

        await Assert.ThrowsAsync<PooledPluginCallException>(() => auditing.EnsureAsync(PoolId, Source(Installed), CancellationToken.None)).GuardedAsync("the refusal");

        logs.Entries.Single(entry => entry.Message.Contains("plugin.load.rejected")).Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task A_describe_that_overran_fails_a_block_with_the_retryable_pool_lost_code_and_the_text_of_the_verification()
    {
        grains.Fail(new CallResult.Unconfirmed());

        var overran = await Refusal(PooledFactories.MinimalDeclaration).GuardedAsync("the overrun");

        var failure = PooledBlockFailures.Map(overran, EchoId);
        failure.Should().BeOfType<PooledBlockPoolLostException>().Which.Code.Should().Be(PooledBlockCodes.PoolLost);
        failure.Message.Should().Be(overran.Message);
    }

    [Fact]
    public async Task A_describe_the_pool_could_not_fetch_the_files_for_fails_a_block_without_retry_and_with_the_code_first()
    {
        grains.Fail(new CallResult.Failed(new Fault(PluginCallCodes.FilesUnavailable, "The files of the plugin could not be fetched from the backend.", new Dictionary<string, string>())));

        var unavailable = await Refusal(PooledFactories.MinimalDeclaration).GuardedAsync("the failure");

        var failure = PooledBlockFailures.Map(unavailable, EchoId);
        failure.Should().BeOfType<PooledBlockException>().Which.Message.Should().StartWith($"{PluginCallCodes.FilesUnavailable}:").And.Contain("could not be fetched");
        records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    private static readonly PoolBuildDifference Difference = new("1.6.0+new", "1.5.0+old");

    private PoolClientResult Connected(PoolBuildSpread builds) =>
        new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>(), lost.Token) { Builds = builds };

    private static CallResult Malformed() =>
        new CallResult.Failed(new Fault(PoolCallCodes.MalformedResponse, "The pool answered with a record that does not fit.", new Dictionary<string, string>()));

    public static TheoryData<bool> MixedKinds => new() { false, true };

    private static PoolBuildSpread Mixed(bool lasting) => lasting
        ? new PoolBuildSpread.LastingMismatch(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero), Difference)
        : new PoolBuildSpread.MixedSince(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero), Difference);

    [Theory]
    [MemberData(nameof(MixedKinds))]
    public async Task A_malformed_answer_while_the_pool_runs_two_builds_is_no_verdict_and_a_later_describe_in_a_uniform_pool_succeeds(bool lasting)
    {
        clientResult = Connected(Mixed(lasting));
        grains.Fail(Malformed());

        var failure = await Refusal(Installed).GuardedAsync("the describe between builds");
        clientResult = Connected(new PoolBuildSpread.Uniform());
        grains.Answer(Described(Installed));
        await Ensure(Installed).GuardedAsync("the describe in a uniform pool");

        failure.Code.Should().Be(PoolCallCodes.MalformedResponse);
        failure.IsVerificationVerdict.Should().BeFalse();
        failure.Message.Should().NotContain(KeptSentence).And.NotContain("Reinstall")
            .And.Contain("runs a build other than this replica's").And.Contain("next ensure repeats it");
        grains.Requests.Should().HaveCount(2);
        raised.Should().BeEmpty();
        records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(MixedKinds))]
    public async Task A_declaration_that_differs_while_the_pool_runs_two_builds_is_no_verdict_and_a_later_describe_in_a_uniform_pool_succeeds(bool lasting)
    {
        clientResult = Connected(Mixed(lasting));
        grains.Answer(Described(Changed));

        var failure = await Refusal(Installed).GuardedAsync("the describe between builds");
        clientResult = Connected(new PoolBuildSpread.Uniform());
        grains.Answer(Described(Installed));
        await Ensure(Installed).GuardedAsync("the describe in a uniform pool");

        failure.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        failure.IsVerificationVerdict.Should().BeFalse();
        failure.Message.Should().NotContain("Reinstall").And.Contain("its declaration differs at").And.Contain("runs a build other than this replica's").And.Contain("next ensure repeats it");
        grains.Requests.Should().HaveCount(2);
        raised.Should().BeEmpty();
    }

    [Fact]
    public async Task A_malformed_answer_from_a_uniform_pool_is_kept_as_before()
    {
        clientResult = Connected(new PoolBuildSpread.Uniform());
        grains.Fail(Malformed());

        var first = await Refusal(Installed).GuardedAsync("the first refusal");
        var again = await Refusal(Installed).GuardedAsync("the second refusal");

        first.IsVerificationVerdict.Should().BeTrue();
        again.Message.Should().Contain(KeptSentence);
        grains.Requests.Should().ContainSingle();
        raised.Should().ContainSingle();
    }

    [Fact]
    public void A_pool_with_one_build_is_not_between_builds_and_a_mixed_pool_is()
    {
        clientResult = Connected(new PoolBuildSpread.Uniform());
        verification.IsBetweenBuilds(PoolId).Should().BeFalse();

        clientResult = Connected(Mixed(false));
        verification.IsBetweenBuilds(PoolId).Should().BeTrue();
    }

    private PooledTypeVerification BuildWith(Registrations other, FakeFileLists fileLists)
    {
        var clients = Substitute.For<IPoolClients>();
        clients.For(PoolId).Returns(_ => new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>(), lost.Token));
        var callers = new GrainPoolCallers(clients, new PooledBindings(), "backend-test", clock, _ => grains);
        var provider = new ServiceCollection().AddSingleton(audit).BuildServiceProvider();
        return new PooledTypeVerification(
            clock, new PoolFailures(), TestPluginBuilds.Over(fileLists), () => records, provider.GetRequiredService<IServiceScopeFactory>(), () => callers, () => other, BackendReplica, log);
    }

    private static CallResult Ok(PluginTypeDescriptor descriptor) =>
        new CallResult.Ok(JsonSerializer.SerializeToUtf8Bytes(descriptor, PoolPluginJson.Default.PluginTypeDescriptor));

    private static PluginTypeDescriptor Described(PluginDeclaration declaration) =>
        new(TypeId, declaration.Factory, declaration.Parts);

    private static BlockTypeDescriptor Block() => PooledPartsRig.FixtureBlock(EchoId);

    private static PluginDeclaration WithBlock(BlockTypeDescriptor block) =>
        PooledFactories.MinimalDeclaration with { Parts = PooledPartsRig.Parts(block) };

    private static readonly PluginBuildRef Candidate =
        new PluginBuildRef.InDirectory("/plugins/verified/Verified.dll");

    private static PooledTypeSource Source(PluginDeclaration declared, string sha = Sha) =>
        new(TypeId, "1.2.0", Candidate, sha, declared);

    private sealed class Registrations : IPoolObserverRegistrations
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Asked => asked.Task;

        public void Release() => released.TrySetResult();

        public Task WhenRegisteredAsync(string poolId, CancellationToken cancellationToken)
        {
            asked.TrySetResult();
            return released.Task.WaitAsync(cancellationToken);
        }

        public Task RegisterNowAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ScriptedGrains : IPoolGrains
    {
        private readonly Lock gate = new();
        private readonly List<TypeDescribe> requests = [];
        private readonly TaskCompletionSource arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Func<Task<CallResult>> next = () => throw new InvalidOperationException("The scripted pool has no answer.");

        public Task Arrived => arrived.Task;

        public IReadOnlyList<TypeDescribe> Requests
        {
            get
            {
                lock (gate)
                {
                    return [.. requests];
                }
            }
        }

        public void Answer(PluginTypeDescriptor descriptor) => next = () => Task.FromResult(Ok(descriptor));

        public void AnswerWhen(Task<CallResult> answer) => next = () => answer;

        public void Fail(CallResult result) => next = () => Task.FromResult(result);

        public void HoldUntilNever() => next = () => new TaskCompletionSource<CallResult>().Task;

        public Task<CallResult> DescribeAsync(string poolId, TypeDescribe request)
        {
            lock (gate)
            {
                requests.Add(request);
            }

            arrived.TrySetResult();
            return next();
        }

        public Task<CallResult> CallAsync(PoolCallRoute route, PoolCall call, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task FeedAsync(Guid instanceId, FeedDelivery delivery) => throw new NotSupportedException();
    }
}
