using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Workflows.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Debugging;

public sealed class WorkflowRunDebuggerCutTests
{
    private const int Mebibyte = 1024 * 1024;

    [Fact]
    public void A_payload_of_a_mebibyte_is_sent_as_it_is()
    {
        var payload = $"\"{new string('x', Mebibyte - 2)}\"";

        WorkflowRunDebugger.Cut(payload).Should().BeSameAs(payload);
    }

    [Fact]
    public void A_payload_over_a_mebibyte_of_UTF8_is_replaced_by_its_size()
    {
        var payload = $"\"{new string('ż', Mebibyte / 2)}\"";

        using var sent = JsonDocument.Parse(WorkflowRunDebugger.Cut(payload));

        sent.RootElement.GetProperty("_truncated").GetBoolean().Should().BeTrue();
        sent.RootElement.GetProperty("_original_size_bytes").GetInt32().Should().Be(Mebibyte + 2);
    }
}
