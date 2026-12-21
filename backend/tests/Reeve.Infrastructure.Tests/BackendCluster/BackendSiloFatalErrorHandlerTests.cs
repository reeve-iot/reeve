using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BackendSiloFatalErrorHandlerTests
{
    [Fact]
    public void A_fatal_condition_is_logged_once_as_a_warning_and_ends_the_silo_without_ending_the_process()
    {
        var logs = new RecordingLoggerProvider();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new BackendSiloFatalErrorHandler(ended, logs.CreateLogger("fatal"));

        handler.OnFatalException(this, "KillMyselfLocally", new InvalidOperationException("declared dead"));

        ended.Task.IsCompletedSuccessfully.Should().BeTrue();
        logs.Entries.Should().ContainSingle().Which.Should().Match<(LogLevel Level, string Message)>(
            entry => entry.Level == LogLevel.Warning && entry.Message.Contains("KillMyselfLocally") && entry.Message.Contains("declared dead"));
    }

    [Fact]
    public void Every_exception_is_unexpected()
    {
        var handler = new BackendSiloFatalErrorHandler(new TaskCompletionSource(), new RecordingLoggerProvider().CreateLogger("fatal"));

        handler.IsUnexpected(new TimeoutException()).Should().BeTrue();
    }
}
