using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Auditing;

namespace Reeve.Infrastructure.IntegrationTests.Blueprints;

internal static class BlueprintAuditScopeFactory
{
    public static IServiceScopeFactory ServingWriter(IAuditWriter auditWriter)
    {
        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(IAuditWriter)).Returns(auditWriter);

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        return scopeFactory;
    }
}
