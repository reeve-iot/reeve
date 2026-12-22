using System.Collections.Concurrent;
using System.Net;
using System.Text;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.OAuth;

internal sealed class PluginSignInRig : IAsyncDisposable
{
    public const string PluginTypeId = "spotify";
    public const string ClientSecret = "client-secret-value";

    private readonly ReeveDbContext database;
    private readonly ServiceProvider services;

    private PluginSignInRig(ReeveDbContext database)
    {
        this.database = database;
        var collection = new ServiceCollection();
        Register(collection);
        collection.AddSingleton<IHostApplicationLifetime>(new NeverStopping());
        collection.AddSingleton<IBackendCluster>(new InProcessGrains(this));
        services = collection.BuildServiceProvider();
    }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));

    public ScriptedTokenEndpoint Provider { get; } = new();

    public RecordedIssues Issues { get; } = new();

    public RecordedAudit Audit { get; } = new();

    public OAuthRefreshContext? Context { get; set; } = new("https://provider.example/token", "client-id", ClientSecret);

    public Guid InstanceId { get; } = Guid.NewGuid();

    public static async Task<PluginSignInRig> CreateAsync()
    {
        var database = await TestDbContextFactory.CreateAsync();
        var rig = new PluginSignInRig(database);
        database.PluginInstances.Add(new PluginInstance(rig.InstanceId, PluginTypeId, "Living room", true, rig.Time.GetUtcNow()));
        await database.SaveChangesAsync();
        return rig;
    }

    public void Register(IServiceCollection collection)
    {
        var connection = database.Database.GetConnectionString()!;
        var contexts = Substitute.For<IRemoteOAuthRefreshContexts>();
        contexts.ReadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(Context));
        var clients = Substitute.For<IHttpClientFactory>();
        clients.CreateClient(PluginOAuthRefresh.ClientName).Returns(_ => new HttpClient(Provider, disposeHandler: false));
        var registries = Substitute.For<IPluginIssueRegistryFactory>();
        registries.Create(Arg.Any<Guid>()).Returns(Issues.Registry);
        collection.AddLogging();
        collection.AddDbContext<ReeveDbContext>(options => ((DbContextOptionsBuilder<ReeveDbContext>)options).WithApplicationServices().UseNpgsql(connection).UseTimescaleDb());
        collection.AddSingleton<TimeProvider>(Time);
        collection.AddSingleton(TestDbContextFactory.DataProtectionProvider);
        collection.AddSingleton<IKnownSecretRegistry>(new KnownSecretRegistry());
        collection.AddSingleton<PluginOAuthClientTokenStore>();
        collection.AddSingleton<IPluginOAuthClientTokenStore>(provider => provider.GetRequiredService<PluginOAuthClientTokenStore>());
        collection.AddSingleton(contexts);
        collection.AddSingleton(clients);
        collection.AddSingleton(registries);
        collection.AddSingleton<OAuthReauthAlert>();
        collection.AddSingleton<IAuditWriter>(Audit);
        collection.AddSingleton(Options.Create(new PluginOAuthOptions()));
        collection.AddScoped<PluginOAuthRefresh>();
    }

    public Task SignInAsync(string access, string? refresh, TimeSpan lifetime) =>
        services.GetRequiredService<PluginOAuthClientTokenStore>().SaveAsync(
            InstanceId, new OAuthClientTokenSet(access, refresh, Time.GetUtcNow() + lifetime, "scope"), CancellationToken.None);

    public async Task SignInAgainAsync(string access, string? refresh, TimeSpan lifetime)
    {
        await SignInAsync(access, refresh, lifetime);
        await services.GetRequiredService<OAuthReauthAlert>().ReauthorisedAsync(InstanceId, Guid.NewGuid(), CancellationToken.None);
    }

    public async Task<OAuthFreshness> EnsureFreshAsync(bool force = false, CancellationToken stopping = default)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PluginOAuthRefresh>().EnsureFreshAsync(InstanceId, force, stopping);
    }

    public Task<OAuthClientTokenSet?> TokenForThePluginAsync() => TokenForThePluginAsync(services);

    public Task<OAuthClientTokenSet?> TokenForThePluginAsync(IServiceProvider replica) =>
        new ScopedOAuthClientTokenAccess(replica.GetRequiredService<IServiceScopeFactory>(), PluginTypeId)
            .GetAsync(InstanceId, CancellationToken.None);

    public Task<OAuthClientTokenSet?> StoredAsync() =>
        services.GetRequiredService<PluginOAuthClientTokenStore>().GetAsync(InstanceId, CancellationToken.None);

    public async Task<OAuthClientTokenRecord> RowAsync()
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().OAuthClientTokens.AsNoTracking()
            .SingleAsync(token => token.PluginInstanceId == InstanceId);
    }

    public async Task<bool> RequiresReauthAsync()
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginInstances.AsNoTracking()
            .Where(instance => instance.Id == InstanceId)
            .Select(instance => instance.RequiresReauth)
            .SingleAsync();
    }

    public async Task MakeUnreadableAsync()
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().OAuthClientTokens
            .Where(token => token.PluginInstanceId == InstanceId)
            .ExecuteUpdateAsync(token => token.SetProperty(entity => entity.AccessTokenEncrypted, "not a protected value"));
    }

    public async ValueTask DisposeAsync()
    {
        await services.DisposeAsync();
        Provider.Dispose();
        await database.DisposeAsync();
    }

    private sealed class InProcessGrains : IBackendCluster
    {
        public InProcessGrains(PluginSignInRig rig)
        {
            Grains = Substitute.For<IGrainFactory>();
            var grain = Substitute.For<IPluginOAuthGrain>();
            grain.EnsureFreshAsync(Arg.Any<bool>()).Returns(call => rig.EnsureFreshAsync(call.Arg<bool>()));
            Grains.GetGrain<IPluginOAuthGrain>(rig.InstanceId).Returns(grain);
        }

        public IGrainFactory Grains { get; }
    }

    private sealed class NeverStopping : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }
}

