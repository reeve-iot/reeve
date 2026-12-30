using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class InstalledPluginBuildsTests
{
    private const string TypeId = "acme.lamp";
    private const string UnplacedTypeId = "acme.unplaced";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_installed_build_is_offered_only_to_the_pool_the_assignment_row_names()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var repositoryId = Guid.NewGuid();
        var assignment = new PluginPoolAssignment(TypeId, "pool-a", Now);
        db.AddRange(
            new PluginPool("pool-a", "A", "hash-a", Now),
            new PluginPool("pool-b", "B", "hash-b", Now),
            assignment,
            Installation(repositoryId, TypeId),
            Installation(repositoryId, UnplacedTypeId));
        await db.SaveChangesAsync();
        var builds = new InstalledPluginBuilds(
            new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            HostRuntimeVersion.Current,
            Options.Create(new PluginsOptions()));
        var expected = new PluginBuildRef.Artifact(TypeId, new string('a', 64), repositoryId, "1.2.0", "Acme.dll", new string('c', 64));

        var named = await builds.FindAsync(TypeId, "pool-a", CancellationToken.None);
        var otherForm = await builds.FindAsync(TypeId.ToUpperInvariant(), "pool-a", CancellationToken.None);
        var other = await builds.FindAsync(TypeId, "pool-b", CancellationToken.None);
        var unplaced = await builds.FindAsync(UnplacedTypeId, "pool-a", CancellationToken.None);
        assignment.MoveTo("pool-b", Now);
        await db.SaveChangesAsync();
        var left = await builds.FindAsync(TypeId, "pool-a", CancellationToken.None);
        var movedTo = await builds.FindAsync(TypeId, "pool-b", CancellationToken.None);

        named.Should().Be(expected);
        other.Should().BeNull();
        otherForm.Should().BeNull();
        unplaced.Should().BeNull();
        left.Should().BeNull();
        movedTo.Should().Be(expected);
    }

    private static PluginInstallation Installation(Guid repositoryId, string typeId)
    {
        var installation = new PluginInstallation(repositoryId, typeId, "1.2.0", Guid.Empty, Now);
        installation.SetArtifactSnapshot(
            new string('a', 64),
            $$"""
            {
              "pluginTypeId": "{{typeId}}",
              "version": "1.2.0",
              "displayName": "Lamp",
              "dllAssetName": "Acme.dll",
              "minSdkVersion": "1.0.0",
              "sha256": "{{new string('c', 64)}}"
            }
            """);
        return installation;
    }
}
