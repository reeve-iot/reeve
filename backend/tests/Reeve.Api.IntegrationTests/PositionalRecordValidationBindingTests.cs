using System.Net;
using System.Net.Http.Json;
using System.Text;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PositionalRecordValidationBindingTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public PositionalRecordValidationBindingTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        factory.Clock.Reset();
    }

    private static StringContent RawJson(string json) => new(json, Encoding.UTF8, "application/json");

    [Theory]
    [InlineData("{\"latitude\":999,\"longitude\":21.0122}")]
    [InlineData("{\"latitude\":-999,\"longitude\":21.0122}")]
    [InlineData("{\"latitude\":52.2297,\"longitude\":999}")]
    [InlineData("{\"latitude\":52.2297,\"longitude\":-999}")]
    public async Task Bare_form_Range_on_a_positional_record_parameter_rejects_an_out_of_range_coordinate(string body)
    {
        var userId = await factory.CreateUserAsync($"bare-range-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var response = await client.PostAsync("/api/locations/me", RawJson(body));

        response.StatusCode.Should().Be(
            HttpStatusCode.BadRequest,
            "a bare [Range] on a positional-record parameter must still be enforced on the binding path");
    }

    [Fact]
    public async Task The_400_is_produced_by_model_validation_on_the_offending_field()
    {
        var userId = await factory.CreateUserAsync($"bare-range-producer-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var response = await client.PostAsync("/api/locations/me", RawJson("{\"latitude\":999,\"longitude\":21.0122}"));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var problem = await response.Content.ReadFromJsonAsync<ValidationProblemPayload>();
        problem.Should().NotBeNull();
        problem!.Errors.Should().ContainKey(
            "Latitude",
            "the validation failure must be attributed to the field carrying the bare [Range]");
        string.Join(" ", problem.Errors["Latitude"])
            .Should().Contain("-90", "the message must come from the [Range(-90.0, 90.0)] bound itself");
    }

    private sealed record ValidationProblemPayload(
        [property: System.Text.Json.Serialization.JsonPropertyName("errors")]
        Dictionary<string, string[]> Errors);

    [Fact]
    public async Task An_out_of_range_coordinate_is_not_persisted()
    {
        var userId = await factory.CreateUserAsync($"bare-range-persist-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var rejected = await client.PostAsync("/api/locations/me", RawJson("{\"latitude\":999,\"longitude\":21.0122}"));
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var latest = await client.GetAsync("/api/locations/me/latest");
        latest.StatusCode.Should().Be(
            HttpStatusCode.NotFound,
            "the rejected request must not have stored a location");
    }

    [Fact]
    public async Task An_in_range_coordinate_is_accepted()
    {
        var userId = await factory.CreateUserAsync($"bare-range-ok-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var response = await client.PostAsync("/api/locations/me", RawJson("{\"latitude\":52.2297,\"longitude\":21.0122}"));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Constructor_parameter_bounds_reach_the_generated_OpenAPI_schema()
    {
        var document = await client.GetStringAsync("/swagger/reeve/swagger.json");
        using var spec = System.Text.Json.JsonDocument.Parse(document);
        var schemas = spec.RootElement.GetProperty("components").GetProperty("schemas");

        var confidence = schemas
            .GetProperty(nameof(Reeve.Contracts.DeviceEventLogResponse))
            .GetProperty("properties").GetProperty("confidence");
        confidence.TryGetProperty("minimum", out var confidenceMin).Should().BeTrue();
        confidenceMin.GetDouble().Should().Be(0.0);
        confidence.GetProperty("maximum").GetDouble().Should().Be(1.0);

        var request = schemas.GetProperty(nameof(UpdateUserLocationRequest)).GetProperty("properties");

        request.GetProperty("latitude").GetProperty("minimum").GetDouble().Should().Be(
            -90.0, "a constructor-parameter Range must still reach the published OpenAPI schema");
        request.GetProperty("latitude").GetProperty("maximum").GetDouble().Should().Be(90.0);
        request.GetProperty("longitude").GetProperty("minimum").GetDouble().Should().Be(-180.0);
        request.GetProperty("longitude").GetProperty("maximum").GetDouble().Should().Be(180.0);

        request.GetProperty("reporterLabel").GetProperty("maxLength").GetInt32().Should().Be(
            200, "a constructor-parameter StringLength must reach the schema as maxLength");

        schemas.GetProperty(nameof(Reeve.Contracts.BabyMonitorProfileRequest)).GetProperty("properties")
            .GetProperty("soundClasses").GetProperty("maxItems").GetInt32().Should().Be(
                20, "a constructor-parameter MaxItems must reach the schema as maxItems");
    }

    [Fact]
    public void Bare_form_binds_to_the_constructor_parameter_and_not_to_the_property()
    {
        var type = typeof(UpdateUserLocationRequest);

        var onProperty = type.GetProperty(nameof(UpdateUserLocationRequest.Latitude))!
            .GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RangeAttribute), inherit: true);
        onProperty.Should().BeEmpty("an untargeted attribute on a positional record does NOT land on the property");

        var parameter = type.GetConstructors().Single()
            .GetParameters().Single(p => p.Name == "Latitude");
        var onParameter = parameter
            .GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RangeAttribute), inherit: true);
        onParameter.Should().HaveCount(1, "it lands on the generated constructor parameter instead");
    }
}
