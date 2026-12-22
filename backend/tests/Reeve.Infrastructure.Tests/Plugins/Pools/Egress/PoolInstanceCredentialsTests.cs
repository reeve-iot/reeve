using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

public sealed class PoolInstanceCredentialsTests : IDisposable
{
    private const string TypeId = "fixture.plugin";

    private readonly Guid instance = Guid.NewGuid();
    private readonly DirectoryInfo keys = Directory.CreateTempSubdirectory("egress-keys");
    private readonly ScriptedInstanceFacts facts = new();
    private readonly ScriptedInstanceAssembly assembly = new();
    private readonly PooledInstanceHosts hosts;
    private readonly PoolEgressGrants grants = new(NullLogger<PoolEgressGrants>.Instance);
    private readonly PoolInstanceCredentials issuing;
    private readonly PoolInstanceCredentials checking;

    public PoolInstanceCredentialsTests()
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("replica-b");
        hosts = new PooledInstanceHosts(
            facts, assembly, new PooledBindings([grants], NullLogger<PooledBindings>.Instance), replica, TimeProvider.System, NullLogger<PooledInstanceHosts>.Instance);
        assembly.BeforeBuilt = () =>
        {
            var gate = new PluginEgressGate(
                new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["*.example.test"])), LanOnlyThroughOwnerAddresses: false),
                TypeId, instance, instance, NullLogger.Instance, new OpenEgressAlerts(), null, 1024);
            assembly.Built[^1].Services.TryGet<PluginEgressGate>().Returns(gate);
            return Task.CompletedTask;
        };
        issuing = OnReplica();
        checking = OnReplica();
        facts.Publish(Facts("pool-a"));
    }

    public void Dispose() => keys.Delete(recursive: true);

    [Fact]
    public async Task A_password_issued_by_one_replica_is_accepted_by_another_that_never_started_the_instance()
    {
        var grant = await AuthenticateAsync(issuing.Issue(instance, "pool-a"));

        grant!.SubjectId.Should().Be(instance);
        grant.Gate.Admits("api.example.test", 443).Should().BeTrue();
        grant.Gate.Admits("elsewhere.test", 443).Should().BeFalse();
    }

    [Fact]
    public async Task Connections_of_one_instance_share_its_limits()
    {
        var credentials = issuing.Issue(instance, "pool-a");

        (await AuthenticateAsync(credentials)).Should().BeSameAs(await AuthenticateAsync(credentials));
    }

    [Fact]
    public async Task The_name_or_the_password_of_another_instance_is_refused()
    {
        var own = issuing.Issue(instance, "pool-a");
        var other = issuing.Issue(Guid.NewGuid(), "pool-a");

        (await AuthenticateAsync(own with { Password = other.Password })).Should().BeNull();
        (await AuthenticateAsync(other with { Password = own.Password })).Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64url!")]
    [InlineData("AAAA")]
    public async Task A_password_that_no_replica_issued_is_refused_before_anything_is_read(string password)
    {
        facts.Memory = null;

        (await AuthenticateAsync(new PoolEgressCredentials(instance.ToString("N"), password))).Should().BeNull();

        facts.Reads.Should().Be(0);
    }

    [Fact]
    public async Task The_password_of_the_old_pool_is_refused_after_a_move()
    {
        var old = issuing.Issue(instance, "pool-a");
        facts.Publish(Facts("pool-b"));

        (await AuthenticateAsync(old)).Should().BeNull();
        (await AuthenticateAsync(issuing.Issue(instance, "pool-b"))).Should().NotBeNull();
    }

    [Fact]
    public async Task Disabling_the_instance_closes_its_connections_and_refuses_new_ones()
    {
        var credentials = issuing.Issue(instance, "pool-a");
        var open = (await AuthenticateAsync(credentials))!;

        facts.Publish(Facts("pool-a") with { IsEnabled = false });

        open.Closed.IsCancellationRequested.Should().BeTrue();
        (await AuthenticateAsync(credentials)).Should().BeNull();
    }

    [Fact]
    public void The_password_of_the_longest_pool_id_fits_into_the_proxy_protocol()
    {
        var credentials = issuing.Issue(instance, new string('p', 63));

        Encoding.UTF8.GetByteCount(credentials.Password).Should().BeLessThanOrEqualTo(byte.MaxValue);
    }

    private static InstanceRowFacts Facts(string poolId) => new(TypeId, true, 1, null, poolId, PluginGrantTypeState.None);

    private PoolInstanceCredentials OnReplica() =>
        new(DataProtectionProvider.Create(keys, builder => builder.SetApplicationName("reeve")), () => hosts, grants);

    private Task<PoolEgressGrant?> AuthenticateAsync(PoolEgressCredentials credentials) =>
        checking.AuthenticateAsync(Encoding.UTF8.GetBytes(credentials.Username), Encoding.UTF8.GetBytes(credentials.Password), CancellationToken.None);
}
