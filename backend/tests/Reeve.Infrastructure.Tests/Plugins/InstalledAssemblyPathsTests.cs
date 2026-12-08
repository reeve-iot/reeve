using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledAssemblyPathsTests : IDisposable
{
    private const string TypeId = "acme";

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "IAP_" + Guid.NewGuid().ToString("N"));
    private readonly string _databaseName = "iap-" + Guid.NewGuid().ToString("N");

    public InstalledAssemblyPathsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

#if DEBUG
    private const string Config = "Debug";
#else
    private const string Config = "Release";
#endif

    private static string FixtureOut() => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId", "bin", Config, TestBuildOutput.FixtureTargetFramework));

    private static bool FixtureAvailable() => Directory.Exists(FixtureOut());

    private string Install(string version)
    {
        var installDir = Path.Combine(_root, "repo", version);
        Directory.CreateDirectory(installDir);
        foreach (var dll in Directory.GetFiles(FixtureOut(), "*.dll"))
            File.Copy(dll, Path.Combine(installDir, Path.GetFileName(dll)), overwrite: true);
        File.Move(Path.Combine(installDir, "PluginWithDuplicateId.dll"), Path.Combine(installDir, "AcmeAdapter.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(installDir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{TypeId}}",
              "version": "{{version}}",
              "displayName": "Acme",
              "dllAssetName": "AcmeAdapter.dll",
              "minSdkVersion": "1.0.0",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        return Path.Combine(installDir, "AcmeAdapter.dll");
    }

    private IServiceScopeFactory ScopesPinnedTo(string? version)
    {
        var provider = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_databaseName))
            .BuildServiceProvider();
        if (version is not null)
        {
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginInstallations.Add(new PluginInstallation(
                Guid.NewGuid(), TypeId, version, Guid.NewGuid(), DateTimeOffset.UtcNow));
            db.SaveChanges();
        }
        return provider.GetRequiredService<IServiceScopeFactory>();
    }

    private InstalledAssemblyPaths Service(IServiceScopeFactory scopes, ILogger<InstalledAssemblyPaths>? logger = null) => new(
        Options.Create(new PluginsOptions { PluginsDirectory = _root }),
        scopes,
        Reeve.Application.Versioning.HostRuntimeVersion.Current,
        logger ?? NullLogger<InstalledAssemblyPaths>.Instance);

    [Fact]
    public void The_pinned_version_is_resolved_when_two_versions_are_installed()
    {
        Assert.SkipUnless(FixtureAvailable(), "fixture DLL not built in this configuration");
        Install("2.8.0");
        var pinned = Install("2.7.4");

        var selection = Service(ScopesPinnedTo("2.7.4")).Resolve(TypeId);

        selection.Should().Be(new PluginAssemblyPathSelection.Resolved(pinned, "2.7.4", false));
    }

    [Fact]
    public void The_newest_version_is_resolved_without_a_pin()
    {
        Assert.SkipUnless(FixtureAvailable(), "fixture DLL not built in this configuration");
        Install("2.7.4");
        var newest = Install("2.8.0");

        var selection = Service(ScopesPinnedTo(null)).Resolve(TypeId);

        selection.Should().Be(new PluginAssemblyPathSelection.Resolved(newest, null, false));
    }

    [Fact]
    public void A_type_that_is_not_installed_is_missing()
    {
        var selection = Service(ScopesPinnedTo(null)).Resolve(TypeId);

        selection.Should().Be(new PluginAssemblyPathSelection.Missing(false));
    }

    [Fact]
    public void A_pin_that_cannot_be_read_is_reported_and_the_newest_version_is_used()
    {
        Assert.SkipUnless(FixtureAvailable(), "fixture DLL not built in this configuration");
        Install("2.7.4");
        var newest = Install("2.8.0");
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(_ => throw new InvalidOperationException("boom"));
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(scope);

        var selection = Service(scopes).Resolve(TypeId);

        selection.Should().Be(new PluginAssemblyPathSelection.Resolved(newest, null, true));
    }
}
