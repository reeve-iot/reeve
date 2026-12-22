using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginInstallActivatorOutcomeTests : IDisposable
{
    private const string Target = "5.0.0";
    private const string PreviousVersion = "4.0.0";
    private const string NativeType = "com.example.native";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-activation-outcome-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _repositoryId = Guid.NewGuid();
    private readonly IPluginArtifactRePull _rePull = Substitute.For<IPluginArtifactRePull>();
    private readonly Microsoft.Extensions.DependencyInjection.IServiceScopeFactory _scopeFactory =
        Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
    private readonly INativePluginTypeRegistrar _nativeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
    private readonly IPluginInstanceManager _manager = Substitute.For<IPluginInstanceManager>();
    private readonly FakeEnabledPluginInstanceIds _enabled = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
    private readonly IPluginInstallationRecords _installations = Substitute.For<IPluginInstallationRecords>();
    private string _installedVersion = Target;

    public PluginInstallActivatorOutcomeTests()
    {
        _nativeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, NativeType, null) { Result = new CallResult.Ok(Target) });
        _manager.StartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new CallResult.Ok(Target));
        _installations.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<PluginInstallation>)
        [
            new PluginInstallation(_repositoryId, NativeType, _installedVersion, Guid.NewGuid(), DateTimeOffset.UnixEpoch),
        ]);
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IPluginInstallationRecords)).Returns(_installations);
        var scope = Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScope>();
        scope.ServiceProvider.Returns(services);
        _scopeFactory.CreateScope().Returns(scope);
    }

    public void Dispose()
    {
        _stopping.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_native_activation_that_starts_every_enabled_instance_at_the_target_succeeds_with_every_call()
    {
        StageNative();
        var first = EnabledInstance(NativeType);
        var second = EnabledInstance(NativeType);

        var outcome = await Activate(NativeType);

        outcome.Verdict.Should().Be(ActivationVerdict.Succeeded);
        outcome.Calls[0].Should().Be(
            new ActivationCall(CallKind.Registration, new FaultSubject.Registration(NativeType), new CallResult.Ok(Target)));
        outcome.Calls.Skip(1).Should().BeEquivalentTo([
            new ActivationCall(CallKind.Start, new FaultSubject.Instance(first), new CallResult.Ok(Target)),
            new ActivationCall(CallKind.Start, new FaultSubject.Instance(second), new CallResult.Ok(Target))]);
    }

    [Fact]
    public async Task A_native_enabled_but_broken_instance_fails_the_verdict()
    {
        StageNative();
        var broken = EnabledInstance(NativeType);
        _manager.StartInstanceWithResultAsync(broken, Arg.Any<CancellationToken>()).Returns(new CallResult.Failed("boom", Target));

        var outcome = await Activate(NativeType);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        outcome.Calls.Should().Contain(new ActivationCall(
            CallKind.Start, new FaultSubject.Instance(broken), new CallResult.Failed("boom", Target)));
    }

    [Fact]
    public async Task A_failed_best_effort_sensitive_migration_does_not_block_native_activation()
    {
        StageNative();
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(NativeType);
        factory.ConfigurationSchema.Returns([
            new PluginConfigField("secret", "Secret", PluginConfigFieldType.Text, true, true, null, null),
        ]);
        _registry.Register(factory, Target);
        var enabled = EnabledInstance(NativeType);
        _scopeFactory.When(scope => scope.CreateScope())
            .Do(_ => throw new InvalidOperationException("migration scope unavailable"));

        var outcome = await Activate(NativeType);

        outcome.Verdict.Should().Be(ActivationVerdict.Succeeded);
        outcome.Calls.Should().Contain(new ActivationCall(
            CallKind.Start, new FaultSubject.Instance(enabled), new CallResult.Ok(Target)));
    }

    [Fact]
    public async Task A_disable_of_another_instance_mid_activation_does_not_fail_it()
    {
        StageNative();
        EnabledInstance(NativeType);
        var disabledMeanwhile = EnabledInstance(NativeType);
        _manager.StartInstanceWithResultAsync(disabledMeanwhile, Arg.Any<CancellationToken>()).Returns(new CallResult.NotStarted(NotStartedReason.RowDisabled));

        var outcome = await Activate(NativeType);

        outcome.Verdict.Should().Be(ActivationVerdict.Succeeded);
    }

    [Fact]
    public async Task A_failed_instance_that_runs_later_does_not_turn_the_failure_into_success()
    {
        StageNative();
        var broken = EnabledInstance(NativeType);
        _manager.StartInstanceWithResultAsync(broken, Arg.Any<CancellationToken>()).Returns(new CallResult.Failed("boom", Target));
        var records = Records();

        var outcome = await Activate(NativeType, records);
        records.SetFinal(broken, NativeType, Target, InstanceStatus.Running);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
    }

    [Fact]
    public async Task A_native_registration_that_throws_is_a_failed_registration_and_the_instances_are_still_started()
    {
        StageNative();
        var enabled = EnabledInstance(NativeType);
        _nativeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("disk"));

        var outcome = await Activate(NativeType);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        outcome.Calls[0].Should().Be(new ActivationCall(
            CallKind.Registration, new FaultSubject.Registration(NativeType), new CallResult.Failed("disk", null)));
        await _manager.Received(1).StartInstanceWithResultAsync(enabled, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_enabled_set_that_cannot_be_read_fails_the_activation_rather_than_reading_as_empty()
    {
        StageNative();
        _enabled.Fault = () => new TimeoutException("database unreachable");

        var outcome = await Activate(NativeType);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        outcome.Reason.Should().Contain("enabled instances could not be read");
    }

    [Fact]
    public async Task A_bad_repository_id_did_not_run_and_is_not_ready()
    {
        var outcome = await Installer().EnsureLocalAndActivateAsync(
            new PluginInstallEvent("not-a-guid", NativeType, Target, "replica-b"), CancellationToken.None);

        outcome.DidNotRun.Should().Be(DidNotRunReason.NotReady);
        outcome.Verdict.Should().BeNull();
    }

    [Fact]
    public async Task An_artifact_without_a_readable_manifest_did_not_run_and_is_not_ready()
    {
        var dir = Path.Combine(_root, "empty");
        Directory.CreateDirectory(dir);
        _rePull.EnsureArtifactPresentAsync(_repositoryId, Target, Arg.Any<CancellationToken>()).Returns(dir);

        (await Activate(NativeType)).DidNotRun.Should().Be(DidNotRunReason.NotReady);
    }

    [Fact]
    public async Task An_artifact_that_cannot_be_fetched_did_not_run_and_is_not_ready()
    {
        _rePull.EnsureArtifactPresentAsync(_repositoryId, Target, Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginInstallFailedException("release_not_found", "gone"));

        (await Activate(NativeType)).DidNotRun.Should().Be(DidNotRunReason.NotReady);
    }

    [Fact]
    public async Task An_artifact_the_re_pull_judged_is_a_failed_registration_at_the_target_with_an_occurrence()
    {
        _rePull.EnsureArtifactPresentAsync(_repositoryId, Target, Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginInstallFailedException("sha256_mismatch", "bad bytes"));
        var records = Records();

        var outcome = await Activate(NativeType, records);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        outcome.Calls.Should().ContainSingle().Which.Result.Should().Be(new CallResult.Failed("sha256_mismatch: bad bytes", Target));
        records.Occurrences.ForType(NativeType).Should().ContainSingle().Which.Key.Version.Should().Be(Target);
    }

    [Theory]
    [InlineData("signature_required", true)]
    [InlineData("signature_key_not_configured", false)]
    [InlineData("signature_artifact_unreadable", false)]
    public async Task A_re_pulled_signature_refusal_blames_the_target_only_when_the_verifier_judged_it(
        string reason, bool judged)
    {
        _rePull.EnsureArtifactPresentAsync(_repositoryId, Target, Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginInstallFailedException(reason, "refused"));
        var records = Records();

        var outcome = await Activate(NativeType, records);

        if (judged)
        {
            outcome.Verdict.Should().Be(ActivationVerdict.Failed);
            records.Occurrences.ForType(NativeType).Should().ContainSingle().Which.Key.Version.Should().Be(Target);
        }
        else
        {
            outcome.DidNotRun.Should().Be(DidNotRunReason.NotReady);
            records.Occurrences.ForType(NativeType).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task After_stopping_a_failed_call_interrupts_the_activation_instead_of_failing_it()
    {
        StageNative();
        var broken = EnabledInstance(NativeType);
        _manager.StartInstanceWithResultAsync(broken, Arg.Any<CancellationToken>()).Returns(new CallResult.Failed("boom", Target));
        var records = Records();
        _stopping.Cancel();

        var outcome = await Activate(NativeType, records);

        outcome.Verdict.Should().Be(ActivationVerdict.Interrupted);
    }

    private void StageNative()
    {
        var dir = StageDir();
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName),
            $$"""{"pluginTypeId":"{{NativeType}}","dllAssetName":"plugin.dll","version":"{{Target}}"}""");
    }

    private string StageDir()
    {
        var dir = Path.Combine(_root, _repositoryId.ToString("D"), Target);
        Directory.CreateDirectory(dir);
        _rePull.EnsureArtifactPresentAsync(_repositoryId, Target, Arg.Any<CancellationToken>()).Returns(dir);
        return dir;
    }

    private Guid EnabledInstance(string pluginTypeId)
    {
        var id = Guid.NewGuid();
        _enabled.Enable(pluginTypeId, id);
        return id;
    }

    private Task<ActivationOutcome> Activate(string pluginTypeId, PluginRuntimeRecords? records = null) =>
        Installer(records ?? Records()).EnsureLocalAndActivateAsync(
            new PluginInstallEvent(_repositoryId.ToString("D"), pluginTypeId, Target, "replica-b"),
            CancellationToken.None);

    private PluginInstallActivator Installer(PluginRuntimeRecords? records = null) =>
        new(
            _manager,
            _enabled,
            _rePull,
            _nativeRegistrar,
            _registry,
            _scopeFactory,
            NullLogger<PluginInstallActivator>.Instance,
            records ?? Records());

    private static PluginRegistry EmptyRegistry() => new(
        new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]));

    private PluginRuntimeRecords Records()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        return new PluginRuntimeRecords(
            _registry, new NativeBootLedger(), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
    }
}
