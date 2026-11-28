using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Mqtt;

namespace Reeve.Infrastructure.IntegrationTests.Cluster;

internal sealed class StubReplicaIdentity(string replicaId) : IReplicaIdentity
{
    public string ReplicaId { get; } = replicaId;
}

internal static class ClusterTestSupport
{
    public static IServiceScopeFactory ScopeFactoryFor(string dbName)
    {
        var connectionString =
            $"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database={dbName};Username=reeve;Password=reeve;Include Error Detail=true;Pooling=false;Command Timeout=120";
        var options = new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).Options;

        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(_ =>
        {
            var scope = Substitute.For<IServiceScope>();
            var sp = Substitute.For<IServiceProvider>();
            sp.GetService(typeof(ReeveDbContext)).Returns(_ => new ReeveDbContext(options));
            scope.ServiceProvider.Returns(sp);
            return scope;
        });
        return factory;
    }
}
