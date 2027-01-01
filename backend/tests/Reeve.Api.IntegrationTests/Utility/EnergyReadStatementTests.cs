using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Api.IntegrationTests.Utility;

[Collection("IntegrationTests")]
public sealed class EnergyReadStatementTests(ReeveApiFactory factory, ITestOutputHelper output) : IDisposable
{
    private const double Watts = 100;

    private const double Tolerance = 0.03;

    private static readonly int[] MeterCounts = [1, 10, 30];

    private static readonly TimeSpan Range = TimeSpan.FromDays(30);

    private static readonly double KilowattHoursPerMeter = Watts * Range.TotalHours / 1000;

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    [Fact]
    public async Task The_statements_of_an_energy_page_do_not_grow_with_the_number_of_meters()
    {
        var measured = new List<Counts>();
        foreach (var meters in MeterCounts)
        {
            measured.Add(await MeasureAsync(meters));
        }

        var summary = string.Join("; ", measured.Select(counts => counts.ToString()));
        output.WriteLine(summary);
        measured.Should().AllSatisfy(counts =>
        {
            var expected = KilowattHoursPerMeter * counts.Meters;
            var because = string.Create(CultureInfo.InvariantCulture, $"{counts.Meters} seeded meter(s) used {expected} kWh");
            counts.AggregationKilowattHours.Should().BeApproximately(expected, expected * Tolerance, because);
            counts.HomeUseKilowattHours.Should().BeApproximately(expected, expected * Tolerance, because);
            counts.PreviewKilowattHours.Should().BeApproximately(expected, expected * Tolerance, because);
            counts.PreviewCost.Should().BeApproximately(expected, expected * Tolerance, because);
        });
        measured.Should().AllSatisfy(counts =>
        {
            counts.Aggregation.Should().Be(measured[0].Aggregation, "{0}", summary);
            counts.HomeUse.Should().Be(measured[0].HomeUse, "{0}", summary);
            counts.Preview.Should().Be(measured[0].Preview, "{0}", summary);
        });
    }

    private async Task<Counts> MeasureAsync(int meters)
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("energy-reader", SeedIds.AdministratorRoleId);
        var client = factory.CreateClient();
        var to = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var from = to - Range;
        var planId = await SeedAsync(meters, from, to);
        await StoreMeterHoursAsync();
        await factory.AwaitAppliedAsync();

        Func<HttpRequestMessage> aggregation = () => new HttpRequestMessage(HttpMethod.Post, "/api/utility/aggregation")
        {
            Content = JsonContent.Create(new UtilityAggregationRequest(
                [], null, null, null, null, from, to, UtilityGranularity.Day, UtilityGroupBy.UtilityType, false)),
        };
        Func<HttpRequestMessage> homeUse = () => new HttpRequestMessage(
            HttpMethod.Get,
            string.Create(CultureInfo.InvariantCulture, $"/api/utility/home-use?fromUtc={Uri.EscapeDataString(from.ToString("O", CultureInfo.InvariantCulture))}&toUtc={Uri.EscapeDataString(to.ToString("O", CultureInfo.InvariantCulture))}"));
        Func<HttpRequestMessage> preview = () => new HttpRequestMessage(HttpMethod.Post, "/api/utility/preview/historical")
        {
            Content = JsonContent.Create(new HistoricalSensorPreviewRequest(null, null, null, true, from, to, planId)),
        };

        foreach (var request in new[] { aggregation, homeUse, preview })
        {
            await SendAsync(client, request(), traceParent: null);
        }

        var (aggregationStatements, aggregated) = await CountAsync<UtilityAggregationResponse>(client, aggregation);
        var (homeUseStatements, home) = await CountAsync<HomeUseResponse>(client, homeUse);
        var (previewStatements, previewed) = await CountAsync<HistoricalSensorPreviewResponse>(client, preview);
        return new Counts(
            meters,
            aggregationStatements,
            homeUseStatements,
            previewStatements,
            aggregated.Rows.Sum(row => row.Usage),
            home.KilowattHours ?? 0,
            previewed.TotalUsage,
            previewed.EstimatedCost);
    }

    private static async Task<(int Statements, TResponse Response)> CountAsync<TResponse>(
        HttpClient client, Func<HttpRequestMessage> request)
    {
        using var counter = RoundTripCounter.Start();
        var body = await SendAsync(client, request(), Activity.Current!.Id);
        counter.Count.Should().BePositive("the request's statements carry its trace");
        return (counter.Count, JsonSerializer.Deserialize<TResponse>(body, JsonSerializerOptions.Web)!);
    }

    private static async Task<string> SendAsync(HttpClient client, HttpRequestMessage request, string? traceParent)
    {
        using (request)
        {
            if (traceParent is not null)
            {
                request.Headers.Add("traceparent", traceParent);
            }

            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync();
        }
    }

    private async Task StoreMeterHoursAsync()
    {
        using var scope = factory.Services.CreateScope();
        await ActivatorUtilities.CreateInstance<MeterHoursStep>(scope.ServiceProvider).RunAsync(CancellationToken.None);
    }

    private async Task<Guid> SeedAsync(int meters, DateTimeOffset from, DateTimeOffset to)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        for (var index = 0; index < meters; index++)
        {
            var deviceId = Guid.NewGuid();
            var name = string.Create(CultureInfo.InvariantCulture, $"Plug {index}");
            var source = new DeviceSource(
                Guid.NewGuid(), string.Create(CultureInfo.InvariantCulture, $"plug-{index}"), "Outlet", "v1", from);
            db.LogicalDevices.Add(new LogicalDevice(deviceId, "Outlet", name, null, source, from));
            db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, JsonDocument.Parse("{}"), to, lastSeenAtUtc: to));
            db.UtilityMeters.Add(new UtilityMeter(
                Guid.NewGuid(), name, Reeve.Domain.Entities.UtilityType.Electricity, deviceId, "power", "W",
                Reeve.Domain.Entities.MeasurementKind.InstantaneousPower, null, null, true, null, from));
            for (var at = from; at < to; at += TimeSpan.FromHours(6))
            {
                db.TelemetrySamples.Add(new TelemetrySample(
                    Guid.NewGuid(), deviceId, at, "power", Watts, null, null, "W", null));
            }
        }

        var plan = new TariffPlan(
            Guid.NewGuid(), "Flat", Reeve.Domain.Entities.UtilityType.Electricity, "PLN", null, null, 1,
            Reeve.Domain.Entities.TariffMode.SimpleComponents, from);
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "usage", TariffVariableKind.MeasuredUsage, "kWh", null, null));
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "rate", TariffVariableKind.Constant, "PLN/kWh", 1, null));
        plan.AddComponent(new TariffComponent(
            Guid.NewGuid(), plan.Id, "Energy", TariffComponentType.PerUsage, "usage", "rate", null, null));
        db.TariffPlans.Add(plan);
        await db.SaveChangesAsync();
        return plan.Id;
    }

    private sealed record Counts(
        int Meters,
        int Aggregation,
        int HomeUse,
        int Preview,
        double AggregationKilowattHours,
        double HomeUseKilowattHours,
        double PreviewKilowattHours,
        double PreviewCost);
}
