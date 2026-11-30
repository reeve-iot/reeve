using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginInstanceManagerStartOutcomeTests : PluginInstanceManagerExitTestBase
{
    [Fact]
    public async Task A_start_cancelled_at_the_gate_is_a_cancellation_and_writes_nothing()
    {
        var manager = NewManager(new StubFactory());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var result = await manager.StartInstanceWithResultAsync(_instanceId, cancelled.Token);

        result.Should().Be(new CallResult.Cancelled());
        _records.Get(_instanceId).Should().BeNull();
        await manager.Invoking(m => m.StartInstanceAsync(_instanceId, cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void A_compatibility_fault_names_the_pin_only_when_its_own_release_was_judged()
    {
        PluginInstanceManager.AttributedVersion(Release("1.0.0"), "1.0.0").Should().Be("1.0.0");
        PluginInstanceManager.AttributedVersion(Release("2.0.0"), "1.0.0").Should().BeNull("the newest release was judged");
        PluginInstanceManager.AttributedVersion(Release("2.0.0"), null).Should().BeNull("no pin names what runs");
    }

    [Fact]
    public void Compatibility_is_judged_by_the_pinned_release_and_otherwise_by_the_newest()
    {
        var newest = Release("2.0.0");
        var pinned = Release("1.0.0");

        PluginInstanceManager.JudgedRelease([newest, pinned], "1.0.0").Should().BeSameAs(pinned);
        PluginInstanceManager.JudgedRelease([newest, pinned], "9.9.9").Should().BeSameAs(newest);
        PluginInstanceManager.JudgedRelease([newest, pinned], null).Should().BeSameAs(newest);
        PluginInstanceManager.JudgedRelease([], "1.0.0").Should().BeNull();
    }

    [Fact]
    public void A_start_is_judged_by_the_installation_records_manifest_when_it_is_the_installed_version()
    {
        var record = new Reeve.Domain.Entities.PluginInstallation(
            Guid.NewGuid(), "acme", "1.0.0", Guid.Empty, DateTimeOffset.UnixEpoch);
        record.SetArtifactSnapshot(new string('a', 64), """{"pluginTypeId":"acme"}""");

        PluginInstanceManager.InstalledSnapshotFor(record, "1.0.0").Should().Be("""{"pluginTypeId":"acme"}""");
        PluginInstanceManager.InstalledSnapshotFor(record, "2.0.0").Should().BeNull("another version is the release rows' to judge");
        PluginInstanceManager.InstalledSnapshotFor(record, null).Should().BeNull();
        PluginInstanceManager.InstalledSnapshotFor(null, "1.0.0").Should().BeNull();
    }

    [Theory]
    [InlineData(typeof(IOException), true)]
    [InlineData(typeof(FileNotFoundException), true)]
    [InlineData(typeof(UnauthorizedAccessException), true)]
    [InlineData(typeof(FileLoadException), false)]
    [InlineData(typeof(BadImageFormatException), false)]
    public void A_file_the_host_could_not_read_names_no_version_and_a_bad_one_names_its_pin(Type exceptionType, bool isRead)
    {
        PluginInstanceManager.IsReadFailure((Exception)Activator.CreateInstance(exceptionType)!).Should().Be(isRead);
    }

    [Fact]
    public void Discovery_reports_a_registration_that_threw()
    {
        var scan = PluginFactoryDiscovery.ScanAssembly(
            typeof(ThrowingRegistration).Assembly, "test.dll", NullLogger.Instance);

        scan.RegistrationFailures.Should().ContainSingle(f => f.Contains(nameof(ThrowingRegistration)) && f.Contains("registration broke"));
    }
}
