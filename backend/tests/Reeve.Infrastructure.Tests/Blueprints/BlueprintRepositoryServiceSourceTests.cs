using System.Net;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintRepositoryServiceSourceTests : IDisposable
{
    private const string Content = """{"name":"x","definitionJson":"{\"nodes\":[],\"connections\":[]}"}""";

    private readonly string databaseName = Guid.NewGuid().ToString();
    private readonly List<ReeveDbContext> contexts = [];
    private readonly ReeveDbContext db;
    private readonly IObjectStorageProvider storage = TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend());
    private readonly RecordingHandler handler = new();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();

    public BlueprintRepositoryServiceSourceTests() => db = NewContext();

    public void Dispose()
    {
        foreach (var context in contexts)
            context.Dispose();
    }

    private ReeveDbContext NewContext()
    {
        var context = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
        contexts.Add(context);
        return context;
    }

    private BlueprintRepositoryService CreateService(ReeveDbContext context)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        return new(
            db: context, workflowDb: null!, modelRevalidator: null!, workflowTransaction: null!, workflowService: null!,
            draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: audit,
            clock: clock, httpClientFactory: factory,
            bindingValidator: null!, options: Options.Create(new BlueprintsOptions()), objectStorageProvider: storage,
            authorizationService: null!, hostPolicy: new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["gitlab.example.org", "git.example.com"] })),
            credentialStore: null!, ssrfGuard: null!,
            blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(),
            scopeFactory: BlueprintUnitOfWorkScopes.Serving(() => CreateService(NewContext())),
            changeLog: Substitute.For<Reeve.Cluster.IChangeLog>(),
            indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(),
            capabilities: DeploymentCapabilities.All, blockRegistry: null!,
            syncLocks: Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            marketplaceOptions: Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<BlueprintRepositoryService>.Instance);
    }

    private async Task<BlueprintRepository> SeedAsync(string url, string path = "/", string? rawUrlTemplate = null, string branch = "main")
    {
        var repo = new BlueprintRepository(
            Guid.NewGuid(), "source", url, branch, path, rawUrlTemplate, true, BlueprintTrustLevel.Verified,
            Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.BlueprintRepositories.Add(repo);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return repo;
    }

    private async Task<BlueprintRepository> SyncAsync(BlueprintRepository repo)
    {
        await CreateService(db).SyncRepositoryAsync(Guid.NewGuid(), repo.Id);
        return await db.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == repo.Id);
    }

    private static string Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    [Fact]
    public async Task A_github_repository_resolves_its_commit_through_the_api_and_reads_raw_files_at_that_branch()
    {
        var repo = await SeedAsync("https://github.com/acme/bp", branch: "stable");

        var synced = await SyncAsync(repo);

        handler.Requests.Should().Equal(
            "https://api.github.com/repos/acme/bp/commits/stable",
            "https://raw.githubusercontent.com/acme/bp/stable/reeve-blueprints.json",
            "https://raw.githubusercontent.com/acme/bp/stable/kept.json");
        handler.ShaRequestHeaders.Should().Contain("Accept: application/vnd.github.sha");
        handler.ShaRequestHeaders.Should().Contain(h => h.StartsWith("User-Agent: ", StringComparison.Ordinal));
        synced.LastCommitSha.Should().Be("github-sha");
        synced.LastSyncStatus.Should().Be(BlueprintSyncStatus.Success);
    }

    [Fact]
    public async Task A_github_repository_whose_commit_did_not_move_reads_nothing_more()
    {
        var repo = await SeedAsync("https://github.com/acme/bp");
        await SyncAsync(repo);
        handler.Requests.Clear();

        var synced = await SyncAsync(repo);

        handler.Requests.Should().Equal("https://api.github.com/repos/acme/bp/commits/main");
        synced.LastCommitSha.Should().Be("github-sha");
    }

    [Fact]
    public async Task A_gitlab_com_repository_resolves_its_commit_through_the_api_and_reads_raw_files_under_its_path()
    {
        var repo = await SeedAsync("https://gitlab.com/acme/bp", path: "/catalog/");

        var synced = await SyncAsync(repo);

        handler.Requests.Should().Equal(
            "https://gitlab.com/api/v4/projects/acme%2Fbp/repository/commits/main",
            "https://gitlab.com/acme/bp/-/raw/main/catalog/reeve-blueprints.json",
            "https://gitlab.com/acme/bp/-/raw/main/kept.json");
        synced.LastCommitSha.Should().Be("gitlab-sha");
    }

    [Fact]
    public async Task A_self_hosted_gitlab_repository_reads_files_through_the_files_api()
    {
        var repo = await SeedAsync("https://gitlab.example.org/acme/bp");

        var synced = await SyncAsync(repo);

        handler.Requests.Should().Equal(
            "https://gitlab.example.org/api/v4/projects/acme%2Fbp/repository/commits/main",
            "https://gitlab.example.org/api/v4/projects/acme%2Fbp/repository/files/reeve-blueprints.json/raw?ref=main",
            "https://gitlab.example.org/api/v4/projects/acme%2Fbp/repository/files/kept.json/raw?ref=main");
        synced.LastCommitSha.Should().Be("gitlab-sha");
    }

    [Fact]
    public async Task A_templated_repository_hashes_its_manifest_as_the_revision_and_fills_branch_and_path_into_the_template()
    {
        var repo = await SeedAsync(
            "https://git.example.com/acme/bp", path: "/catalog/", rawUrlTemplate: "https://git.example.com/raw/{branch}/{path}");

        var synced = await SyncAsync(repo);

        handler.Requests.Should().Equal(
            "https://git.example.com/raw/main/catalog/reeve-blueprints.json",
            "https://git.example.com/raw/main/catalog/reeve-blueprints.json",
            "https://git.example.com/raw/main/kept.json");
        synced.LastCommitSha.Should().Be("content:" + Sha256(handler.Manifest));
    }

    [Fact]
    public async Task Sync_refuses_an_existing_revision_host_outside_repository_policy()
    {
        var repo = await SeedAsync("https://gitlab.other.example/acme/bp",
            rawUrlTemplate: "https://git.example.com/raw/{branch}/{path}");

        (await FluentActions.Awaiting(() => SyncAsync(repo))
            .Should().ThrowAsync<Reeve.Application.Blueprints.InvalidBlueprintRepositoryUrlException>())
            .Which.Reason.Should().Be(BlueprintRepositorySource.HostNotAllowedReason);
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_repository_on_an_unknown_host_without_a_template_reads_its_url()
    {
        var repo = await SeedAsync("https://git.example.com/acme/bp");

        await SyncAsync(repo);

        handler.Requests.Should().Equal(
            "https://git.example.com/acme/bp",
            "https://git.example.com/acme/bp",
            "https://git.example.com/acme/bp");
    }

    [Theory]
    [InlineData("sha256:{0}", false)]
    [InlineData("SHA256:{0}", false)]
    [InlineData("{0}", false)]
    [InlineData("sha256:0000", true)]
    public async Task A_blueprint_whose_content_does_not_match_its_checksum_is_cached_as_tampered(string checksum, bool tampered)
    {
        handler.Checksum = string.Format(System.Globalization.CultureInfo.InvariantCulture, checksum, Sha256(Content).ToUpperInvariant());
        var repo = await SeedAsync(
            "https://git.example.com/acme/bp", rawUrlTemplate: "https://git.example.com/raw/{branch}/{path}");

        await SyncAsync(repo);

        (await db.BlueprintCacheEntries.AsNoTracking().SingleAsync(e => e.RepositoryId == repo.Id)).IsTampered.Should().Be(tampered);
    }

    [Fact]
    public async Task A_failed_sync_is_recorded_on_the_repository_and_audited_with_the_error()
    {
        handler.FailManifest = true;
        var repo = await SeedAsync("https://github.com/acme/bp");
        var actor = Guid.NewGuid();

        var failure = (await FluentActions.Awaiting(() => CreateService(db).SyncRepositoryAsync(actor, repo.Id))
            .Should().ThrowAsync<HttpRequestException>()).Which;

        var stored = await db.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == repo.Id);
        stored.LastSyncStatus.Should().Be(BlueprintSyncStatus.Error);
        stored.LastSyncError.Should().Be(failure.Message);
        var entry = (AuditEntry)audit.ReceivedCalls().Single().GetArguments()[0]!;
        entry.ActorUserId.Should().Be(actor);
        entry.Action.Should().Be("blueprint_repository.synced");
        entry.EntityType.Should().Be("BlueprintRepository");
        entry.EntityId.Should().Be(repo.Id);
        System.Text.Json.JsonSerializer.Serialize(entry.Metadata).Should().Be(
            $$"""{"Name":"source","LastSyncStatus":1,"LastCommitSha":null,"LastSyncError":{{System.Text.Json.JsonSerializer.Serialize(failure.Message)}}}""");
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public bool FailManifest { get; set; }

        public List<string> Requests { get; } = [];

        public List<string> ShaRequestHeaders { get; } = [];

        public string Checksum { get; set; } = "sha256:x";

        public string Manifest =>
            $$"""{"schemaVersion":1,"blueprints":[{"id":"kept","name":"Kept","version":"1.0.0","file":"/kept.json","checksum":"{{Checksum}}"}]}""";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.OriginalString;
            Requests.Add(url);
            string body;
            if (url.StartsWith("https://api.github.com/", StringComparison.Ordinal))
            {
                ShaRequestHeaders.AddRange(request.Headers.Select(h => $"{h.Key}: {string.Join(",", h.Value)}"));
                body = "github-sha";
            }
            else if (url.Contains("/repository/commits/", StringComparison.Ordinal))
                body = """{"id":"gitlab-sha"}""";
            else if (FailManifest && url.Contains("reeve-blueprints.json", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            else if (url.Contains("reeve-blueprints.json", StringComparison.Ordinal) || url == "https://git.example.com/acme/bp")
                body = Manifest;
            else
                body = Content;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
