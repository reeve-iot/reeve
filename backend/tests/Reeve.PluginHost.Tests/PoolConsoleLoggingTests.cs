using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Reeve.PluginHost.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PoolConsoleCollection
{
    public const string Name = "pool-console";
}

[Collection(PoolConsoleCollection.Name)]
public sealed class PoolConsoleLoggingTests
{
    [Fact]
    public void A_pool_that_connects_starts_each_line_with_a_utc_timestamp()
    {
        var line = LoggedLine(utcTimestamp: true, "a pool line");

        var stamp = line[..line.IndexOf(' ', StringComparison.Ordinal)];
        stamp.Should().EndWith("Z");
        DateTime.TryParseExact(stamp, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out _).Should().BeTrue();
        line.Should().EndWith("a pool line");
    }

    [Fact]
    public void A_pool_the_backend_starts_writes_lines_without_a_timestamp()
    {
        var line = LoggedLine(utcTimestamp: false, "a pool line");

        line.Should().StartWith("info: ").And.EndWith("a pool line");
    }

    private static string LoggedLine(bool utcTimestamp, string message)
    {
        var captured = new StringWriter();
        var previous = Console.Error;
        Console.SetError(captured);
        try
        {
            using var factory = PoolConsoleLogging.Create(utcTimestamp);
            factory.CreateLogger("Pool").LogInformation("{Message}", message);
        }
        finally
        {
            Console.SetError(previous);
        }

        return captured.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Single(line => line.Contains(message, StringComparison.Ordinal)).TrimEnd('\r');
    }
}
