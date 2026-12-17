using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;

namespace Reeve.Api.Tests.Controllers;

public sealed class SystemPluginsDetailWireTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void A_box_with_no_unhealthy_instance_sends_only_the_keys_an_older_tab_knows()
    {
        var box = new SystemStatusBox("plugins", "Ok", "3 instances healthy", new SystemPluginsDetail([], []));

        var detail = JsonSerializer.SerializeToElement(box, Web).GetProperty("detail");

        detail.EnumerateObject().Select(property => property.Name).Should().Equal("faults", "waitingForSecrets");
    }

    [Fact]
    public void An_unhealthy_instance_is_listed()
    {
        var issue = new SystemPluginHealthIssue(null, Guid.NewGuid(), "Unhealthy", "Its adapter session is not connected.", "Session");
        var box = new SystemStatusBox("plugins", "Attention", "2 instances healthy · 1 unhealthy",
            new SystemPluginsDetail([], []) { Unhealthy = [issue] });

        var detail = JsonSerializer.SerializeToElement(box, Web).GetProperty("detail");

        detail.GetProperty("unhealthy").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public void The_supervisor_state_of_an_instance_is_sent_only_when_a_supervisor_holds_one()
    {
        var plain = new SystemPluginHealthIssue(null, Guid.NewGuid(), "Unhealthy", null, "Plugin");
        var supervised = plain with { SupervisorState = "BackingOff" };
        var fault = new SystemPluginFault("backend-0", Guid.NewGuid(), "type", "broke");

        JsonSerializer.SerializeToElement(plain, Web).TryGetProperty("supervisorState", out _).Should().BeFalse();
        JsonSerializer.SerializeToElement(supervised, Web).GetProperty("supervisorState").GetString().Should().Be("BackingOff");
        JsonSerializer.SerializeToElement(fault, Web).TryGetProperty("supervisorState", out _).Should().BeFalse();
        JsonSerializer.SerializeToElement(fault with { SupervisorState = "Refused" }, Web).GetProperty("supervisorState").GetString().Should().Be("Refused");
    }
}
