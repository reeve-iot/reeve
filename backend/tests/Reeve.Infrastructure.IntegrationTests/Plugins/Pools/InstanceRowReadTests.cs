using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class InstanceRowReadTests
{
    private const string TypeId = "acme.lamp";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_row_the_assignment_and_the_type_entry_of_an_instance_decide_whether_a_pool_is_served()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = new PluginInstance(Guid.NewGuid(), TypeId, "Lamp", true, Now);
        db.AddRange(
            instance,
            new PluginPool("pool-a", "A", "hash", Now),
            new PluginPoolAssignment(TypeId, "pool-a", Now),
            new PluginInstallation(Guid.NewGuid(), TypeId, "1.2.0", Guid.Empty, Now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var generations = Substitute.For<IClusterGenerations>();
        generations.Current.Returns((IGeneration?)null);
        var facts = new GenerationInstanceFacts(
            generations,
            new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());

        var installed = (await facts.LoadAsync(instance.Id, CancellationToken.None)).Facts;
        db.RemoveRange(db.PluginInstallations.Where(installation => installation.PluginTypeId == TypeId));
        db.Add(new PluginUninstallTombstone(TypeId));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var uninstalled = (await facts.LoadAsync(instance.Id, CancellationToken.None)).Facts;
        var unknown = (await facts.LoadAsync(Guid.NewGuid(), CancellationToken.None)).Facts;

        installed!.PoolId.Should().Be("pool-a");
        installed.Type!.InstalledVersion.Should().Be("1.2.0");
        InstanceRefusals.Of(instance.Id, installed, "pool-a").Should().BeNull();
        InstanceRefusals.Of(instance.Id, installed, "pool-b").Should().NotBeNull();
        InstanceRefusals.Of(instance.Id, uninstalled, "pool-a").Should().Contain("uninstalled");
        unknown.Should().BeNull();
    }
}
