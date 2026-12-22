using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class InstanceRowReadTests
{
    private const string TypeId = "acme.lamp";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_row_and_the_assignment_of_an_instance_decide_whether_a_pool_is_served_and_the_installation_names_its_version()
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
        var facts = new GenerationInstanceFacts(
            new FakePluginConfigView(),
            new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());

        var installed = (await facts.LoadAsync(instance.Id, CancellationToken.None)).Facts;
        db.RemoveRange(db.PluginInstallations.Where(installation => installation.PluginTypeId == TypeId));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var uninstalled = (await facts.LoadAsync(instance.Id, CancellationToken.None)).Facts;
        var unknown = (await facts.LoadAsync(Guid.NewGuid(), CancellationToken.None)).Facts;

        installed!.PoolId.Should().Be("pool-a");
        installed.Type!.InstalledVersion.Should().Be("1.2.0");
        InstanceRefusals.Of(instance.Id, installed, "pool-a").Should().BeNull();
        InstanceRefusals.Of(instance.Id, installed, "pool-b").Should().NotBeNull();
        uninstalled!.Type.Should().BeNull();
        unknown.Should().BeNull();
    }
}
