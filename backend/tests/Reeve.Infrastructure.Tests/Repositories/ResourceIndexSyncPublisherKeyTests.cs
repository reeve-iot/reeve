using Reeve.Infrastructure.Tests.Plugins;
using System.Net;
using System.Net.Http.Headers;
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

public sealed class ResourceIndexSyncPublisherKeyTests : IDisposable
{
    private static readonly string Key = FillerKey.Of(3);

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private sealed class RouteHandler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(route(request));
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private readonly ReeveDbContext db;

    public ResourceIndexSyncPublisherKeyTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
    }

    public void Dispose() => db.Dispose();

    private ResourceIndexSyncService Service(RouteHandler handler)
    {
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions()));
        var clock = new FixedClock(DateTimeOffset.UnixEpoch);
        return new ResourceIndexSyncService(db, new SingleClientFactory(new HttpClient(handler)),
            Substitute.For<IRepositoryCredentialStore>(), hostPolicy,
            new ResourceIndexMaterializationService(db, hostPolicy, clock,
                NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(), NullLogger<ResourceIndexMaterializationService>.Instance, Reeve.Infrastructure.Tests.ObjectStorage.TestObjectStorageHelpers.CreateProvider(new Reeve.Infrastructure.Tests.ObjectStorage.InMemoryObjectStorageBackend())),
            Substitute.For<Reeve.Application.Plugins.IPluginRepositoryService>(),
            Substitute.For<Reeve.Application.Blueprints.IBlueprintRepositoryService>(),
            Substitute.For<Reeve.Application.Widgets.IWidgetRepositoryService>(),
            clock, NullLogger<ResourceIndexSyncService>.Instance);
    }

    private async Task<ResourceIndex> SeedIndexAsync()
    {
        var index = new ResourceIndex(Guid.NewGuid(), "Official",
            "https://github.com/acme/index/raw/master/index.json", "master", 0, null,
            Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(index);
        await db.SaveChangesAsync();
        return index;
    }

    private static string IndexJson(string? publisherBlock) => $$"""
    {
      "schemaVersion": 1,
      {{(publisherBlock is null ? "" : $"\"publisher\": {publisherBlock},")}}
      "entries": [
        { "type": "plugin", "id": "acme.a", "source": "oci", "ref": "reg/acme/a:1.0.0", "version": "1.0.0" }
      ]
    }
    """;

    private static RouteHandler Ok(string body, string? etag = null) => new(_ =>
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        if (etag != null) resp.Headers.ETag = new EntityTagHeaderValue(etag);
        return resp;
    });

    [Fact]
    public async Task A_declared_publisher_key_lands_on_the_index_row()
    {
        var index = await SeedIndexAsync();

        await Service(Ok(IndexJson($$"""{ "name": "reeve", "publicKeyMlDsa65": "{{Key}}", "signedBy": "reeve" }""")))
            .SyncAsync(index.Id);

        var stored = await db.ResourceIndexes.AsNoTracking().SingleAsync(i => i.Id == index.Id);
        stored.PublisherPublicKeyMlDsa65.Should().Be(Key);
        stored.PublisherSignedByIdentifier.Should().Be("reeve");
    }

    [Fact]
    public async Task An_index_that_declares_no_publisher_leaves_the_row_empty()
    {
        var index = await SeedIndexAsync();

        await Service(Ok(IndexJson(null))).SyncAsync(index.Id);

        var stored = await db.ResourceIndexes.AsNoTracking().SingleAsync(i => i.Id == index.Id);
        stored.PublisherPublicKeyMlDsa65.Should().BeNull("behaviour for an older index is unchanged");
    }

    [Fact]
    public async Task A_304_preserves_the_last_known_declaration()
    {
        var index = await SeedIndexAsync();
        await Service(Ok(IndexJson($$"""{ "publicKeyMlDsa65": "{{Key}}" }"""), "\"v1\"")).SyncAsync(index.Id);

        await Service(new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.NotModified)))
            .SyncAsync(index.Id);

        var stored = await db.ResourceIndexes.AsNoTracking().SingleAsync(i => i.Id == index.Id);
        stored.PublisherPublicKeyMlDsa65.Should().Be(Key,
            "a 304 never re-parses, so the stored declaration must survive it");
    }

    [Fact]
    public async Task Withdrawing_the_block_clears_the_declaration()
    {
        var index = await SeedIndexAsync();
        await Service(Ok(IndexJson($$"""{ "publicKeyMlDsa65": "{{Key}}" }"""))).SyncAsync(index.Id);

        await Service(Ok(IndexJson(null))).SyncAsync(index.Id);

        var stored = await db.ResourceIndexes.AsNoTracking().SingleAsync(i => i.Id == index.Id);
        stored.PublisherPublicKeyMlDsa65.Should().BeNull(
            "a publisher that stops advertising a key must stop having it offered on their behalf");
    }

    [Fact]
    public async Task A_malformed_block_is_ignored_without_failing_the_sync()
    {
        var index = await SeedIndexAsync();

        await Service(Ok(IndexJson("""{ "publicKeyMlDsa65": "not-a-key" }"""))).SyncAsync(index.Id);

        var stored = await db.ResourceIndexes.AsNoTracking().SingleAsync(i => i.Id == index.Id);
        stored.PublisherPublicKeyMlDsa65.Should().BeNull();
        stored.LastSyncError.Should().BeNull("the entries parsed fine — only the key offer was dropped");
        db.ResourceIndexEntries.Should().HaveCount(1);
    }
}
