using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Blueprints;

namespace Reeve.Infrastructure.Tests.Blueprints;

internal static class BlueprintUnitOfWorkScopes
{
    public static IServiceScopeFactory Serving(Func<BlueprintRepositoryService> createUnit)
    {
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(_ =>
        {
            var unit = createUnit();
            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(BlueprintRepositoryService)).Returns(unit);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            return scope;
        });
        return factory;
    }
}
