using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSec.Cryptography;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class TrustedSigningKeyServiceTests : IDisposable
{
    private const string DllAssetName = "ReevePluginThing.dll";
    private const string Version = "1.4.0";

    private static readonly SignatureAlgorithm Ed25519 = SignatureAlgorithm.Ed25519;

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private static readonly DateTimeOffset Now = new(2026, 7, 31, 12, 0, 0, TimeSpan.Zero);

    private readonly string dbName = Guid.NewGuid().ToString();
    private readonly ReeveDbContext db;
    private readonly ITrustedKeysRevalidationLedger ledger = Substitute.For<ITrustedKeysRevalidationLedger>();
    private readonly Reeve.Infrastructure.Tests.Cluster.FakeClusterBus bus = new();
    private readonly Reeve.Infrastructure.Tests.Cluster.Units.CountingTime time = new();
    private readonly ITrustedKeysRevalidationSignal signal;
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly string pluginsRoot;
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Key signingKey;
    private readonly string publicKeyBase64;
    private readonly string otherPublicKeyBase64;

    public TrustedSigningKeyServiceTests()
    {
        signal = new TrustedKeysRevalidationSignal(time, bus);
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

        pluginsRoot = Path.Combine(Path.GetTempPath(), $"reeve-trusted-{Guid.NewGuid():N}");

        signingKey = Key.Create(Ed25519, new KeyCreationParameters
        {
            ExportPolicy = KeyExportPolicies.AllowPlaintextExport,
        });
        publicKeyBase64 = Convert.ToBase64String(signingKey.PublicKey.Export(KeyBlobFormat.RawPublicKey));

        using var other = Key.Create(Ed25519, new KeyCreationParameters
        {
            ExportPolicy = KeyExportPolicies.AllowPlaintextExport,
        });
        otherPublicKeyBase64 = Convert.ToBase64String(other.PublicKey.Export(KeyBlobFormat.RawPublicKey));
    }

    public void Dispose()
    {
        signingKey.Dispose();
        db.Dispose();
        try { Directory.Delete(pluginsRoot, recursive: true); } catch (IOException) { }
    }

    private Guid SeedRepositoryWithInstalledPlugin(
        string pluginTypeId,
        string? repositoryKey = null,
        SignatureStatus recordedStatus = SignatureStatus.Unsigned)
    {
        var repoId = Guid.NewGuid();
        var versionDir = Path.Combine(pluginsRoot, repoId.ToString("D"), Version);
        Directory.CreateDirectory(versionDir);

        var dllBytes = Encoding.UTF8.GetBytes($"payload for {pluginTypeId}");
        File.WriteAllBytes(Path.Combine(versionDir, DllAssetName), dllBytes);

        var dllSha256 = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();
        var signature = Convert.ToBase64String(Ed25519.Sign(signingKey, Encoding.UTF8.GetBytes(dllSha256)));

        var repo = new PluginRepository(repoId, $"registry.example/{pluginTypeId}", pluginTypeId, null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch);
        if (repositoryKey != null) repo.SetSigningKey(repositoryKey, "reeve");
        db.PluginRepositories.Add(repo);

        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, Version,
            DateTimeOffset.UnixEpoch,
            $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}", "version": "{{Version}}", "displayName": "{{pluginTypeId}}",
              "dllAssetName": "{{DllAssetName}}", "sha256": "{{dllSha256}}",
              "signature": "{{signature}}", "signedBy": "reeve", "capabilities": []
            }
            """,
            $"registry.example/{pluginTypeId}:{Version}", new string('a', 64), false, DateTimeOffset.UnixEpoch));

        var installation = new PluginInstallation(repoId, pluginTypeId, Version, actorId, DateTimeOffset.UnixEpoch);
        installation.SetSignature(
            recordedStatus, recordedStatus == SignatureStatus.Verified ? repositoryKey : null);
        db.PluginInstallations.Add(installation);

        db.SaveChanges();
        return repoId;
    }

    private async Task<SignatureStatus> StatusOfAsync(string pluginTypeId) =>
        (await db.PluginInstallations.AsNoTracking().SingleAsync(i => i.PluginTypeId == pluginTypeId)).SignatureStatus;

    private PluginRepositoryService CreateService(
        bool managed = false, Exception? permissionFailure = null, ITrustedKeysSource? source = null, ITrustedKeysRevalidationSignal? wake = null)
    {
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(permissionFailure is null ? Task.CompletedTask : Task.FromException(permissionFailure));
        var pluginsOptions = Options.Create(new PluginsOptions { CustomPluginsDirectory = pluginsRoot });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions()));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();

        return new PluginRepositoryService(
            db, source ?? new DbTrustedKeysSource(db), new TrustedKeysFeature(managed),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db), authz, audit,
            Substitute.For<IPluginInstanceManager>(),
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(db, new EphemeralDataProtectionProvider(),
                NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions, new FixedClock(Now),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>(),
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IWasmHotInstaller>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new PluginLoader(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginLoader>.Instance,
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
                Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>())),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            typeActivationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: wake ?? signal,
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private async Task SettleAsync()
    {
        var source = Substitute.For<ITrustedKeysSource>();
        source.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => TrustedKeysConfigLoader.LoadAsync(db));
        using var provider = new ServiceCollection()
            .AddSingleton<IInstalledSignatureRevalidator>(CreateService())
            .BuildServiceProvider();
        var job = new TrustedKeysRevalidationJob(
            provider.GetRequiredService<IServiceScopeFactory>(), source, ledger, signal, TimeProvider.System,
            NullLogger<TrustedKeysRevalidationJob>.Instance);

        await job.RunOnceAsync(new TestOwnedContext(TrustedKeysRevalidationJob.Key), default);
    }

    private async Task<TrustedSigningKeyDto> TrustAsync(string key, string? note = null)
    {
        var trusted = await CreateService().TrustSigningKeyAsync(actorId, new TrustSigningKeyRequest(key, "reeve", note), default);
        await SettleAsync();
        return trusted;
    }

    private async Task RevokeAsync(Guid trustedKeyId)
    {
        await CreateService().RevokeTrustedSigningKeyAsync(actorId, trustedKeyId, default);
        await SettleAsync();
    }

    [Fact]
    public async Task Trusting_a_key_once_verifies_every_repository_signed_with_it()
    {
        SeedRepositoryWithInstalledPlugin("alpha");
        SeedRepositoryWithInstalledPlugin("beta");

        await TrustAsync(publicKeyBase64);

        (await StatusOfAsync("alpha")).Should().Be(SignatureStatus.Verified);
        (await StatusOfAsync("beta")).Should().Be(SignatureStatus.Verified,
            "trusting the publisher is one decision — the per-repository key made the operator repeat "
            + "it for every repository, which is the defect this list replaces");
    }

    private sealed class MemoryLedger : ITrustedKeysRevalidationLedger
    {
        private string? recorded;

        public string? Recorded => Volatile.Read(ref recorded);

        public Task<bool> HoldsAsync(TrustedKeysConfig config, CancellationToken cancellationToken) =>
            Task.FromResult(string.Equals(Recorded, ManagedTrustedKeys.Digest(config), StringComparison.Ordinal));

        public Task RecordAsync(TrustedKeysConfig config, CancellationToken cancellationToken)
        {
            Volatile.Write(ref recorded, ManagedTrustedKeys.Digest(config));
            return Task.CompletedTask;
        }
    }

    private sealed class GatedRevalidator(IInstalledSignatureRevalidator inner) : IInstalledSignatureRevalidator
    {
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public bool Gated { get; set; }

        public Task Started => started.Task;

        public void Release() => release.TrySetResult();

        public async Task<int> RevalidateAsync(TrustedKeysConfig trusted, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            if (Gated)
            {
                Gated = false;
                started.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }

            return await inner.RevalidateAsync(trusted, cancellationToken);
        }
    }

    private async Task<(Reeve.Infrastructure.Tests.Cluster.Units.OwnedJobRun<TrustedKeysRevalidationJob> Run, MemoryLedger Ledger, GatedRevalidator Revalidator)>
        StartJobAsync()
    {
        var source = Substitute.For<ITrustedKeysSource>();
        source.ReadAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await using var reader = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase(dbName).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
            return await TrustedKeysConfigLoader.LoadAsync(reader);
        });
        var revalidator = new GatedRevalidator(CreateService());
        var memory = new MemoryLedger();
        var provider = new ServiceCollection().AddSingleton<IInstalledSignatureRevalidator>(revalidator).BuildServiceProvider();
        var job = new TrustedKeysRevalidationJob(
            provider.GetRequiredService<IServiceScopeFactory>(), source, memory, signal, time, NullLogger<TrustedKeysRevalidationJob>.Instance);
        var run = new Reeve.Infrastructure.Tests.Cluster.Units.OwnedJobRun<TrustedKeysRevalidationJob>(job, time, TrustedKeysRevalidationJob.Key);
        await Reeve.Infrastructure.Tests.Cluster.Units.CountingTime.UntilAsync(
            () => memory.Recorded is not null && time.Timers == 1, "the first pass after the tenure started ran");
        return (run, memory, revalidator);
    }

    [Fact]
    public async Task A_write_through_the_api_is_revalidated_exactly_once_by_the_job_and_the_recorded_hash_is_that_of_the_list()
    {
        SeedRepositoryWithInstalledPlugin("alpha");
        var (run, ledger, revalidator) = await StartJobAsync();
        var before = revalidator.Calls;

        await CreateService().TrustSigningKeyAsync(actorId, new TrustSigningKeyRequest(publicKeyBase64, "reeve", null), default);
        await Reeve.Infrastructure.Tests.Cluster.Units.CountingTime.UntilAsync(
            () => time.Timers == 2, "the write woke the job and the loop waits again");

        revalidator.Calls.Should().Be(before + 1, "the write revalidated nothing inline and the job revalidated once");
        (await StatusOfAsync("alpha")).Should().Be(SignatureStatus.Verified);
        ledger.Recorded.Should().Be(ManagedTrustedKeys.Digest(await TrustedKeysConfigLoader.LoadAsync(db)));
        bus.Published.Should().ContainSingle(sent => sent.Channel == ClusterChannels.TrustedKeysRevalidationRequested);
        await run.LoseAsync();
    }

    [Fact]
    public async Task Two_quick_writes_end_with_the_verdicts_and_the_hash_of_the_last_list()
    {
        SeedRepositoryWithInstalledPlugin("alpha");
        var (run, ledger, revalidator) = await StartJobAsync();
        revalidator.Gated = true;

        var trusted = await CreateService().TrustSigningKeyAsync(actorId, new TrustSigningKeyRequest(publicKeyBase64, "reeve", null), default);
        await revalidator.Started.WaitAsync(TimeSpan.FromSeconds(30));
        await CreateService().RevokeTrustedSigningKeyAsync(actorId, trusted.Id, default);
        revalidator.Release();
        await Reeve.Infrastructure.Tests.Cluster.Units.CountingTime.UntilAsync(
            () => time.Timers == 3, "the pass for the first list and the pass for the last list both finished");

        (await StatusOfAsync("alpha")).Should().Be(SignatureStatus.Unsigned, "the last list revokes the key");
        ledger.Recorded.Should().Be(ManagedTrustedKeys.Digest(await TrustedKeysConfigLoader.LoadAsync(db)));
        await run.LoseAsync();
    }

    [Fact]
    public async Task A_failure_to_wake_the_job_does_not_fail_the_write_and_the_audit_entry_exists()
    {
        var wake = Substitute.For<ITrustedKeysRevalidationSignal>();
        wake.When(s => s.Request()).Do(_ => throw new InvalidOperationException("bus down"));

        var trusted = await CreateService(wake: wake).TrustSigningKeyAsync(
            actorId, new TrustSigningKeyRequest(publicKeyBase64, "reeve", null), default);
        await CreateService(wake: wake).RevokeTrustedSigningKeyAsync(actorId, trusted.Id, default);

        await audit.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "plugin.signing_key.trusted"), Arg.Any<CancellationToken>());
        await audit.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "plugin.signing_key.revoked"), Arg.Any<CancellationToken>());
        (await db.TrustedSigningKeys.SingleAsync()).IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task A_repository_added_after_the_trust_decision_is_already_covered()
    {
        await TrustAsync(publicKeyBase64);

        SeedRepositoryWithInstalledPlugin("gamma");
        var repos = await db.PluginRepositories.AsNoTracking().ToListAsync();
        var candidates = PluginSigningKeyResolver.ResolveForRepository(
            repos.Single(r => r.Slug.EndsWith("gamma", StringComparison.Ordinal)), await TrustedKeysConfigLoader.LoadAsync(db));

        candidates.Should().ContainSingle()
            .Which.PublicKeyEd25519.Should().Be(publicKeyBase64,
                "a key trusted globally applies to repositories that did not exist when it was trusted");
    }

    [Fact]
    public async Task An_untrusted_key_verifies_nothing()
    {
        SeedRepositoryWithInstalledPlugin("alpha");

        await TrustAsync(otherPublicKeyBase64);

        (await StatusOfAsync("alpha")).Should().Be(SignatureStatus.VerificationFailed,
            "a key is offered as a candidate and fails — silently reporting Unsigned would hide that "
            + "the operator trusted the wrong publisher");
    }

    [Fact]
    public async Task Revoking_a_key_walks_its_installations_back_to_Unsigned()
    {
        SeedRepositoryWithInstalledPlugin("alpha");
        var trusted = await TrustAsync(publicKeyBase64);
        (await StatusOfAsync("alpha")).Should().Be(SignatureStatus.Verified);

        await RevokeAsync(trusted.Id);

        (await StatusOfAsync("alpha")).Should().Be(SignatureStatus.Unsigned);
    }

    [Fact]
    public async Task Revoking_records_who_withdrew_trust_without_destroying_who_granted_it()
    {
        var granter = actorId;
        var trusted = await TrustAsync(publicKeyBase64);
        var revoker = Guid.NewGuid();

        var result = await CreateService().RevokeTrustedSigningKeyAsync(revoker, trusted.Id, default);

        result.IsActive.Should().BeFalse();
        result.RevokedByUserId.Should().Be(revoker);
        result.TrustedByUserId.Should().Be(granter,
            "the list exists to answer 'who admitted this key'; revoking must not erase the answer");
    }

    [Fact]
    public async Task A_revoked_key_is_still_listed_so_the_history_survives()
    {
        var trusted = await TrustAsync(publicKeyBase64);
        await RevokeAsync(trusted.Id);

        var listed = await CreateService().ListTrustedSigningKeysAsync(actorId, default);

        listed.Should().ContainSingle().Which.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task Trusting_the_same_key_twice_keeps_one_row()
    {
        await TrustAsync(publicKeyBase64);
        await TrustAsync(publicKeyBase64);

        (await CreateService().ListTrustedSigningKeysAsync(actorId, default)).Should().ContainSingle(
            "a partial unique index enforces this in Postgres; the service must not rely on the DB to "
            + "surface it as a 500");
    }

    [Fact]
    public async Task Trusting_a_revoked_key_again_reinstates_it_under_the_new_operator()
    {
        var trusted = await TrustAsync(publicKeyBase64);
        await RevokeAsync(trusted.Id);
        var reinstater = Guid.NewGuid();

        var result = await CreateService().TrustSigningKeyAsync(
            reinstater, new TrustSigningKeyRequest(publicKeyBase64, "reeve", null), default);

        result.Id.Should().Be(trusted.Id, "the row is reinstated, not duplicated");
        result.IsActive.Should().BeTrue();
        result.TrustedByUserId.Should().Be(reinstater,
            "whoever put the key back in force is the accountable party for that decision");
    }

    [Fact]
    public async Task Trusting_a_second_key_does_not_invalidate_releases_signed_with_the_first()
    {
        SeedRepositoryWithInstalledPlugin("alpha");
        await TrustAsync(publicKeyBase64);

        await TrustAsync(otherPublicKeyBase64);

        (await StatusOfAsync("alpha")).Should().Be(SignatureStatus.Verified,
            "with one key slot, rotation was destructive; a list makes it an append");
    }

    [Fact]
    public async Task A_repository_key_excludes_the_trusted_list_rather_than_merely_outranking_it()
    {
        var repoId = SeedRepositoryWithInstalledPlugin("alpha", repositoryKey: otherPublicKeyBase64);
        await TrustAsync(publicKeyBase64);

        var repo = await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == repoId);
        var candidates = PluginSigningKeyResolver.ResolveForRepository(repo, await TrustedKeysConfigLoader.LoadAsync(db));

        candidates.Should().ContainSingle().Which.PublicKeyEd25519.Should().Be(otherPublicKeyBase64);
    }

    [Fact]
    public async Task A_pinned_repository_does_not_follow_a_globally_trusted_rotation()
    {
        SeedRepositoryWithInstalledPlugin("alpha", repositoryKey: otherPublicKeyBase64);

        await TrustAsync(publicKeyBase64);

        (await StatusOfAsync("alpha")).Should().Be(SignatureStatus.VerificationFailed,
            "the release is signed by the globally trusted key, but this repository was deliberately "
            + "narrowed to a different one");
    }

    [Fact]
    public async Task A_malformed_key_is_refused_rather_than_stored_as_a_dead_entry()
    {
        var act = async () => await TrustAsync("not-a-key");

        await act.Should().ThrowAsync<ArgumentException>();
        (await db.TrustedSigningKeys.AsNoTracking().ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Trust_records_who_and_when()
    {
        var result = await TrustAsync(publicKeyBase64, note: "fingerprint confirmed on the release page");

        result.TrustedByUserId.Should().Be(actorId);
        result.TrustedAtUtc.Should().Be(Now);
        result.Note.Should().Be("fingerprint confirmed on the release page");
        result.PublicKeyFingerprint.Should().Be(PluginSigningKeyFingerprint.Compute(publicKeyBase64));
    }

    [Fact]
    public async Task An_index_proposal_does_not_enter_the_trusted_list_by_itself()
    {
        var repoId = SeedRepositoryWithInstalledPlugin("alpha");
        var repo = await db.PluginRepositories.SingleAsync(r => r.Id == repoId);
        repo.SetProposedSigningKey(publicKeyBase64, "reeve", Guid.NewGuid(), Now);
        await db.SaveChangesAsync();

        (await CreateService().ListTrustedSigningKeysAsync(actorId, default)).Should().BeEmpty();
        PluginSigningKeyResolver.ResolveForRepository(repo, await TrustedKeysConfigLoader.LoadAsync(db)).Should().BeEmpty(
            "a proposal is an offer to the operator, never a grant");
    }

    [Fact]
    public async Task A_repository_reports_whether_its_proposed_key_is_already_trusted()
    {
        var repoId = SeedRepositoryWithInstalledPlugin("alpha");
        var repo = await db.PluginRepositories.SingleAsync(r => r.Id == repoId);
        repo.SetProposedSigningKey(publicKeyBase64, "reeve", Guid.NewGuid(), Now);
        await db.SaveChangesAsync();

        var before = (await CreateService().ListRepositoriesAsync(actorId, default)).Single();
        before.ProposedPublicKeyIsTrusted.Should().BeFalse();

        await TrustAsync(publicKeyBase64);

        var after = (await CreateService().ListRepositoriesAsync(actorId, default)).Single();
        after.ProposedPublicKeyIsTrusted.Should().BeTrue();
    }

    [Fact]
    public async Task A_repository_with_no_key_of_its_own_still_reports_the_global_list()
    {
        SeedRepositoryWithInstalledPlugin("alpha");

        (await CreateService().ListRepositoriesAsync(actorId, default)).Single()
            .ActiveTrustedKeyCount.Should().Be(0);

        await TrustAsync(publicKeyBase64);

        (await CreateService().ListRepositoriesAsync(actorId, default)).Single()
            .ActiveTrustedKeyCount.Should().Be(1);
    }

    [Fact]
    public async Task A_revoked_key_stops_counting_towards_what_can_verify()
    {
        SeedRepositoryWithInstalledPlugin("alpha");
        var trusted = await TrustAsync(publicKeyBase64);

        await RevokeAsync(trusted.Id);

        (await CreateService().ListRepositoriesAsync(actorId, default)).Single()
            .ActiveTrustedKeyCount.Should().Be(0);
    }

    [Fact]
    public async Task Trusting_requires_the_integrations_permission()
    {
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), PermissionCodes.IntegrationsManage, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException("integrations.manage")));

        var service = CreateServiceWith(authz);

        var act = async () => await service.TrustSigningKeyAsync(
            actorId, new TrustSigningKeyRequest(publicKeyBase64, null, null), default);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    private PluginRepositoryService CreateServiceWith(IAuthorizationService authz)
    {
        var pluginsOptions = Options.Create(new PluginsOptions { CustomPluginsDirectory = pluginsRoot });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions()));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db), authz, Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(db, new EphemeralDataProtectionProvider(),
                NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions, new FixedClock(Now),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>(),
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IWasmHotInstaller>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new PluginLoader(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginLoader>.Instance,
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
                Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>())),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            typeActivationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: signal,
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    [Fact]
    public async Task Trusting_and_revoking_a_managed_key_list_is_refused_after_the_permission_check()
    {
        var existing = await TrustAsync(publicKeyBase64);

        var trust = async () => await CreateService(managed: true).TrustSigningKeyAsync(
            actorId, new TrustSigningKeyRequest(otherPublicKeyBase64, "reeve", null), default);
        var revoke = async () => await CreateService(managed: true).RevokeTrustedSigningKeyAsync(actorId, existing.Id, default);

        await trust.Should().ThrowAsync<FeatureManagedException>();
        await revoke.Should().ThrowAsync<FeatureManagedException>();
        (await db.TrustedSigningKeys.AsNoTracking().ToListAsync()).Should().ContainSingle(k => k.IsActive);
    }

    [Fact]
    public async Task A_denied_caller_on_a_managed_key_list_gets_the_permission_error_and_not_feature_managed()
    {
        var existing = await TrustAsync(publicKeyBase64);
        var denied = new UnauthorizedAccessException("no integrations.manage");

        var trust = async () => await CreateService(managed: true, permissionFailure: denied).TrustSigningKeyAsync(
            actorId, new TrustSigningKeyRequest(otherPublicKeyBase64, "reeve", null), default);
        var revoke = async () => await CreateService(managed: true, permissionFailure: denied).RevokeTrustedSigningKeyAsync(actorId, existing.Id, default);

        await trust.Should().ThrowAsync<UnauthorizedAccessException>();
        await revoke.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task A_managed_list_shows_the_declared_keys_and_not_the_rows_it_ignores()
    {
        await TrustAsync(publicKeyBase64);
        var declared = new TrustedKeysConfig([new TrustedKeyEntry(otherPublicKeyBase64, "ops", "declared")], [publicKeyBase64]);

        var listing = await CreateService(managed: true, source: new FixedTrustedKeysSource(declared))
            .ListTrustedSigningKeysAsync(actorId, default);

        listing.Should().ContainSingle(k => k.IsActive && k.PublicKeyEd25519 == otherPublicKeyBase64 && k.SignedByIdentifier == "ops" && k.Note == "declared");
        listing.Should().ContainSingle(k => !k.IsActive && k.PublicKeyEd25519 == publicKeyBase64);
        listing.Should().HaveCount(2);
        listing.Select(k => k.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task The_key_the_model_seeds_is_listed_as_built_in_and_active()
    {
        await db.Database.EnsureCreatedAsync();

        var listed = await CreateService().ListTrustedSigningKeysAsync(actorId, default);

        var builtIn = listed.Should().ContainSingle().Subject;
        builtIn.PublicKeyEd25519.Should().Be(SeedIds.OfficialPublisherPublicKeyEd25519);
        builtIn.SignedByIdentifier.Should().Be(SeedIds.OfficialPublisherSignedBy);
        builtIn.IsActive.Should().BeTrue();
        builtIn.Source.Should().Be("builtin");
        builtIn.TrustedByUserId.Should().BeNull("no user made this decision; the host build did");
    }

    [Fact]
    public async Task Revoking_the_built_in_key_holds_and_records_the_operator()
    {
        await db.Database.EnsureCreatedAsync();

        await RevokeAsync(SeedIds.OfficialPublisherTrustedKeyId);

        var listed = (await CreateService().ListTrustedSigningKeysAsync(actorId, default)).Should().ContainSingle().Subject;
        listed.IsActive.Should().BeFalse();
        listed.RevokedByUserId.Should().Be(actorId);
        var loaded = await TrustedKeysConfigLoader.LoadAsync(db);
        loaded.Trusted.Should().BeEmpty();
        loaded.Revoked.Should().Equal(SeedIds.OfficialPublisherPublicKeyEd25519);
    }

    [Fact]
    public async Task Trusting_the_revoked_built_in_key_again_makes_it_the_operators_decision()
    {
        await db.Database.EnsureCreatedAsync();
        await RevokeAsync(SeedIds.OfficialPublisherTrustedKeyId);

        var result = await CreateService().TrustSigningKeyAsync(
            actorId, new TrustSigningKeyRequest(SeedIds.OfficialPublisherPublicKeyEd25519, "reeve", null), default);

        result.Id.Should().Be(SeedIds.OfficialPublisherTrustedKeyId);
        result.IsActive.Should().BeTrue();
        result.Source.Should().Be("db");
        result.TrustedByUserId.Should().Be(actorId);
    }

    [Fact]
    public async Task A_managed_list_that_does_not_declare_the_official_key_does_not_list_the_built_in_row()
    {
        await db.Database.EnsureCreatedAsync();
        var declared = new TrustedKeysConfig([new TrustedKeyEntry(otherPublicKeyBase64, "ops", null)], []);

        var listing = await CreateService(managed: true, source: new FixedTrustedKeysSource(declared))
            .ListTrustedSigningKeysAsync(actorId, default);

        listing.Should().ContainSingle().Which.PublicKeyEd25519.Should().Be(otherPublicKeyBase64);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_update_predicts_the_installed_releases_verifying_key_while_it_is_still_a_candidate(bool installedKeyIsSecond)
    {
        var repoId = SeedRepositoryWithInstalledPlugin("alpha");
        var (first, second) = installedKeyIsSecond
            ? (otherPublicKeyBase64, publicKeyBase64)
            : (publicKeyBase64, otherPublicKeyBase64);
        db.TrustedSigningKeys.Add(new TrustedSigningKey(Guid.NewGuid(), first, "reeve", actorId, DateTimeOffset.UnixEpoch, null));
        db.TrustedSigningKeys.Add(new TrustedSigningKey(Guid.NewGuid(), second, "reeve", actorId, Now, null));
        await db.SaveChangesAsync();

        var snapshot = await CreateService().BuildCandidateSnapshotForVersionAsync(
            repoId, Version, default, previousVerifyingKey: publicKeyBase64);

        snapshot!.SignatureStatus.Should().Be(SignatureStatus.Verified);
        snapshot.VerifyingPublicKeyEd25519.Should().Be(publicKeyBase64,
            "which trusted key signed a release is unknown until it is downloaded, so the prediction must not "
            + "invent a signing-key change from the list's order");
    }

    [Fact]
    public async Task An_update_predicts_no_key_whose_label_contradicts_the_releases_signer()
    {
        var repoId = SeedRepositoryWithInstalledPlugin("alpha");
        db.TrustedSigningKeys.Add(new TrustedSigningKey(Guid.NewGuid(), otherPublicKeyBase64, "someone-else", actorId, DateTimeOffset.UnixEpoch, null));
        await db.SaveChangesAsync();

        var snapshot = await CreateService().BuildCandidateSnapshotForVersionAsync(repoId, Version, default);

        snapshot!.SignatureStatus.Should().Be(SignatureStatus.Unsigned);
        snapshot.VerifyingPublicKeyEd25519.Should().BeNull();
    }

    [Fact]
    public async Task A_denied_caller_does_not_see_a_managed_list()
    {
        var denied = new UnauthorizedAccessException("no integrations.manage");

        var list = async () => await CreateService(managed: true, permissionFailure: denied, source: new FixedTrustedKeysSource(TrustedKeysConfig.Empty))
            .ListTrustedSigningKeysAsync(actorId, default);

        await list.Should().ThrowAsync<UnauthorizedAccessException>();
    }
}
