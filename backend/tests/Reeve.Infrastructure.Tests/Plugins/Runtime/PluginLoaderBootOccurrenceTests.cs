using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginLoaderBootOccurrenceTests : IDisposable
{
    private const string Pin = "1.4.0";
    private static readonly Guid RepositoryId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-boot-occurrence-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void A_failed_pin_read_fails_the_boot_and_loads_nothing()
    {
        Install("PluginWithDuplicateId", "PluginWithDuplicateId.dll", "duplicate-id", directoryVersion: Pin);
        var ledger = new NativeBootLedger();

        var act = () => Boot(UnreachableDatabase(), ledger);

        act.Should().Throw<TimeoutException>("the highest version on disk is a guess about which one was installed");
        ledger.FactoryVersions.Should().BeEmpty();
    }

    [Fact]
    public void A_host_with_no_record_source_fails_the_boot_and_loads_nothing()
    {
        Install("PluginWithDuplicateId", "PluginWithDuplicateId.dll", "duplicate-id", directoryVersion: Pin);
        var ledger = new NativeBootLedger();

        var act = () => Boot(new ServiceCollection(), ledger);

        act.Should().Throw<InvalidOperationException>("no host is composed without its database");
        ledger.FactoryVersions.Should().BeEmpty();
    }

    private string Install(string? fixture, string entryDll, string pluginTypeId, string directoryVersion)
    {
        var dir = Path.Combine(_root, RepositoryId.ToString("D") + "-" + pluginTypeId, directoryVersion);
        Directory.CreateDirectory(dir);
        if (fixture is not null)
        {
#if DEBUG
            const string config = "Debug";
#else
            const string config = "Release";
#endif
            var built = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixture, "bin", config, TestBuildOutput.FixtureTargetFramework));
            Directory.Exists(built).Should().BeTrue($"the fixture must be built at {built}");
            foreach (var dll in Directory.GetFiles(built, "*.dll"))
                File.Copy(dll, Path.Combine(dir, Path.GetFileName(dll)), overwrite: true);
        }

        File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "{{directoryVersion}}",
              "displayName": "{{pluginTypeId}}",
              "dllAssetName": "{{entryDll}}",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        return dir;
    }

    private static ServiceCollection UnreachableDatabase()
    {
        var services = new ServiceCollection();
        services.AddScoped<ReeveDbContext>(_ => throw new TimeoutException("database unreachable"));
        return services;
    }

    private void Boot(ServiceCollection services, NativeBootLedger ledger)
    {
        var loader = new PluginLoader(
            NullLogger<PluginLoader>.Instance,
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new PluginsOptions()),
            Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>()));
        loader.Load(new[] { _root }, ledger);
    }
}
