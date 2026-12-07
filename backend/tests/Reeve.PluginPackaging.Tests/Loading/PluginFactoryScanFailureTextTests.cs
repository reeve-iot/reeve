using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginPackaging.Loading;
using Xunit;

namespace Reeve.PluginPackaging.Tests.Loading;

public sealed class PluginFactoryScanFailureTextTests
{
    private const int Limit = 2048;

    [Fact]
    public void A_partial_load_cause_longer_than_the_limit_is_logged_cut_at_the_limit()
    {
        var assembly = new UnloadableTypesAssembly("partial", [new InvalidOperationException(new string('x', Limit * 2))], typeof(object), null);
        var logger = new RecordingLogger();

        PluginFactoryScan.ReportPartialLoad(assembly, logger);

        logger.Messages.Should().ContainSingle().Which.Should().EndWith($"({new string('x', Limit)})");
    }

    [Fact]
    public void A_partial_load_cause_within_the_limit_is_logged_whole()
    {
        var assembly = new UnloadableTypesAssembly("partial", [new InvalidOperationException("short cause")], typeof(object), null);
        var logger = new RecordingLogger();

        PluginFactoryScan.ReportPartialLoad(assembly, logger);

        logger.Messages.Should().ContainSingle().Which.Should().EndWith("(short cause)");
    }

    [Fact]
    public void A_missing_file_cause_is_named_by_its_simple_file_name()
    {
        var assembly = new UnloadableTypesAssembly("none", [new FileNotFoundException("Could not load file", "/plugins/Missing.Dependency.dll")]);

        var refusal = Assert.Throws<PluginLoadException>(() => PluginFactoryScan.TypesAssignableTo(assembly, typeof(object)));

        refusal.Code.Should().Be(PluginLoadCodes.AssemblyNotLoadable);
        refusal.Message.Should().Be("The assembly none has types that cannot be loaded: FileNotFoundException: Missing.Dependency.dll");
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
