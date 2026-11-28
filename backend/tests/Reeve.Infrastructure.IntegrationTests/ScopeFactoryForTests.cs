using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests;

public static class ScopeFactoryForTests
{
    public static IServiceScopeFactory Handing(ReeveDbContext db, params (Type Service, object Instance)[] others)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ReeveDbContext)).Returns(db);
        foreach (var (service, instance) in others)
        {
            provider.GetService(service).Returns(instance);
        }

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(scope);
        return factory;
    }
}
