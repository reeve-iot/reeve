using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Helpers;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Expressions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperDeviceIdEvaluationTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-18T10:00:00Z");

    private readonly string databaseName = Guid.NewGuid().ToString("N");

    private ReeveDbContext Open() => new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(databaseName).Options);

    private async Task<Guid> DeviceAsync(string name, int value)
    {
        var id = Guid.NewGuid();
        await using var db = Open();
        var source = new DeviceSource(Guid.NewGuid(), $"ext-{id:N}", "Sensor", "1.0", Now);
        db.LogicalDevices.Add(new LogicalDevice(id, "Sensor", name, null, source, Now));
        db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, JsonDocument.Parse($$"""{"v":{{value}}}"""), Now, Now));
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<HelperEvaluation> EvaluateAsync(string segment)
    {
        using var services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(databaseName))
            .BuildServiceProvider();
        var evaluator = new HelperEvaluator(
            new FakeHelperEvaluationResolvers(NullHelperResolver.Instance),
            Options.Create(new HelpersOptions()),
            HelperTestGraphs.Empty(),
            new HelperTypedTreeCache(),
            HelperContexts.Builder(services.GetRequiredService<IServiceScopeFactory>(), new TestClock(Now), HomeConfigs.Default),
            NullLogger<HelperEvaluator>.Instance);
        var body = $$"""jsonPath(${deviceRaw.{{segment}}}, "$.v", "Number")""";
        return await evaluator.EvaluateAsync(
            new HelperDefinition(Guid.NewGuid(), "derived", null, HelperType.ExpressionDerived, "Number", body, 0),
            CancellationToken.None);
    }

    [Fact]
    public async Task A_device_read_by_id_is_followed_through_a_rename_and_a_second_device_of_its_name()
    {
        var id = await DeviceAsync("Lamp", 1);
        await DeviceAsync("Lamp", 2);

        (await EvaluateAsync(id.ToString("N"))).ValueJson.Should().Be("1");
        (await EvaluateAsync("Lamp")).Status.Should().Be(HelperEvaluationStatus.UnresolvedReference);

        await using (var db = Open())
        {
            var device = await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == id);
            device.Rename("Desk", Now.AddMinutes(1));
            await db.SaveChangesAsync();
        }

        (await EvaluateAsync(id.ToString("N"))).ValueJson.Should().Be("1");
    }

    [Fact]
    public async Task A_device_whose_name_cannot_be_typed_is_read_by_id()
    {
        var id = await DeviceAsync("Plug (detached) - 2", 3);

        (await EvaluateAsync(id.ToString("N"))).ValueJson.Should().Be("3");
    }
}
