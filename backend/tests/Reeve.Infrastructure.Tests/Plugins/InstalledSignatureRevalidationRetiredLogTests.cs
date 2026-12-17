using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledSignatureRevalidationRetiredLogTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 7, 21, 19, 7, 4, TimeSpan.Zero);

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly string root = Path.Combine(Path.GetTempPath(), "reeve-retired-" + Guid.NewGuid().ToString("N"));
    private readonly List<(LogLevel Level, string Message)> entries = [];
    private readonly Guid repoId = Guid.NewGuid();

    private static readonly string RetiredManifest = $$"""
    {
      "pluginTypeId": "matter",
      "version": "1.0.0",
      "displayName": "Matter",
      "dllAssetName": "Matter.dll",
      "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1",
      "signature": "{{Convert.ToBase64String(new byte[64])}}"
    }
    """;

    public void Dispose()
    {
        db.Dispose();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private async Task<PluginRepository> RepositoryWithVersionsAsync(params string[] versions)
    {
        var repo = new PluginRepository(repoId, "registry.example/reeve/matter", "Matter", null, true,
            PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.PluginRepositories.Add(repo);
        foreach (var version in versions)
        {
            Directory.CreateDirectory(Path.Combine(root, repoId.ToString("D"), version));
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoId, version, Now, RetiredManifest, "https://asset.example/x", new string('a', 64), isYanked: false, Now));
        }

        await db.SaveChangesAsync();
        return repo;
    }

    private async Task RevalidateAsync(PluginRepository repo)
    {
        var keys = Substitute.For<ITrustedKeysSource>();
        keys.ReadAsync(Arg.Any<CancellationToken>()).Returns(TrustedKeysConfig.Empty);
        var revalidation = new InstalledSignatureRevalidation(
            db, keys, new ListLogger(entries), Reeve.Application.Versioning.HostRuntimeVersion.Current,
            new PluginsOptions { CustomPluginsDirectory = root });

        await revalidation.RevalidateInstalledSignaturesAsync(repo, CancellationToken.None, TrustedKeysConfig.Empty);
    }

    private IEnumerable<(LogLevel Level, string Message)> NotRevalidated(string version) =>
        entries.Where(e => e.Message.Contains("is not revalidated", StringComparison.Ordinal) && e.Message.Contains($"version {version} ", StringComparison.Ordinal));

    [Fact]
    public async Task A_version_directory_that_is_not_installed_logs_at_Debug()
    {
        var repo = await RepositoryWithVersionsAsync("1.0.0", "2.0.0");
        db.PluginInstallations.Add(new PluginInstallation(repoId, "matter", "2.0.0", Guid.NewGuid(), Now));
        await db.SaveChangesAsync();

        await RevalidateAsync(repo);

        NotRevalidated("1.0.0").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Debug);
        NotRevalidated("2.0.0").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task A_version_a_grant_holds_as_installed_warns()
    {
        var repo = await RepositoryWithVersionsAsync("1.0.0", "2.0.0");
        db.PluginGrants.Add(new PluginGrant(repoId, "matter", [], [], [], Now, installedVersion: "1.0.0"));
        await db.SaveChangesAsync();

        await RevalidateAsync(repo);

        NotRevalidated("1.0.0").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        NotRevalidated("2.0.0").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Debug);
    }

    [Fact]
    public async Task The_target_of_a_pending_update_warns()
    {
        var repo = await RepositoryWithVersionsAsync("1.0.0", "2.0.0", "3.0.0");
        var grant = new PluginGrant(repoId, "matter", [], [], [], Now, installedVersion: "1.0.0");
        grant.SetGrantsForUpdate([], [], [], "2.0.0", Now);
        db.PluginGrants.Add(grant);
        await db.SaveChangesAsync();

        await RevalidateAsync(repo);

        NotRevalidated("1.0.0").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        NotRevalidated("2.0.0").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        NotRevalidated("3.0.0").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Debug);
    }

    private sealed class ListLogger(List<(LogLevel Level, string Message)> entries) : ILogger<PluginRepositoryService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => entries.Add((logLevel, formatter(state, exception)));
    }
}
