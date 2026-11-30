using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.IntegrationTests.Helpers;

[Collection("IntegrationTests")]
public sealed class DateTimeHelperApiTests : IAsyncLifetime, IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;

    private const long ChristmasEve = 1798135200;

    public DateTimeHelperApiTests(ReeveApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public async ValueTask InitializeAsync()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();
        _factory.Clock.Reset();
    }

    // xUnit v3 calls only DisposeAsync when a class has both, so the reset in Dispose runs from here.
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose() => TestAuthHandler.UserId = _defaultUserId;

    [Fact]
    public async Task A_DateTime_helper_can_be_created_and_read_back()
    {
        var dto = await CreateAsync("holiday_until", ChristmasEve.ToString());

        dto.Type.Should().Be("DateTime");
        dto.ValueJson.Trim().Should().Be(ChristmasEve.ToString());
    }

    [Theory]
    [InlineData("\"2026-12-24T18:00:00Z\"")]
    [InlineData("\"2026-12-24T19:00:00+01:00\"")]
    public async Task An_ISO_timestamp_is_stored_as_epoch_seconds(string isoValue)
    {
        var dto = await CreateAsync("holiday_until", isoValue);

        dto.ValueJson.Trim().Should().Be(ChristmasEve.ToString(),
            "both spellings name the same instant, so both must store the same number");
    }

    [Theory]
    [InlineData("\"not a timestamp\"")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("1798653600.5")]
    public async Task A_value_that_is_not_an_instant_is_refused(string badValue)
    {
        var response = await _client.PostAsJsonAsync(
            "api/helpers",
            new CreateHelperRequest("DateTime", "bad_instant", "Bad", badValue, "{}", null));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_expression_can_compare_a_DateTime_helper_against_the_clock()
    {
        await CreateAsync("holiday_until", ChristmasEve.ToString());

        var preview = await _client.PostAsJsonAsync(
            "api/helpers/preview-expression",
            new PreviewHelperExpressionRequest("${helper.holiday_until} > ${now.epoch}"));
        preview.IsSuccessStatusCode.Should().BeTrue();

        var body = await preview.Content.ReadFromJsonAsync<PreviewHelperExpressionResponse>();
        body!.Ok.Should().BeTrue();
        body.Type.Should().Be("Boolean",
            "if the helper resolved as a string this would not be a comparison at all");
    }

    [Fact]
    public async Task A_precision_outside_the_allowed_set_is_refused()
    {
        var response = await _client.PostAsJsonAsync(
            "api/helpers",
            new CreateHelperRequest(
                "DateTime", "bad_precision", "Bad", ChristmasEve.ToString(), """{"precision":"fortnight"}""", null));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public void The_removed_Schedule_ordinal_is_not_reused()
    {
        Enum.IsDefined(typeof(HelperType), 4).Should().BeFalse();
        ((int)HelperType.DateTime).Should().Be(3);
        ((int)HelperType.ExpressionDerived).Should().Be(5);
    }

    [Fact]
    public async Task The_stored_row_carries_the_epoch_number_not_the_submitted_text()
    {
        var dto = await CreateAsync("holiday_until", "\"2026-12-24T18:00:00Z\"");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.Helpers.AsNoTracking().SingleAsync(h => h.Id == dto.Id);
        row.Type.Should().Be(HelperType.DateTime);
        row.ValueJson.Should().Be(ChristmasEve.ToString());
    }

    private async Task<HelperDto> CreateAsync(string name, string valueJson)
    {
        var response = await _client.PostAsJsonAsync(
            "api/helpers", new CreateHelperRequest("DateTime", name, name, valueJson, "{}", null));
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue("create answered {0}: {1}", response.StatusCode, body);
        return (await response.Content.ReadFromJsonAsync<HelperDto>())!;
    }
}
