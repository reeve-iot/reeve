using System.Net;
using System.Net.Sockets;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication.Sessions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Cluster;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

internal sealed class SessionReplicas(string database) : IAsyncDisposable
{
    public const string UserName = "session-user";
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);
    public static readonly TimeSpan SlideInterval = TimeSpan.FromHours(1);

    private readonly List<SessionReplica> started = [];

    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));

    public static IOptions<SessionOptions> Settings { get; } = Options.Create(new SessionOptions
    {
        LifetimeDays = (int)Lifetime.TotalDays,
        SlideIntervalMinutes = (int)SlideInterval.TotalMinutes,
    });

    public static CurrentUserResponse UserFor(Guid userId) =>
        new(userId, UserName, "Session User", null, false, [], []);

    public static async Task DeliverRevocationsAsync(SessionReplica from, SessionReplica to)
    {
        foreach (var (channel, payload) in from.Bus.Published)
        {
            await to.Bus.DeliverAsync(channel, payload);
        }
    }

    public Task<ReeveDbContext> CreateDatabaseAsync() => TestDbContextFactory.CreateAsync(database);

    public SessionReplica Add()
    {
        var replica = new SessionReplica(TestDbContextFactory.ConnectionStringForTestDatabase(database), Clock);
        started.Add(replica);
        return replica;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var replica in started)
        {
            await replica.DisposeAsync();
        }
    }
}

internal sealed class SessionReplica : IAsyncDisposable
{
    private const string UnreachableDatabase = "Host=127.0.0.1;Port=1;Timeout=5;Pooling=false";

    private readonly ServiceProvider services;

    public SessionReplica(string connectionString, TimeProvider clock)
    {
        services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(
                options =>
                {
                    ScopesOpened++;
                    options.UseNpgsql(SilentDatabase ?? (DatabaseIsAway ? UnreachableDatabase : connectionString)).UseTimescaleDb();
                },
                ServiceLifetime.Scoped,
                ServiceLifetime.Scoped)
            .BuildServiceProvider();
        Store = new PostgresSessionStore(
            services.GetRequiredService<IServiceScopeFactory>(),
            new SessionTokenProtector(TestDbContextFactory.DataProtectionProvider),
            new BusNotifier(Bus),
            Bus,
            SessionReplicas.Settings,
            clock,
            NullLogger<PostgresSessionStore>.Instance);
    }

    public FakeClusterBus Bus { get; } = new();

    public PostgresSessionStore Store { get; }

    public bool DatabaseIsAway { get; set; }

    public string? SilentDatabase { get; private set; }

    public int ScopesOpened { get; private set; }

    /// <summary>From now on the database takes a connection and never says a word.</summary>
    public IDisposable SilenceDatabase()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        SilentDatabase = $"Host=127.0.0.1;Port={((IPEndPoint)listener.LocalEndpoint).Port};Timeout=30;Pooling=false";
        return listener;
    }

    public ValueTask DisposeAsync()
    {
        Store.Dispose();
        return services.DisposeAsync();
    }
}

internal sealed class BusNotifier(IClusterBus bus) : IHubCredentialRevocationNotifier
{
    public Task RevokeCredentialAsync(HubCredentialKind kind, string credentialIdOrRawSessionId, CancellationToken cancellationToken = default) =>
        bus.PublishAsync(ClusterChannels.HubCredentialRevoked, HubRevocationHint.ForCredential(kind, credentialIdOrRawSessionId), cancellationToken);

    public Task RevokeCredentialsAsync(HubCredentialKind kind, IReadOnlyCollection<string> credentialIdsOrRawSessionIds, CancellationToken cancellationToken = default) =>
        bus.PublishAsync(ClusterChannels.HubCredentialRevoked, HubRevocationHint.ForCredentials(kind, credentialIdsOrRawSessionIds), cancellationToken);

    public Task RevokeSessionAsync(string sessionKey, CancellationToken cancellationToken = default) =>
        bus.PublishAsync(ClusterChannels.HubCredentialRevoked, new HubRevocationHint(HubCredentialKind.Session, sessionKey, null), cancellationToken);

    public Task RevokeUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        bus.PublishAsync(ClusterChannels.HubCredentialRevoked, new HubRevocationHint(null, null, userId), cancellationToken);
}
