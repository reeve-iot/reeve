using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Domain.Tests;

public sealed class BoundedTextTests
{
    private const string Pair = "\U0001F600";

    private static readonly DateTimeOffset Now = new(2026, 6, 4, 12, 0, 0, TimeSpan.Zero);

    public enum Column { CommandFailure, OnboardingFailure, TelemetryText, SessionDetail, OperationReason, PluginSyncError, BlueprintSyncError, WidgetSyncError, IndexSyncError }

    [Theory]
    [InlineData(Column.CommandFailure, 500)]
    [InlineData(Column.OnboardingFailure, 1024)]
    [InlineData(Column.TelemetryText, 500)]
    [InlineData(Column.SessionDetail, 500)]
    [InlineData(Column.OperationReason, 2000)]
    [InlineData(Column.PluginSyncError, 2000)]
    [InlineData(Column.BlueprintSyncError, 2000)]
    [InlineData(Column.WidgetSyncError, 2000)]
    [InlineData(Column.IndexSyncError, 2000)]
    public void Text_longer_than_its_column_is_cut_to_it_without_splitting_a_surrogate_pair(Column column, int limit)
    {
        Stored(column, new string('a', limit)).Should().Be(new string('a', limit));
        Stored(column, new string('a', limit + 100)).Should().Be(new string('a', limit));
        Stored(column, new string('a', limit - 2) + Pair + "tail").Should().Be(new string('a', limit - 2) + Pair);
        Stored(column, new string('a', limit - 1) + Pair + "tail").Should().Be(new string('a', limit - 1));
    }

    private static string? Stored(Column column, string text)
    {
        switch (column)
        {
            case Column.CommandFailure:
                var log = new DeviceCommandLog(Guid.NewGuid(), Guid.NewGuid(), null, "composite", null, CommandExecutionStatus.Pending, Now);
                log.Complete(CommandExecutionStatus.Failed, Now, text);
                return log.FailureReason;
            case Column.OnboardingFailure:
                var session = OnboardingSession.Create("session", Guid.NewGuid(), "matter", Guid.NewGuid(), Now);
                session.Fail(OnboardingFailureKind.Terminal, text, Now);
                return session.FailureReason;
            case Column.TelemetryText:
                return new TelemetrySample(Guid.NewGuid(), Guid.NewGuid(), Now, "mode", null, text, null, null, null).TextValue;
            case Column.SessionDetail:
                var diagnostics = WorkloadSessionDiagnostics.Create(Guid.NewGuid(), Now);
                diagnostics.RecordAttempt(default, text, Now);
                return diagnostics.LastAttemptDetail;
            case Column.OperationReason:
                var operation = new PluginOperation(PluginOperationKind.Install, "acme.matter", null, null, "1.0.0", Guid.NewGuid(), "replica-a", Now);
                operation.Conclude(PluginOperationOutcome.Failed, "failed", text, Now);
                return operation.Reason;
            case Column.PluginSyncError:
                var plugins = new PluginRepository(Guid.NewGuid(), "n", "n", null, true, default, Guid.NewGuid(), Now);
                plugins.MarkSyncError(text, Now);
                return plugins.LastSyncError;
            case Column.BlueprintSyncError:
                var blueprints = new BlueprintRepository(Guid.NewGuid(), "n", "https://github.com/o/r", "main", "/", null, true, BlueprintTrustLevel.Community, Guid.NewGuid(), Now);
                blueprints.MarkSyncError(text);
                return blueprints.LastSyncError;
            case Column.WidgetSyncError:
                var widgets = new WidgetRepository(Guid.NewGuid(), "n", "https://github.com/o/r", "main", "/", null, true, WidgetTrustLevel.Community, Guid.NewGuid(), Now);
                widgets.MarkSyncError(text);
                return widgets.LastSyncError;
            case Column.IndexSyncError:
                var index = new ResourceIndex(Guid.NewGuid(), "n", "https://github.com/o/r", "main", 1, null, Guid.NewGuid(), Now);
                index.MarkSyncError(text, Now);
                return index.LastSyncError;
            default:
                throw new ArgumentOutOfRangeException(nameof(column));
        }
    }
}
