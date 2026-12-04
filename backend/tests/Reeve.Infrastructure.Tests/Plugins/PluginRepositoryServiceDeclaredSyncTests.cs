using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceDeclaredSyncTests : IDisposable
{
    private const string GitHubSlug = "acme/reeve-plugin-foo";
    private const string GitLabHost = "gitlab.example";
    private const string GitLabSlug = $"{GitLabHost}/acme/reeve-plugin-foo";
    private const string ManifestRoute = "/manifest/";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();

    public PluginRepositoryServiceDeclaredSyncTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
    }

    public void Dispose() => db.Dispose();

    private static string Manifest(string version, string? declared) => $$"""
    {
      "pluginTypeId": "acme-foo",
      "version": "{{version}}",
      "displayName": "Acme Foo",
      "dllAssetName": "AcmeFoo.dll",
      "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1"{{(declared is null ? "" : $",\n  \"declared\": {declared}")}}
    }
    """;

    private static string ReleaseList(PluginRepositoryProvider provider, IEnumerable<string> versions)
    {
        var releases = new JsonArray();
        foreach (var version in versions)
        {
            if (provider == PluginRepositoryProvider.GitHub)
            {
                releases.Add(new JsonObject
                {
                    ["tag_name"] = "v" + version,
                    ["published_at"] = "2026-01-02T10:30:00Z",
                    ["assets"] = new JsonArray(
                        new JsonObject { ["name"] = "reeve-plugin.json", ["url"] = "https://api.github.com/repos/" + GitHubSlug + ManifestRoute + version },
                        new JsonObject { ["name"] = "AcmeFoo.dll", ["url"] = "https://api.github.com/repos/" + GitHubSlug + "/dll/" + version }),
                });
            }
            else
            {
                releases.Add(new JsonObject
                {
                    ["tag_name"] = "v" + version,
                    ["released_at"] = "2026-01-02T10:30:00Z",
                    ["assets"] = new JsonObject
                    {
                        ["links"] = new JsonArray(
                            new JsonObject { ["name"] = "reeve-plugin.json", ["url"] = $"https://{GitLabHost}/acme/reeve-plugin-foo{ManifestRoute}{version}" },
                            new JsonObject { ["name"] = "AcmeFoo.dll", ["url"] = $"https://{GitLabHost}/acme/reeve-plugin-foo/dll/{version}" }),
                    },
                });
            }
        }

        return releases.ToJsonString();
    }

    private async Task<List<string>> SyncedVersionsAsync(PluginRepositoryProvider provider, IReadOnlyDictionary<string, string> manifests)
    {
        var slug = provider == PluginRepositoryProvider.GitHub ? GitHubSlug : GitLabSlug;
        db.PluginRepositories.Add(new PluginRepository(
            repoId, slug, "Acme Foo", null, true, provider, actorId, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var list = ReleaseList(provider, manifests.Keys);
        using var handler = new RoutingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var at = path.IndexOf(ManifestRoute, StringComparison.Ordinal);
            var body = at >= 0 ? manifests[path[(at + ManifestRoute.Length)..]] : list;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        });
        using var client = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://api.github.com/") };

        await CreateService(client).SyncInternalAsync(repoId, actorId, CancellationToken.None);

        db.ChangeTracker.Clear();
        return await db.PluginRepositoryReleases.AsNoTracking().Select(r => r.Version).OrderBy(v => v).ToListAsync();
    }

    [Theory]
    [InlineData(PluginRepositoryProvider.GitHub)]
    [InlineData(PluginRepositoryProvider.GitLab)]
    public async Task A_sync_skips_a_release_whose_declaration_has_a_problem(PluginRepositoryProvider provider)
    {
        var versions = await SyncedVersionsAsync(provider, new Dictionary<string, string>
        {
            ["1.0.0"] = Manifest("1.0.0", null),
            ["2.0.0"] = Manifest("2.0.0", """{ "schemaVersion": 1 }"""),
            ["3.0.0"] = Manifest("3.0.0", null),
        });

        versions.Should().Equal("1.0.0", "3.0.0");
        (await db.PluginRepositories.AsNoTracking().SingleAsync()).LastSyncError.Should().BeNull(
            "a skipped release is logged and never recorded on the repository");
    }

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private PluginRepositoryService CreateService(HttpClient client)
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [GitLabHost],
        }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        httpFactory.CreateClient(Arg.Any<string>()).Returns(_ => client);

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            auditWriter,
            Substitute.For<IPluginInstanceManager>(),
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            Substitute.For<IOciArtifactClient>(),
            Substitute.For<IRepositoryCredentialStore>(),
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
            rejectedOciTags: new RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }
}