internal sealed class ScriptedTokenEndpoint : HttpMessageHandler
{
    private int requests;

    public Func<Task<HttpResponseMessage>> Answer { get; set; } = () => throw new HttpRequestException("no route to the provider");

    public int Requests => Volatile.Read(ref requests);

    public string? LastForm { get; private set; }

    public void Answers(HttpStatusCode status, string body) => Answer = () => Task.FromResult(Json(status, body));

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref requests);
        LastForm = await request.Content!.ReadAsStringAsync(cancellationToken);
        return await Answer();
    }
}

internal sealed class RecordedIssues
{
    private readonly ConcurrentQueue<string> calls = new();

    public RecordedIssues()
    {
        Registry = Substitute.For<IPluginIssueRegistry>();
        Registry.RaiseIssueAsync(Arg.Any<IssueReport>(), Arg.Any<CancellationToken>()).Returns(call => Record($"raise {call.Arg<IssueReport>().Code}"));
        Registry.ClearIssueAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => Record($"clear {call.Arg<string>()}"));
    }

    public IPluginIssueRegistry Registry { get; }

    public bool FailNext { get; set; }

    public bool Open => calls.LastOrDefault() == $"raise {OAuthReauthAlert.Code}";

    private Task Record(string call)
    {
        if (FailNext)
        {
            FailNext = false;
            throw new InvalidOperationException("the alert store is away");
        }

        calls.Enqueue(call);
        return Task.CompletedTask;
    }
}

internal sealed class RecordedAudit : IAuditWriter
{
    private readonly ConcurrentQueue<AuditEntry> entries = new();

    public IReadOnlyList<string> Actions => [.. entries.Select(entry => entry.Action)];

    public Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken)
    {
        entries.Enqueue(entry);
        return Task.CompletedTask;
    }
}
