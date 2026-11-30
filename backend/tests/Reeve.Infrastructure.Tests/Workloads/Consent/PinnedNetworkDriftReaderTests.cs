using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Providers;

namespace Reeve.Infrastructure.Tests.Workloads.Consent;

public sealed class PinnedNetworkDriftReaderTests
{
    private static readonly WorkloadProviderId Provider = WorkloadProviderId.Parse("kubernetes");
    private static readonly DateTimeOffset At = new(2026, 9, 18, 7, 0, 0, TimeSpan.Zero);

    private readonly NetworkAttachmentRig network = new();

    private static WorkloadAttachmentPin Pin(params string[] names)
        => new() { Mode = WorkloadNetworkMode.OperatorNetwork, AttachmentNames = names };

    private static WorkloadInstance Instance(WorkloadAttachmentPin? pin = null)
    {
        var instance = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "acme.matter", "adapter", At);
        instance.PinAttachment(pin, At);
        return instance;
    }

    [Fact]
    public async Task A_pinned_attachment_that_is_missing_is_drift_naming_it()
    {
        network.Existence = _ => WorkloadAttachmentExistence.Read(["lan-matter-adapter"]);

        var drift = await network.DriftReader().ReadAsync(Instance(Pin("lan-matter-adapter")), null, Provider, CancellationToken.None);

        drift.Should().NotBeNull();
        drift!.Attachments.Should().Equal("lan-matter-adapter");
        drift.Explanation.Should().Contain("'lan-matter-adapter' no longer exists").And.Contain("Recreate the attachment");
        network.ExistenceReads.Should().ContainSingle().Which.Should().Equal("lan-matter-adapter");
    }

    [Fact]
    public async Task Only_the_missing_attachments_are_named()
    {
        network.Existence = _ => WorkloadAttachmentExistence.Read(["net-b"]);

        var drift = await network.DriftReader().ReadAsync(Instance(Pin("net-a", "net-b")), null, Provider, CancellationToken.None);

        drift!.Attachments.Should().Equal("net-b");
    }

    [Fact]
    public async Task A_pinned_attachment_that_exists_is_not_drift()
    {
        var drift = await network.DriftReader().ReadAsync(Instance(Pin("net-a")), null, Provider, CancellationToken.None);

        drift.Should().BeNull("drift is judged by name and existence, never by the configuration digest");
        network.ExistenceReads.Should().ContainSingle();
    }

    public static TheoryData<string> Unanswered => new() { "unreadable", "not applicable", "throws" };

    [Theory]
    [MemberData(nameof(Unanswered))]
    public async Task An_existence_read_that_does_not_answer_is_not_drift(string answer)
    {
        network.Existence = _ => answer switch
        {
            "unreadable" => WorkloadAttachmentExistence.Unreadable("the API server could not be reached"),
            "not applicable" => WorkloadAttachmentExistence.NotApplicable("driven by hand"),
            _ => throw new HttpRequestException("connection reset"),
        };

        var drift = await network.DriftReader().ReadAsync(Instance(Pin("net-a")), null, Provider, CancellationToken.None);

        drift.Should().BeNull();
        network.ExistenceReads.Should().ContainSingle();
    }

    [Fact]
    public async Task An_unregistered_provider_is_not_drift()
    {
        network.Registry.TryResolve(Provider).Returns((IWorkloadProvider?)null);

        var drift = await network.DriftReader().ReadAsync(Instance(Pin("net-a")), null, Provider, CancellationToken.None);

        drift.Should().BeNull();
        network.ExistenceReads.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancellation_propagates()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        network.Existence = _ => throw new OperationCanceledException(cancelled.Token);

        var read = () => network.DriftReader().ReadAsync(Instance(Pin("net-a")), null, Provider, cancelled.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task No_pin_and_no_fallback_is_nothing_to_compare()
    {
        var drift = await network.DriftReader().ReadAsync(Instance(), null, Provider, CancellationToken.None);

        drift.Should().BeNull();
        network.ExistenceReads.Should().BeEmpty("there was no network to read");
    }

    [Fact]
    public async Task Without_a_pin_on_the_instance_the_fallback_pin_is_compared()
    {
        network.Existence = _ => WorkloadAttachmentExistence.Read(["net-a"]);

        var drift = await network.DriftReader().ReadAsync(Instance(), Pin("net-a"), Provider, CancellationToken.None);

        drift.Should().NotBeNull();
        drift!.Attachments.Should().Equal("net-a");
    }

    [Fact]
    public async Task The_instances_own_pin_wins_over_the_fallback()
    {
        var drift = await network.DriftReader().ReadAsync(Instance(Pin("net-a")), Pin("net-b"), Provider, CancellationToken.None);

        drift.Should().BeNull();
        network.ExistenceReads.Should().ContainSingle().Which.Should().Equal(new[] { "net-a" }, "the instance's own pin names the attachments");
    }
}
