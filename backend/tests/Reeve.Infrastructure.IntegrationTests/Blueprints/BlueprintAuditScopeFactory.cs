using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Auditing;

namespace Reeve.Infrastructure.IntegrationTests.Blueprints;

internal static class BlueprintAuditScopeFactory
{
    public static IServiceScopeFactory ServingWriter(IAuditWriter auditWriter, Func<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>? unitOfWork = null)
    {
        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(IAuditWriter)).Returns(auditWriter);
        if (unitOfWork is not null)
            serviceProvider.GetService(typeof(Reeve.Infrastructure.Blueprints.BlueprintRepositoryService)).Returns(_ => unitOfWork());

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        return scopeFactory;
    }
}
