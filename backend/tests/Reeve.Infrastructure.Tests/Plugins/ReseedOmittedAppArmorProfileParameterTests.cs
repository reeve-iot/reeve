using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ReseedOmittedAppArmorProfileParameterTests
{
    private const string Key = "security.appArmorProfile";
    private const string Profile = "reeve-bluetooth-host";

    private static IReadOnlyDictionary<string, string?> Reseed(
        IReadOnlyDictionary<string, string?> submitted, params string?[] stored)
        => WorkloadDeploymentParameters.ReseedOmittedValueParameter(
            Key,
            stored.Select((value, i) => ($"w{i}", (IReadOnlyDictionary<string, string?>)new Dictionary<string, string?> { [Key] = value })).ToList(),
            submitted,
            NullLogger.Instance);

    private static IReadOnlyDictionary<string, string?> Empty() => new Dictionary<string, string?>();

    [Fact]
    public void An_omitted_profile_is_carried_forward_when_the_workloads_agree()
        => Reseed(Empty(), Profile, $" {Profile} ", null).Should().ContainKey(Key).WhoseValue.Should().Be(Profile);

    [Fact]
    public void An_explicit_value_always_wins()
    {
        Reseed(new Dictionary<string, string?> { [Key] = "" }, Profile)[Key].Should().BeEmpty();
        Reseed(new Dictionary<string, string?> { [Key] = "other" }, Profile)[Key].Should().Be("other");
    }

    [Fact]
    public void Nothing_pinned_adds_nothing()
    {
        Reseed(Empty(), "", null, "  ").Should().NotContainKey(Key);
        Reseed(Empty()).Should().NotContainKey(Key);
    }

    [Fact]
    public void Disagreeing_rows_leave_the_submission_as_it_arrived()
        => Reseed(Empty(), Profile, "other").Should().NotContainKey(Key);
}
