using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Api.Tests;

public sealed class CompilationSweepNativeTypesTests
{
    [Fact]
    public async Task The_sweep_registers_the_parts_of_the_native_types_the_way_a_running_backend_does()
    {
        var boot = Substitute.For<IPooledPartsBoot>();
        var services = new ServiceCollection();
        services.AddSingleton(boot);
        services.AddSingleton(new PluginRegistry(
            new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), TimeProvider.System, new Dictionary<string, AssemblyLoadContext>()));
        await using var provider = services.BuildServiceProvider();

        await CompilationSweepCommand.RegisterNativeTypesAsync(provider);

        await boot.Received(1).RegisterBootAsync(Arg.Any<CancellationToken>());
    }
}
