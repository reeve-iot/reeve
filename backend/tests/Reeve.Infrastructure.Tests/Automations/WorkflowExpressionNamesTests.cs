using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowExpressionNamesTests : IDisposable
{
    private const string Typed = "\\\"zażółć é\\\" != \\\"&\\\"";

    private static readonly Guid Vacation = Guid.NewGuid();

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    public void Dispose() => db.Dispose();

    private WorkflowExpressionNames Names()
    {
        var devices = Substitute.For<IConfigView<DeviceState>>();
        devices.Current.Returns(DeviceState.Load([]));
        var helpers = Substitute.For<IConfigView<HelperState>>();
        helpers.Current.Returns(HelperState.Load([new HelperRow(Vacation, "vacation", null)], []));
        return new WorkflowExpressionNames(
            db, Substitute.For<IAuthorizationService>(), Substitute.For<ICurrentUserAccessor>(), devices, helpers);
    }

    private static string Definition(string helper) =>
        """{"nodes":[{"id":"n","configuration":{"Expression":"expr:${helper.""" + helper
        + """} > 1 && \"zażółć é\" != \"&\""}}],"edges":[]}""";

    [Fact]
    public async Task A_rewritten_definition_keeps_the_characters_of_the_expression_as_typed()
    {
        var saved = (await Names().ConvertAsync(Guid.NewGuid(), Definition("vacation"), CancellationToken.None)).Json!;
        var exported = Names().WithStandaloneNames(saved)!;

        saved.Should().Contain($"helper.{Vacation:N}}} > 1 && {Typed}");
        exported.Should().Contain($"helper.vacation}} > 1 && {Typed}");
        JsonDocument.Parse(exported).RootElement.GetProperty("nodes")[0].GetProperty("configuration")
            .GetProperty("Expression").GetString().Should().Be("expr:${helper.vacation} > 1 && \"zażółć é\" != \"&\"");
    }
}
