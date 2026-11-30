using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class UndeclaredChannelWarningLogTests
{
    [Fact]
    public void Repeated_state_reports_log_once_per_source_channel_and_descriptor_change_rearms_warning()
    {
        var warnings = new UndeclaredChannelWarningLog();
        var logger = new CapturingLogger();
        var sourceId = Guid.NewGuid();
        var secondSourceId = Guid.NewGuid();

        Record(warnings, logger, sourceId, "descriptor-a", "switch.channels", 7);
        Record(warnings, logger, sourceId, "descriptor-a", "switch.channels", 7);
        Record(warnings, logger, sourceId, "descriptor-a", "switch.channels", 8);
        Record(warnings, logger, secondSourceId, "descriptor-a", "switch.channels", 7);
        Record(warnings, logger, secondSourceId, "descriptor-a", "switch.channels", 7);

        logger.Entries.Select(entry => (entry.SourceId, entry.CapabilityKey, entry.ChannelNumber))
            .Should().Equal((sourceId, "switch.channels", 7), (sourceId, "switch.channels", 8),
                (secondSourceId, "switch.channels", 7));

        Record(warnings, logger, sourceId, "descriptor-b", "switch.channels", 7);
        Record(warnings, logger, secondSourceId, "descriptor-a", "switch.channels", 7);

        logger.Entries.Count.Should().Be(4);
        logger.Entries.Last().ChannelNumber.Should().Be(7);
        logger.Entries.Last().SourceId.Should().Be(sourceId);
    }

    [Fact]
    public void Invalid_descriptor_warning_logs_once_until_descriptor_changes()
    {
        var warnings = new UndeclaredChannelWarningLog();
        var logger = new CapturingLogger();
        var sourceId = Guid.NewGuid();

        warnings.LogIfNew(sourceId.ToString(), "invalid-descriptor-a", "invalid:switch.channels",
            () => logger.LogWarning("Invalid descriptor for {SourceId}, capability {CapabilityKey}, channel {ChannelNumber}.", sourceId, "switch.channels", -1));
        warnings.LogIfNew(sourceId.ToString(), "invalid-descriptor-a", "invalid:switch.channels",
            () => logger.LogWarning("Invalid descriptor for {SourceId}, capability {CapabilityKey}, channel {ChannelNumber}.", sourceId, "switch.channels", -1));
        warnings.LogIfNew(sourceId.ToString(), "invalid-descriptor-b", "invalid:switch.channels",
            () => logger.LogWarning("Invalid descriptor for {SourceId}, capability {CapabilityKey}, channel {ChannelNumber}.", sourceId, "switch.channels", -1));

        logger.Entries.Should().HaveCount(2);
    }

    private static void Record(UndeclaredChannelWarningLog warnings, CapturingLogger logger, Guid sourceId,
        string descriptor, string capabilityKey, int number) =>
        warnings.LogIfNew(sourceId.ToString(), descriptor, $"state:{capabilityKey}:{number}",
            () => logger.LogWarning("Channel state anomaly for source {SourceId}, capability {CapabilityKey}: state number {ChannelNumber} is not declared by its descriptor and is ignored.",
                sourceId, capabilityKey, number));

    private sealed class CapturingLogger : ILogger
    {
        public List<Warning> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning) return;
            var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(pair => pair.Key, pair => pair.Value)
                : new Dictionary<string, object?>();
            Entries.Add(new Warning(
                (Guid)properties["SourceId"]!,
                (string)properties["CapabilityKey"]!,
                (int)properties["ChannelNumber"]!));
        }
    }

    private sealed record Warning(Guid SourceId, string CapabilityKey, int ChannelNumber);
}
