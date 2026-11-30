using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Workloads.Managed;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Managed;

public sealed class IgnoredStorageClassSettingReporterTests
{
    [Fact]
    public async Task The_ignored_setting_is_reported_as_invalid_managed_configuration_naming_it()
    {
        var reporter = new ManagedConfigurationReporter(new FakeTimeProvider());

        await new IgnoredStorageClassSettingReporter(reporter).StartAsync(CancellationToken.None);

        var open = reporter.Open.Should().ContainSingle().Subject;
        open.Feature.Should().Be("Workloads:DefaultStorageClassName");
        open.Reason.Should().Contain("Workloads:DefaultStorageClassName").And.Contain("Managed:WorkloadProviders");
    }
}
