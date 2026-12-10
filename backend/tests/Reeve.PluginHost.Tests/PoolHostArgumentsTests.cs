using AwesomeAssertions;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class PoolHostArgumentsTests
{
    private const string Replica = "6f0c1d3e-2b4a-4c5d-8e7f-0a1b2c3d4e5f";

    [Fact]
    public void The_four_options_parse_in_any_order()
    {
        var parsed = PoolHostArguments.TryParse(["--out", "8", "--replica", Replica, "--in", "7", "--pool", "default"], out var arguments, out var error);

        parsed.Should().BeTrue();
        error.Should().BeNull();
        arguments.Should().Be(new PoolHostArguments("default", Guid.Parse(Replica), "7", "8"));
    }

    [Theory]
    [InlineData("--pool")]
    [InlineData("--replica")]
    [InlineData("--in")]
    [InlineData("--out")]
    public void A_missing_option_is_named(string option)
    {
        var args = new List<string> { "--pool", "default", "--replica", Replica, "--in", "7", "--out", "8" };
        var at = args.IndexOf(option);
        args.RemoveRange(at, 2);

        var parsed = PoolHostArguments.TryParse(args, out var arguments, out var error);

        parsed.Should().BeFalse();
        arguments.Should().BeNull();
        error.Should().Contain(option);
    }

    [Fact]
    public void No_arguments_name_the_variables_that_select_the_mode_that_connects_to_a_backend()
    {
        var parsed = PoolHostArguments.TryParse([], out var arguments, out var error);

        parsed.Should().BeFalse();
        arguments.Should().BeNull();
        error.Should().Contain("REEVE_POOL_ID").And.Contain("REEVE_POOL_URL").And.Contain("REEVE_POOL_FILES_DIR").And.Contain("REEVE_POOL_TOKEN").And.Contain("connects to a backend");
        error.Should().NotContain("--pool is required").And.NotContain("is required");
    }

    [Fact]
    public void With_an_argument_given_the_option_texts_are_the_same_as_without_the_variables()
    {
        var parsed = PoolHostArguments.TryParse(["--replica", Replica], out _, out var error);

        parsed.Should().BeFalse();
        error.Should().Be("The option --pool is required.");
    }

    [Fact]
    public void An_option_without_a_value_counts_as_missing()
    {
        var parsed = PoolHostArguments.TryParse(["--pool", "default", "--replica", Replica, "--in", "7", "--out"], out _, out var error);

        parsed.Should().BeFalse();
        error.Should().Contain("--out");
    }

    [Fact]
    public void The_first_missing_option_in_the_fixed_order_is_named()
    {
        var parsed = PoolHostArguments.TryParse(["--pool", "default"], out _, out var error);

        parsed.Should().BeFalse();
        error.Should().Contain("--replica");
    }

    [Fact]
    public void A_replica_that_is_not_a_guid_is_refused()
    {
        var parsed = PoolHostArguments.TryParse(["--pool", "default", "--replica", "nope", "--in", "7", "--out", "8"], out _, out var error);

        parsed.Should().BeFalse();
        error.Should().Contain("--replica");
    }

    [Theory]
    [InlineData("Default")]
    [InlineData("a b")]
    [InlineData("")]
    [InlineData("-")]
    [InlineData("a-")]
    [InlineData("-a")]
    public void A_pool_id_outside_the_pattern_is_refused(string id)
    {
        var parsed = PoolHostArguments.TryParse(["--pool", id, "--replica", Replica, "--in", "7", "--out", "8"], out _, out var error);

        parsed.Should().BeFalse();
        error.Should().Contain("--pool");
    }

    [Fact]
    public void An_option_given_twice_is_refused()
    {
        var parsed = PoolHostArguments.TryParse(["--pool", "default", "--pool", "other", "--replica", Replica, "--in", "7", "--out", "8"], out _, out var error);

        parsed.Should().BeFalse();
        error.Should().Contain("--pool");
    }

    [Fact]
    public void An_unknown_option_is_refused()
    {
        var parsed = PoolHostArguments.TryParse(["--pool", "default", "--replica", Replica, "--in", "7", "--out", "8", "--verbose", "1"], out _, out var error);

        parsed.Should().BeFalse();
        error.Should().Contain("--verbose");
    }

    [Fact]
    public void An_unknown_option_is_reported_before_a_duplicate()
    {
        var parsed = PoolHostArguments.TryParse(["--pool", "a", "--pool", "b", "--verbose", "1", "--replica", Replica, "--in", "7", "--out", "8"], out _, out var error);

        parsed.Should().BeFalse();
        error.Should().Contain("--verbose");
    }

    [Fact]
    public void A_duplicate_is_reported_before_a_missing_option()
    {
        var parsed = PoolHostArguments.TryParse(["--out", "8", "--out", "9", "--pool", "default"], out _, out var error);

        parsed.Should().BeFalse();
        error.Should().Contain("--out").And.Contain("more than once");
    }

    [Fact]
    public void A_missing_option_is_reported_before_an_invalid_value()
    {
        var parsed = PoolHostArguments.TryParse(["--pool", "Bad Id", "--replica", Replica, "--in", "7"], out _, out var error);

        parsed.Should().BeFalse();
        error.Should().Contain("--out").And.Contain("required");
    }

    [Theory]
    [InlineData("--in", "abc")]
    [InlineData("--in", "-1")]
    [InlineData("--in", "1.5")]
    [InlineData("--in", "99999999999")]
    [InlineData("--out", "abc")]
    [InlineData("--out", "-1")]
    [InlineData("--out", "1.5")]
    [InlineData("--out", "")]
    public void A_handle_that_is_not_a_non_negative_integer_is_refused(string option, string value)
    {
        var args = new List<string> { "--pool", "default", "--replica", Replica, "--in", "7", "--out", "8" };
        args[args.IndexOf(option) + 1] = value;

        var parsed = PoolHostArguments.TryParse(args, out _, out var error);

        parsed.Should().BeFalse();
        error.Should().Contain(option);
    }
}
