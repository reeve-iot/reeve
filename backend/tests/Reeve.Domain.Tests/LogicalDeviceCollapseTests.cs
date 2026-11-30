using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class LogicalDeviceCollapseTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Releasing_the_last_replaced_source_retires_the_device_towards_its_replacement()
    {
        var source = Source();
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Plug", null, source, Now);
        var replacement = Guid.NewGuid();

        var released = device.ReleaseReplacedSource(source.Id, replacement, Now.AddMinutes(1));

        released.Should().BeSameAs(source);
        device.Sources.Should().BeEmpty();
        device.IsRetired.Should().BeTrue();
        device.ReplacedByDeviceId.Should().Be(replacement);
    }

    [Fact]
    public void Releasing_one_of_several_sources_keeps_the_device_alive_and_contiguous()
    {
        var kept = Source();
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Plug", null, kept, Now);
        var replaced = Source();
        device.AttachSource(replaced, Now.AddSeconds(1));

        device.ReleaseReplacedSource(replaced.Id, Guid.NewGuid(), Now.AddMinutes(1));

        device.IsRetired.Should().BeFalse();
        device.Sources.Should().ContainSingle().Which.Should().BeSameAs(kept);
        device.Sources.Single().Priority.Should().Be(0);
    }

    [Fact]
    public void Releasing_a_source_the_device_does_not_hold_is_refused()
    {
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Plug", null, Source(), Now);

        var act = () => device.ReleaseReplacedSource(Guid.NewGuid(), Guid.NewGuid(), Now.AddMinutes(1));

        act.Should().Throw<SourceNotFoundDomainException>();
    }

    private static DeviceSource Source() => new(Guid.NewGuid(), Guid.NewGuid().ToString(), "Light", null, Now);
}
