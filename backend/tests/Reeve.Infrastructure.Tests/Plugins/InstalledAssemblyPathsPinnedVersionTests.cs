using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledAssemblyPathsPinnedVersionTests
{
    private const string TypeId = "acme";

    [Fact]
    public void Fails_safe_to_null_and_logs_a_warning_when_the_db_scope_throws()
    {
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(_ => throw new InvalidOperationException("boom"));
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        var logger = Substitute.For<ILogger<InstalledAssemblyPaths>>();
        var paths = new InstalledAssemblyPaths(
            Options.Create(new PluginsOptions()), scopeFactory, HostRuntimeVersion.Current, logger);

        var (installation, readFailed) = paths.ReadInstallation(TypeId);

        readFailed.Should().BeTrue();
        installation.Should().BeNull("a resolution hiccup must never block a start/reload — fail safe to null");
        logger.ReceivedCalls()
            .Any(c => c.GetMethodInfo().Name == nameof(ILogger.Log)
                && c.GetArguments()[0] is LogLevel.Warning)
            .Should().BeTrue("the fail-safe path logs a warning, mirroring ResolveRequestedAsync");
    }
}
