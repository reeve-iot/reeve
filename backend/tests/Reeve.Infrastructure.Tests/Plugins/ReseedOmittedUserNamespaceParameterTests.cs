using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ReseedOmittedUserNamespaceParameterTests
{
    private const string Key = "security.userNamespace";

    private static IReadOnlyDictionary<string, string?> Reseed(
        IReadOnlyDictionary<string, string?> submitted, params string?[] stored)
        => WorkloadDeploymentParameters.ReseedOmittedFlagParameter(
            Key,
            stored.Select((value, i) => ($"w{i}", (IReadOnlyDictionary<string, string?>)new Dictionary<string, string?> { [Key] = value })).ToList(),
            submitted,
            NullLogger.Instance);

    private static IReadOnlyDictionary<string, string?> Empty() => new Dictionary<string, string?>();

    [Fact]
    public void An_omitted_key_is_reseeded_when_every_stored_value_is_true()
        => Reseed(Empty(), "true", "True", null).Should().ContainKey(Key).WhoseValue.Should().Be("true");

    [Fact]
    public void Blank_stored_values_do_not_disagree_with_true_values()
        => Reseed(Empty(), "true", "  ").Should().ContainKey(Key).WhoseValue.Should().Be("true");

    [Fact]
    public void An_explicit_value_always_wins()
        => Reseed(new Dictionary<string, string?> { [Key] = "false" }, "true")[Key].Should().Be("false");

    [Fact]
    public void Stored_off_or_nothing_stored_adds_nothing()
    {
        Reseed(Empty(), "false").Should().NotContainKey(Key);
        Reseed(Empty(), null, "  ").Should().NotContainKey(Key);
        Reseed(Empty()).Should().NotContainKey(Key);
    }

    [Fact]
    public void Disagreeing_rows_leave_the_submission_as_it_arrived()
        => Reseed(Empty(), "true", "false").Should().NotContainKey(Key);
}
