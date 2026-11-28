using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public abstract class PluginInstanceManagerExitTestBase : PluginInstanceManagerExitTestCore
{
    public sealed class ThrowingRegistration : IPluginRegistration
    {
        public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
            throw new InvalidOperationException("registration broke");
    }

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services) =>
        Substitute.For<IServiceScopeFactory>();

    protected override DomainMetrics CreateMetrics() => TestDomainMetrics.Create();
}
