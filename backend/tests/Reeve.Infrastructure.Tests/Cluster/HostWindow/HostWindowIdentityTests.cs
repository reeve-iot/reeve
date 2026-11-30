using System.Reflection;
using System.Reflection.Emit;
using AwesomeAssertions;
using Reeve.Infrastructure.Cluster.HostWindow;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.HostWindow;

public sealed class HostWindowIdentityTests
{
    private static Assembly HostStampedWith(params (string Key, string Value)[] metadata)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName($"host-{Guid.NewGuid():N}"), AssemblyBuilderAccess.Run);
        var constructor = typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!;
        foreach (var (key, value) in metadata)
        {
            assembly.SetCustomAttribute(new CustomAttributeBuilder(constructor, [key, value]));
        }

        return assembly;
    }

    [Fact]
    public void The_roll_from_is_the_value_stamped_into_the_host_assembly()
        => HostWindowIdentity.Read("8.1.0", HostStampedWith(("Other", "x"), ("ReeveRollFrom", "8.0.0"))).Should().Be(new HostWindowIdentity("8.1.0", "8.0.0"));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_stamp_is_unset(string stamped)
        => HostWindowIdentity.Read("8.1.0", HostStampedWith(("ReeveRollFrom", stamped))).RollFrom.Should().BeNull();

    [Fact]
    public void An_assembly_with_no_stamp_has_no_roll_from()
        => HostWindowIdentity.Read("8.1.0", HostStampedWith()).RollFrom.Should().BeNull();

    [Fact]
    public void A_process_that_never_joins_is_marked_so()
    {
        HostWindowIdentity.Read("8.1.0", HostStampedWith(), joinsCluster: false).JoinsCluster.Should().BeFalse();
        HostWindowIdentity.Read("8.1.0", HostStampedWith()).JoinsCluster.Should().BeTrue();
    }
}
