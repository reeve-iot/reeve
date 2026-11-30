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
}
