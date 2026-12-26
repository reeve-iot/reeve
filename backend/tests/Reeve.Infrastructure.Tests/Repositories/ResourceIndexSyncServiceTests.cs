using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class ResourceIndexSyncServiceTests : IDisposable
{
    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private sealed class RouteHandler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(route(request));
        }
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class RefuseAddedPluginRepositories : SaveChangesInterceptor
    {
        public bool Refusing { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Refusing && eventData.Context!.ChangeTracker.Entries<PluginRepository>().Any(e => e.State == EntityState.Added))
                throw new DbUpdateException("save", new Npgsql.PostgresException("value too long", "ERROR", "ERROR", "22001"));
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class RefuseAddedEntries(string? sqlState) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<ResourceIndexEntry>().Any(e => e.State == EntityState.Added))
                throw new DbUpdateException("save", sqlState is null ? null : new Npgsql.PostgresException("refused", "ERROR", "ERROR", sqlState));
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private readonly RefuseAddedPluginRepositories refusal = new();
    private readonly ReeveDbContext db;

    public ResourceIndexSyncServiceTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(refusal)
            .Options;
        db = new ReeveDbContext(options);
    }

    public void Dispose() => db.Dispose();

    private ResourceIndexSyncService Service(RouteHandler handler, IRepositoryCredentialStore? credentials = null, ReeveDbContext? context = null, Reeve.Application.Blueprints.IBlueprintRepositoryService? blueprintRepos = null, Reeve.Application.Widgets.IWidgetRepositoryService? widgetRepos = null, Reeve.Infrastructure.Plugins.IActivePluginUpdates? activeUpdates = null, Reeve.Application.Plugins.IPluginRepositoryService? pluginRepos = null)
    {
        var factory = new SingleClientFactory(new HttpClient(handler));
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions()));
        var credStore = credentials ?? Substitute.For<IRepositoryCredentialStore>();
        var clock = new FixedClock(DateTimeOffset.UnixEpoch);
        var materialization = new ResourceIndexMaterializationService(
            context ?? db, hostPolicy, clock, activeUpdates ?? NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(), NullLogger<ResourceIndexMaterializationService>.Instance, Reeve.Infrastructure.Tests.ObjectStorage.TestObjectStorageHelpers.CreateProvider(new Reeve.Infrastructure.Tests.ObjectStorage.InMemoryObjectStorageBackend()));
        pluginRepos ??= Substitute.For<Reeve.Application.Plugins.IPluginRepositoryService>();
        blueprintRepos ??= Substitute.For<Reeve.Application.Blueprints.IBlueprintRepositoryService>();
        widgetRepos ??= Substitute.For<Reeve.Application.Widgets.IWidgetRepositoryService>();
        return new ResourceIndexSyncService(context ?? db, factory, credStore, hostPolicy,
            materialization, pluginRepos, blueprintRepos, widgetRepos, clock,
            NullLogger<ResourceIndexSyncService>.Instance);
    }

    private async Task<ResourceIndex> SeedIndexAsync()
    {
        var index = new ResourceIndex(Guid.NewGuid(), "Acme", "https://github.com/acme/index/raw/master/index.json",
            "master", priority: 0, credentialId: null, createdByUserId: Guid.NewGuid(), createdAtUtc: DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(index);
        await db.SaveChangesAsync();
        return index;
    }

    private const string SampleIndex = """
    {
      "schemaVersion": 1,
      "entries": [
        { "type": "plugin", "id": "acme.a", "source": "oci", "ref": "reg/acme/a:1.0.0", "version": "1.0.0", "digest": "sha256:aaa" },
        { "type": "widget", "id": "acme.b", "source": "github-release", "repo": "acme/b", "version": "2.0.0", "digest": "sha256:bbb" }
      ]
    }
    """;

    [Theory]
    [InlineData("https://gitlab.com/api/v4/projects/acme%2Findex/repository/files/index.json/raw", true)]
    [InlineData("http://gitlab.com/api/v4/projects/acme%2Findex/repository/files/index.json/raw", false)]
    public async Task The_index_credential_travels_only_over_https(string url, bool sent)
    {
        var credentialId = Guid.NewGuid();
        var index = new ResourceIndex(Guid.NewGuid(), "Acme", url, "main", priority: 0, credentialId: credentialId,
            createdByUserId: Guid.NewGuid(), createdAtUtc: DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(index);
        await db.SaveChangesAsync();
        var credentials = Substitute.For<IRepositoryCredentialStore>();
        credentials.GetTokenAsync(credentialId, Arg.Any<CancellationToken>()).Returns("glpat-secret");
        var handler = new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var act = () => Service(handler, credentials).SyncInternalAsync(index, CancellationToken.None);

        if (sent)
            await act.Should().ThrowAsync<HttpRequestException>();
        else
            await act.Should().ThrowAsync<RepositoryCredentialWithheldException>();
        handler.Requests.Should().ContainSingle().Which.Headers.Contains("PRIVATE-TOKEN").Should().Be(sent);
        index.LastSyncError.Should().NotBeNull();
    }

    [Fact]
    public async Task First_sync_materializes_entries_and_stores_etag()
    {
        var index = await SeedIndexAsync();
        var handler = new RouteHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SampleIndex) };
            resp.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
            return resp;
        });

        await Service(handler).SyncAsync(index.Id);

        var entries = await db.ResourceIndexEntries.Where(e => e.IndexId == index.Id).ToListAsync();
        entries.Should().HaveCount(2);
        entries.Should().Contain(e => e.ResourceId == "acme.a" && e.Source == "oci" && e.Digest == "sha256:aaa");

        var reloaded = await db.ResourceIndexes.SingleAsync(i => i.Id == index.Id);
        reloaded.ETag.Should().Be("\"v1\"");
        reloaded.LastSyncError.Should().BeNull();
    }

    [Fact]
    public async Task The_sync_of_the_repositories_an_index_owns_is_a_system_pass_so_custom_repositories_cannot_refuse_it()
    {
        var index = await SeedIndexAsync();
        var blueprintRepos = Substitute.For<Reeve.Application.Blueprints.IBlueprintRepositoryService>();
        var widgetRepos = Substitute.For<Reeve.Application.Widgets.IWidgetRepositoryService>();
        var handler = new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
            {
              "schemaVersion": 1,
              "entries": [
                { "type": "blueprint", "id": "toggle-power", "source": "raw", "repo": "acme/blueprints", "ref": "main", "version": "1.0.0", "digest": "sha256:ccc" },
                { "type": "widget", "id": "energy-monitor", "source": "oci", "ref": "ghcr.io/reeve-iot/reeve-widgets/energy-monitor:1.0.0", "version": "1.0.0", "digest": "sha256:bbb" }
              ]
            }
            """),
        });

        await Service(handler, blueprintRepos: blueprintRepos, widgetRepos: widgetRepos).SyncAsync(index.Id);

        var blueprintId = (await db.BlueprintRepositories.SingleAsync()).Id;
        var widgetId = (await db.WidgetRepositories.SingleAsync()).Id;
        await blueprintRepos.Received(1).SyncRepositoryAsync(null, blueprintId, Reeve.Application.Configuration.CapabilityCaller.System, Arg.Any<CancellationToken>());
        await widgetRepos.Received(1).SyncRepositoryAsync(null, widgetId, Reeve.Application.Configuration.CapabilityCaller.System, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_materialization_that_fails_keeps_the_previous_etag_so_the_next_sync_materializes_again()
    {
        const string onePlugin = """{"schemaVersion":1,"entries":[{ "type": "plugin", "id": "acme.p", "source": "github-release", "repo": "acme/p", "version": "1.0.0", "digest": "sha256:ppp" }]}""";
        const string nothing = """{"schemaVersion":1,"entries":[]}""";
        static RouteHandler Serving(string body, string etag) => new(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(etag);
            return response;
        });
        var index = await SeedIndexAsync();
        var failing = false;
        var activeUpdates = Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>();
        activeUpdates.ForRepositoryAsync(default, default).ReturnsForAnyArgs(_ => failing
            ? Task.FromException<Guid?>(new InvalidOperationException("materialization failed"))
            : Task.FromResult<Guid?>(null));
        await Service(Serving(onePlugin, "\"v1\""), activeUpdates: activeUpdates).SyncAsync(index.Id);
        (await db.PluginRepositories.CountAsync()).Should().Be(1);

        failing = true;
        await Service(Serving(nothing, "\"v2\""), activeUpdates: activeUpdates).SyncAsync(index.Id);

        (await db.ResourceIndexes.AsNoTracking().SingleAsync(i => i.Id == index.Id)).ETag.Should().Be("\"v1\"");

        failing = false;
        var retry = Serving(nothing, "\"v2\"");
        await Service(retry, activeUpdates: activeUpdates).SyncAsync(index.Id);

        retry.Requests.Should().ContainSingle().Which.Headers.GetValues("If-None-Match").Should().Contain("\"v1\"");
        (await db.PluginRepositories.CountAsync()).Should().Be(0);
        (await db.ResourceIndexes.AsNoTracking().SingleAsync(i => i.Id == index.Id)).ETag.Should().Be("\"v2\"");
    }

    [Fact]
    public async Task Sends_if_none_match_and_304_keeps_entries()
    {
        var index = await SeedIndexAsync();
        await Service(new RouteHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SampleIndex) };
            r.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
            return r;
        })).SyncAsync(index.Id);

        var handler = new RouteHandler(req =>
        {
            req.Headers.GetValues("If-None-Match").Should().Contain("\"v1\"");
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        });
        await Service(handler).SyncAsync(index.Id);

        handler.Requests.Should().ContainSingle();
        (await db.ResourceIndexEntries.CountAsync(e => e.IndexId == index.Id)).Should().Be(2);
    }

    [Fact]
    public async Task An_unchanged_index_syncs_the_repositories_it_owns_that_were_never_synced_or_failed()
    {
        var index = await SeedIndexAsync();
        index.MarkSyncSuccess("\"v1\"", null, DateTimeOffset.UnixEpoch);
        var expected = new[] { RepositoryState.NeverSynced, RepositoryState.Failed };
        var plugins = new Dictionary<RepositoryState, Guid>();
        var blueprints = new Dictionary<RepositoryState, Guid>();
        var widgets = new Dictionary<RepositoryState, Guid>();
        foreach (var state in Enum.GetValues<RepositoryState>())
        {
            plugins[state] = AddPluginRepository(index.Id, state);
            blueprints[state] = AddBlueprintRepository(index.Id, state);
            widgets[state] = AddWidgetRepository(index.Id, state);
        }

        await db.SaveChangesAsync();
        var pluginRepos = Substitute.For<Reeve.Application.Plugins.IPluginRepositoryService>();
        var blueprintRepos = Substitute.For<Reeve.Application.Blueprints.IBlueprintRepositoryService>();
        var widgetRepos = Substitute.For<Reeve.Application.Widgets.IWidgetRepositoryService>();
        var handler = new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.NotModified));

        await Service(handler, pluginRepos: pluginRepos, blueprintRepos: blueprintRepos, widgetRepos: widgetRepos).SyncAsync(index.Id);

        SyncedIds(pluginRepos, 0).Should().BeEquivalentTo(expected.Select(state => plugins[state]));
        SyncedIds(blueprintRepos, 1).Should().BeEquivalentTo(expected.Select(state => blueprints[state]));
        SyncedIds(widgetRepos, 1).Should().BeEquivalentTo(expected.Select(state => widgets[state]));
    }

    private enum RepositoryState { NeverSynced, Failed, Healthy, Disabled, OfAnotherIndex, Custom }

    private static Guid[] SyncedIds(object repositories, int idArgument) =>
        repositories.ReceivedCalls().Select(call => (Guid)call.GetArguments()[idArgument]!).ToArray();

    private static Guid? OwnerOf(Guid indexId, RepositoryState state) => state switch
    {
        RepositoryState.Custom => null,
        RepositoryState.OfAnotherIndex => Guid.NewGuid(),
        _ => indexId,
    };

    private Guid AddPluginRepository(Guid indexId, RepositoryState state)
    {
        var repository = new PluginRepository(
            Guid.NewGuid(), $"acme/{state}", state.ToString(), null, state != RepositoryState.Disabled,
            PluginRepositoryProvider.GitHub, Guid.NewGuid(), DateTimeOffset.UnixEpoch, ownerIndexId: OwnerOf(indexId, state));
        if (state == RepositoryState.Failed) repository.MarkSyncError("interrupted", DateTimeOffset.UnixEpoch);
        if (state == RepositoryState.Healthy) repository.MarkSyncSuccess(DateTimeOffset.UnixEpoch);
        db.PluginRepositories.Add(repository);
        return repository.Id;
    }

    private Guid AddBlueprintRepository(Guid indexId, RepositoryState state)
    {
        var repository = new BlueprintRepository(
            Guid.NewGuid(), state.ToString(), $"https://github.com/acme/blueprints-{state}", "main", "/", null,
            state != RepositoryState.Disabled, BlueprintTrustLevel.Community, Guid.NewGuid(), DateTimeOffset.UnixEpoch,
            ownerIndexId: OwnerOf(indexId, state));
        if (state == RepositoryState.Failed) repository.MarkSyncError("interrupted");
        if (state == RepositoryState.Healthy) repository.MarkSyncSuccess(null);
        db.BlueprintRepositories.Add(repository);
        return repository.Id;
    }

    private Guid AddWidgetRepository(Guid indexId, RepositoryState state)
    {
        var repository = new WidgetRepository(
            Guid.NewGuid(), state.ToString(), $"https://github.com/acme/widgets-{state}", "main", "/", null,
            state != RepositoryState.Disabled, WidgetTrustLevel.Community, Guid.NewGuid(), DateTimeOffset.UnixEpoch,
            ownerIndexId: OwnerOf(indexId, state));
        if (state == RepositoryState.Failed) repository.MarkSyncError("interrupted");
        if (state == RepositoryState.Healthy) repository.MarkSyncSuccess(null);
        db.WidgetRepositories.Add(repository);
        return repository.Id;
    }

    [Fact]
    public async Task Disallowed_host_records_sync_error()
    {
        var index = new ResourceIndex(Guid.NewGuid(), "Bad", "https://evil.example/index.json", "master",
            0, null, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(index);
        await db.SaveChangesAsync();

        var handler = new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var act = () => Service(handler).SyncAsync(index.Id);

        await act.Should().ThrowAsync<InvalidOperationException>();
        var reloaded = await db.ResourceIndexes.SingleAsync(i => i.Id == index.Id);
        reloaded.LastSyncError.Should().Contain("allowlist");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_materialisation_the_database_refuses_is_the_index_sync_error_and_the_next_pass_retries_it()
    {
        var index = await SeedIndexAsync();
        var handler = new RouteHandler(req =>
        {
            if (req.Headers.TryGetValues("If-None-Match", out var etags) && etags.Contains("\"v1\""))
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    { "schemaVersion": 1, "entries": [
                      { "type": "plugin", "id": "acme.thermostat", "source": "github-release", "repo": "acme/thermostat", "version": "1.0.0" } ] }
                    """),
            };
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
            return response;
        });
        refusal.Refusing = true;

        await Service(handler).SyncAsync(index.Id);

        var failed = await db.ResourceIndexes.AsNoTracking().SingleAsync(i => i.Id == index.Id);
        failed.LastSyncError.Should().Contain("value too long");
        (await db.PluginRepositories.AnyAsync()).Should().BeFalse();

        refusal.Refusing = false;
        db.ChangeTracker.Clear();
        await Service(handler).SyncAsync(index.Id);

        (await db.ResourceIndexes.AsNoTracking().SingleAsync(i => i.Id == index.Id)).LastSyncError.Should().BeNull();
        (await db.PluginRepositories.SingleAsync()).Slug.Should().Be("acme/thermostat",
            "the failed pass forgot the ETag, so the unchanged index is fetched and materialised again");
    }

    [Theory]
    [InlineData("23505", true)]
    [InlineData("22001", true)]
    [InlineData("40001", false)]
    [InlineData(null, false)]
    public async Task Entries_the_database_refuses_are_the_index_sync_error_and_contention_is_not(string? sqlState, bool recorded)
    {
        var databaseName = Guid.NewGuid().ToString();
        DbContextOptionsBuilder<ReeveDbContext> Options() => new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning));
        var index = new ResourceIndex(Guid.NewGuid(), "Acme", "https://github.com/acme/index/raw/master/index.json",
            "master", priority: 0, credentialId: null, createdByUserId: Guid.NewGuid(), createdAtUtc: DateTimeOffset.UnixEpoch);
        await using var reader = new ReeveDbContext(Options().Options);
        reader.ResourceIndexes.Add(index);
        await reader.SaveChangesAsync();
        await using var refusing = new ReeveDbContext(Options().AddInterceptors(new RefuseAddedEntries(sqlState)).Options);
        var handler = new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SampleIndex) });

        await Service(handler, context: refusing).Invoking(service => service.SyncAsync(index.Id)).Should().ThrowAsync<DbUpdateException>();

        var error = (await reader.ResourceIndexes.AsNoTracking().SingleAsync()).LastSyncError;
        if (recorded) error.Should().NotBeNullOrEmpty();
        else error.Should().BeNull("contention or a connection fault is left to the next sync");
    }
}
