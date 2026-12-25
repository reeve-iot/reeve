using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginPythonRefusalTests : IDisposable
{
    private const string Unfit = "pool_python_unfit";
    private const string Installed = "1.0.0";
    private const string Candidate = "1.1.0";
    private const string OciHost = "registry.example";
    private const string Repository = $"{OciHost}/reeve-plugin-acme";
    private const string Needs314 = """{"versions":["3.14"]}""";
    private const string Needs315 = """{"versions":["3.15"]}""";
    private const string NeedsLater = """{"minimum":"3.16"}""";
    private const string PoolAnswer = "The plugin 'acme-switch' 1.1.0 runs on Python 3.16 or later. The pool 'main' has Python 3.15.3.";

    private static readonly Guid PoolApplication = Guid.Parse("0d4be1ad-7f2c-4f0b-8df5-2b3c0c9f7a11");

    private static readonly Guid OtherApplication = Guid.Parse("0d4be1ad-7f2c-4f0b-8df5-2b3c0c9f7a12");

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase($"python-refusal-{Guid.NewGuid()}").Options);
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IOciArtifactClient oci = Substitute.For<IOciArtifactClient>();
    private readonly IWorkloadInstanceRepository workloads = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IPooledTypeVerification pool = Substitute.For<IPooledTypeVerification>();
    private readonly Guid actor = Guid.NewGuid();
    private readonly Guid repository = Guid.NewGuid();

    public PluginPythonRefusalTests()
    {
        SystemAdministratorSeed.Add(db);
        db.PluginRepositories.Add(new PluginRepository(
            repository, Repository, "Acme", null, true, PluginRepositoryProvider.Oci, actor, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
        pool.EnsureAsync(default!, default!, default).ReturnsForAnyArgs(Task.CompletedTask);
    }

    public void Dispose() => db.Dispose();

    [Theory]
    [InlineData(null, "has no Python")]
    [InlineData("none", "has no Python")]
    [InlineData("recommended", "has Python 3.14")]
    [InlineData("latest", "has the latest Python and moves to each new Python by itself")]
    public async Task An_install_into_a_pool_whose_settings_offer_no_fitting_python_is_refused_before_anything_is_downloaded(string? setting, string offered)
    {
        AddPool(setting);
        AddRelease(Candidate, Needs315);

        var refused = await RefusedInstallAsync();

        refused.Reason.Should().Be(Unfit);
        refused.Message.Should().Be(
            $"The plugin 'acme-switch' 1.1.0 runs on Python 3.15. The pool 'main' {offered}. "
            + "Choose Python 3.15 in the settings of the pool, or run the plugin in a pool that has it.");
        db.PluginInstallations.Should().BeEmpty();
        db.PluginPoolAssignments.Should().BeEmpty();
        await oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.install.failed" && AuditMetadataReader.Reason(entry) == Unfit), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(Needs315, "3.15")]
    [InlineData("""{"minimum":"3.14"}""", "recommended")]
    [InlineData(NeedsLater, "latest")]
    [InlineData(null, "none")]
    public async Task An_install_into_a_pool_whose_settings_offer_what_the_plugin_needs_succeeds(string? python, string setting)
    {
        AddPool(setting);
        AddRelease(Candidate, python);

        await InstallAsync();

        InstalledVersion().Should().Be(Candidate);
    }

    [Fact]
    public async Task An_install_into_a_pool_run_by_hand_is_left_to_the_answer_of_the_pool()
    {
        TestPoolRows.AddDefault(db);
        AddRelease(Candidate, Needs315);

        await InstallAsync();

        InstalledVersion().Should().Be(Candidate);
        await pool.Received(1).EnsureAsync(TestPoolRows.DefaultPoolId, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pool_whose_installed_python_does_not_fit_refuses_an_install_and_an_update_with_its_own_text(bool update)
    {
        AddPool("latest");
        AddRelease(Candidate, NeedsLater);
        if (update)
        {
            AddInstalled(null);
        }

        PoolAnswersUnfit();

        var refused = await RefusedInstallAsync();

        refused.Reason.Should().Be(Unfit);
        refused.Message.Should().Be(PoolAnswer);
        db.PluginInstallations.AsNoTracking().Select(row => row.InstalledVersion).Should().Equal(update ? [Installed] : []);
    }

    [Fact]
    public async Task An_update_that_raises_the_python_is_refused_and_installs_after_the_setting_was_changed()
    {
        AddPool("3.14");
        AddInstalled(Needs314);
        AddRelease(Candidate, Needs315);

        var refused = await RefusedInstallAsync();

        refused.Reason.Should().Be(Unfit);
        InstalledVersion().Should().Be(Installed);

        PoolPythonSetting.Set(workloads, PoolApplication, "3.15");
        await InstallAsync();

        InstalledVersion().Should().Be(Candidate);
    }

    [Fact]
    public async Task An_automatic_update_that_raises_the_python_is_held_with_the_reason_until_the_setting_fits()
    {
        AddPool("3.14");
        AddInstalled(Needs314);
        AddRelease(Candidate, Needs315);
        Subscribe();

        await SweepAsync();
        await SweepAsync();

        InstalledVersion().Should().Be(Installed);
        var held = await SubscriptionAsync();
        held.PendingApprovalVersion.Should().Be(Candidate);
        held.PendingApprovalAnomalies.Should().ContainSingle().Which.Should().Match<PluginUpdateAnomalyDto>(anomaly =>
            anomaly.Code == Unfit && anomaly.Candidate!.StartsWith("The plugin 'acme-switch' 1.1.0 runs on Python 3.15. The pool 'main' has Python 3.14."));
        await HeldOnceAsync();
        db.PluginOperations.Should().BeEmpty("a held update starts no operation");

        PoolPythonSetting.Set(workloads, PoolApplication, "3.15");
        await SweepAsync();

        InstalledVersion().Should().Be(Candidate);
        (await SubscriptionAsync()).PendingApprovalVersion.Should().BeNull();
    }

    [Fact]
    public async Task An_automatic_update_the_pool_refuses_for_its_installed_python_is_held_until_the_pool_accepts_it()
    {
        AddPool("latest");
        AddInstalled(null);
        AddRelease(Candidate, NeedsLater);
        Subscribe();
        PoolAnswersUnfit();

        await SweepAsync();
        await SweepAsync();

        InstalledVersion().Should().Be(Installed);
        (await SubscriptionAsync()).PendingApprovalAnomalies.Should().ContainSingle().Which.Should().Match<PluginUpdateAnomalyDto>(anomaly =>
            anomaly.Code == Unfit && anomaly.Candidate == PoolAnswer);
        await HeldOnceAsync();

        pool.EnsureAsync(default!, default!, default).ReturnsForAnyArgs(Task.CompletedTask);
        await SweepAsync();

        InstalledVersion().Should().Be(Candidate);
        (await SubscriptionAsync()).PendingApprovalVersion.Should().BeNull();
    }

    [Theory]
    [InlineData("""{"versions":["3.14","3.15"]}""", "Python 3.14, 3.15")]
    [InlineData(NeedsLater, "Python 3.16 or later")]
    public async Task A_version_says_which_python_it_needs(string python, string needed)
    {
        AddPool("latest");
        AddRelease(Candidate, python);

        (await ReleaseAsync(Candidate)).Python!.Needed.Should().Be(needed);
    }

    [Fact]
    public async Task A_version_that_needs_no_python_says_nothing_about_it_and_reads_no_pool()
    {
        AddPool("none");
        AddRelease(Candidate, null);

        (await ReleaseAsync(Candidate)).Python.Should().BeNull();
        await workloads.DidNotReceiveWithAnyArgs().ListByPluginInstanceAsync(default, default);
    }

    [Fact]
    public async Task A_version_names_the_pools_that_do_not_fit_and_can_be_installed_while_one_fits()
    {
        AddPool("3.14");
        AddPoolBeside("newer", "3.15");
        db.PluginPools.Add(new PluginPool("by-hand", "By hand", "hash", DateTimeOffset.UnixEpoch));
        db.SaveChanges();
        AddRelease(Candidate, Needs315);

        var python = (await ReleaseAsync(Candidate)).Python!;

        python.UnfitPools.Should().ContainSingle().Which.Should().Match<PluginPoolPythonRefusalDto>(unfit =>
            unfit.PoolId == "main" && unfit.Reason.Contains("The pool 'main' has Python 3.14. Choose Python 3.15"));
        python.Refusal.Should().BeNull();
    }

    [Fact]
    public async Task A_version_no_pool_fits_says_what_to_choose()
    {
        AddPool("none");
        AddPoolBeside("newer", "3.14");
        AddRelease(Candidate, """{"versions":["3.13","3.15"]}""");

        var python = (await ReleaseAsync(Candidate)).Python!;

        python.UnfitPools.Select(unfit => unfit.PoolId).Should().Equal("main", "newer");
        python.Refusal.Should().Be("No pool has a Python this version runs on. Choose Python 3.13 or 3.15 in the settings of a pool.");
    }

    [Fact]
    public async Task A_version_of_an_installed_plugin_is_judged_by_the_pool_the_plugin_runs_in()
    {
        AddPool("3.14");
        AddPoolBeside("newer", "3.15");
        AddInstalled(Needs314);
        AddRelease(Candidate, Needs315);

        (await ReleaseAsync(Candidate)).Python!.Refusal.Should().StartWith("The plugin 'acme-switch' 1.1.0 runs on Python 3.15. The pool 'main' has Python 3.14.");
        (await ReleaseAsync(Installed)).Python!.Refusal.Should().BeNull();
    }

    [Fact]
    public async Task The_list_of_versions_reads_each_pool_once()
    {
        AddPool("3.14");
        AddPoolBeside("newer", "3.15");
        AddRelease(Installed, Needs314);
        AddRelease(Candidate, Needs315);

        await Service().ListReleasesAsync(actor, repository);

        await workloads.Received(1).ListByPluginInstanceAsync(PoolApplication, Arg.Any<CancellationToken>());
        await workloads.Received(1).ListByPluginInstanceAsync(OtherApplication, Arg.Any<CancellationToken>());
    }

    private async Task<PluginRepositoryReleaseDto> ReleaseAsync(string version) =>
        (await Service().ListReleasesAsync(actor, repository)).Single(release => release.Version == version);

    private void AddPoolBeside(string poolId, string setting)
    {
        db.PluginPools.Add(PluginPool.ForApplication(poolId, poolId, "hash", "protected", OtherApplication, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
        PoolPythonSetting.Set(workloads, OtherApplication, setting);
    }

    private Task HeldOnceAsync() => audit.Received(1).WriteAsync(
        Arg.Is<AuditEntry>(entry => entry.Action == "plugin.autoupdate.blocked"), Arg.Any<CancellationToken>());

    private void PoolAnswersUnfit() => pool.EnsureAsync(default!, default!, default)
        .ReturnsForAnyArgs(Task.FromException(new PooledPluginCallException(PluginCallCodes.PythonUnfit, PoolAnswer)));

    private void AddPool(string? setting)
    {
        var main = PluginPool.ForApplication("main", "Main", "hash", "protected", PoolApplication, DateTimeOffset.UnixEpoch);
        main.MakeDefault();
        db.PluginPools.Add(main);
        db.SaveChanges();
        PoolPythonSetting.Set(workloads, PoolApplication, setting);
    }

    private void AddRelease(string version, string? python)
    {
        var package = new NativePackage { Version = version, Python = python }.Built();
        var layer = package.Layer();
        var digest = NativePackage.Hash(layer);
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repository, version, DateTimeOffset.UnixEpoch, package.Manifest(), $"{Repository}:{version}", digest,
            isYanked: false, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
        oci.PullBlobAsync(Arg.Any<string>(), $"sha256:{digest}", Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>()).Returns(layer);
    }

    private void AddInstalled(string? python)
    {
        AddRelease(Installed, python);
        db.PluginInstallations.Add(new PluginInstallation(repository, NativePackage.TypeId, Installed, actor, DateTimeOffset.UnixEpoch));
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(NativePackage.TypeId, "main", DateTimeOffset.UnixEpoch));
        db.PluginGrants.Add(new PluginGrant(repository, NativePackage.TypeId, [], [], [], DateTimeOffset.UnixEpoch, installedVersion: Installed));
        db.SaveChanges();
    }

    private void Subscribe()
    {
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), NativePackage.TypeId, repository, Installed, PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private string InstalledVersion() => db.PluginInstallations.AsNoTracking().Single().InstalledVersion;

    private Task InstallAsync() => Service().InstallAsync(actor, repository, new InstallPluginFromRepositoryRequest(
        Candidate, "Acme", AcknowledgedAnomalies: [PluginAnomalyCodes.UnsignedInstall]));

    private async Task<PluginInstallFailedException> RefusedInstallAsync() =>
        (await this.Awaiting(test => test.InstallAsync()).Should().ThrowAsync<PluginInstallFailedException>()).Which;

    private Task SweepAsync() => Service().ProcessAutoUpdateSubscriptionsAsync(repository, CancellationToken.None);

    private async Task<AutoUpdateSubscriptionDto> SubscriptionAsync() =>
        PluginMarketplaceService.ToDto(await db.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync());

    private PluginRepositoryService Service()
    {
        var options = Options.Create(new PluginsOptions { RequireSignature = false });
        var hosts = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = [OciHost] }));
        var http = Substitute.For<IHttpClientFactory>();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            Substitute.For<IAuthorizationService>(),
            audit,
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            options,
            clock,
            new GitHubPluginProvider(http, options, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(http, hosts, options, NullLogger<GitLabPluginProvider>.Instance),
            oci,
            Substitute.For<IRepositoryCredentialStore>(),
            hosts,
            Substitute.For<IPluginTypeView>(),
            TestPluginRegistry.Of(),
            new PooledPartsDescriber(TestTypeRegistry.Create(), NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            workloads,
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(DataProtectionProvider.Create("test")),
            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new RejectedOciTagMemo(),
            operations: new StoredPluginOperations(db),
            poolCheck: TestPoolChecks.Over(pool),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            repositorySyncs: Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(),
            indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(),
            providerSwitchGate: Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(),
            capabilities: DeploymentCapabilities.All);
    }
}
