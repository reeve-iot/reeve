using AwesomeAssertions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads;
using Reeve.PluginAbstractions.Repairs;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadDiagnosticsSeverityMapTests
{
    private static readonly IReadOnlyDictionary<WorkloadDiagnosticSeverity, IssueSeverity> Expected =
        new Dictionary<WorkloadDiagnosticSeverity, IssueSeverity>
        {
            [WorkloadDiagnosticSeverity.Info] = IssueSeverity.Info,
            [WorkloadDiagnosticSeverity.Warning] = IssueSeverity.Warning,
            [WorkloadDiagnosticSeverity.Error] = IssueSeverity.Error,
            [WorkloadDiagnosticSeverity.Critical] = IssueSeverity.Critical,
        };

    [Fact]
    public void Every_library_severity_maps_explicitly()
    {
        var members = Enum.GetValues<WorkloadDiagnosticSeverity>();

        members.Should().NotBeEmpty().And.OnlyContain(m => Expected.ContainsKey(m),
            "a severity added without a mapping decision would silently fall to the default arm");

        foreach (var member in members)
        {
            WorkloadDiagnosticsSinkFactory.Map(member).Should().Be(Expected[member],
                "the mapping of {0} is fixed by the table above", member);
        }
    }

    [Fact]
    public void An_unmapped_severity_is_loud_rather_than_silent()
    {
        WorkloadDiagnosticsSinkFactory.Map((WorkloadDiagnosticSeverity)99).Should().Be(IssueSeverity.Error);
    }
}

public class WorkloadDiagnosticsSinkForwardingTests
{
    private sealed class RecordingRegistry : Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry
    {
        public string? Code;
        public Reeve.PluginAbstractions.Repairs.IssueSeverity Severity;
        public string? Message;
        public string? FixHint;
        public string? RepairFlowId;
        public IReadOnlyDictionary<string, object?>? Metadata;
        public string? ClearedCode;

        public Task RaiseIssueAsync(
            string code,
            Reeve.PluginAbstractions.Repairs.IssueSeverity severity,
            string message,
            string? fixHint = null,
            string? repairFlowId = null,
            IReadOnlyDictionary<string, object?>? metadata = null,
            CancellationToken cancellationToken = default)
        {
            (Code, Severity, Message, FixHint, RepairFlowId, Metadata) =
                (code, severity, message, fixHint, repairFlowId, metadata);
            return Task.CompletedTask;
        }

        public Task RaiseIssueAsync(Reeve.PluginAbstractions.Repairs.IssueReport report, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ClearIssueAsync(string code, CancellationToken cancellationToken = default)
        {
            ClearedCode = code;
            return Task.CompletedTask;
        }

        public Task ClearIssueAsync(string code, string? subject, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task Every_field_of_a_diagnostic_reaches_the_registry_slot_it_names()
    {
        var registry = new RecordingRegistry();
        var sink = Reeve.Infrastructure.Workloads.WorkloadDiagnosticsSinkFactory.SinkOver(registry);

        await sink.RaiseAsync(new WorkloadDiagnostic
        {
            Code = "workloads.protocol.floor",
            Severity = WorkloadDiagnosticSeverity.Error,
            Message = "the candidate raises minSupported past the installed version",
            FixHint = "update the adapter before the module",
            RepairFlowId = "workloads.protocol.repair",
            Metadata = new Dictionary<string, object?> { ["instanceId"] = "abc" },
        });

        registry.Code.Should().Be("workloads.protocol.floor");
        registry.Severity.Should().Be(Reeve.PluginAbstractions.Repairs.IssueSeverity.Error);
        registry.Message.Should().Be("the candidate raises minSupported past the installed version");
        registry.FixHint.Should().Be("update the adapter before the module");
        registry.RepairFlowId.Should().Be("workloads.protocol.repair");
        registry.Metadata.Should().ContainKey("instanceId");
    }

    [Fact]
    public async Task A_clear_carries_the_code_and_nothing_else()
    {
        var registry = new RecordingRegistry();

        await Reeve.Infrastructure.Workloads.WorkloadDiagnosticsSinkFactory
            .SinkOver(registry).ClearAsync("workloads.protocol.floor");

        registry.ClearedCode.Should().Be("workloads.protocol.floor");
        registry.Code.Should().BeNull("a clear must not also raise");
    }
}
