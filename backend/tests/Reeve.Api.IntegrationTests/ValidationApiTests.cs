using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ValidationApiTests : IDisposable
{
    private const string ArrangePassword = "SecurePass123!";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public ValidationApiTests(ReeveApiFactory factory)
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

    #region Email format validation

    [Theory]
    [InlineData("abc")]
    [InlineData("@nodomain")]
    [InlineData("a@b")]
    public async Task CreateUser_InvalidEmailFormat_Returns400(string badEmail)
    {
        var adminId = await factory.CreateUserAsync("validation-admin-email-fmt-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var request = new CreateAdminUserRequest(
            UserName: "validation-user-" + Guid.NewGuid().ToString("N")[..6],
            DisplayName: "User",
            Email: badEmail,
            Status: "Active",
            Password: ArrangePassword,
            RoleIds: [SeedIds.HouseholdMemberRoleId]);

        var response = await client.PostAsJsonAsync("/api/admin/users", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            $"email '{badEmail}' is not a valid format and must be rejected");
    }

    [Fact]
    public async Task CreateUser_ValidEmail_Succeeds()
    {
        var adminId = await factory.CreateUserAsync("validation-admin-email-ok-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var request = new CreateAdminUserRequest(
            UserName: "validation-user-valid-" + Guid.NewGuid().ToString("N")[..6],
            DisplayName: "Valid Email User",
            Email: "valid.user@example.com",
            Status: "Active",
            Password: ArrangePassword,
            RoleIds: [SeedIds.HouseholdMemberRoleId]);

        var response = await client.PostAsJsonAsync("/api/admin/users", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK, "a well-formed email must be accepted");
    }

    [Fact]
    public async Task UpdateUser_InvalidEmailFormat_Returns400()
    {
        var adminId = await factory.CreateUserAsync("validation-admin-upd-fmt-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var memberId = await factory.CreateUserAsync("validation-member-upd-fmt-" + Guid.NewGuid().ToString("N")[..6], SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = adminId;

        var request = new UpdateAdminUserRequest(
            DisplayName: "Updated",
            Email: "@notvalid",
            Status: "Active",
            Password: null);

        var response = await client.PutAsJsonAsync($"/api/admin/users/{memberId}", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "invalid email format must be rejected on update too");
    }

    #endregion

    #region Email uniqueness validation

    [Fact]
    public async Task CreateUser_DuplicateEmail_Returns409()
    {
        var adminId = await factory.CreateUserAsync("validation-admin-dup-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var sharedEmail = $"validation-shared-{Guid.NewGuid():N}@example.com";
        var firstUserName = "validation-first-" + Guid.NewGuid().ToString("N")[..6];
        var secondUserName = "validation-second-" + Guid.NewGuid().ToString("N")[..6];

        var firstRequest = new CreateAdminUserRequest(
            UserName: firstUserName,
            DisplayName: "First User",
            Email: sharedEmail,
            Status: "Active",
            Password: ArrangePassword,
            RoleIds: [SeedIds.HouseholdMemberRoleId]);
        var firstResponse = await client.PostAsJsonAsync("/api/admin/users", firstRequest);
        firstResponse.StatusCode.Should().Be(HttpStatusCode.OK, "first user creation should succeed");

        var secondRequest = new CreateAdminUserRequest(
            UserName: secondUserName,
            DisplayName: "Second User",
            Email: sharedEmail,
            Status: "Active",
            Password: ArrangePassword,
            RoleIds: [SeedIds.HouseholdMemberRoleId]);
        var secondResponse = await client.PostAsJsonAsync("/api/admin/users", secondRequest);

        secondResponse.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "duplicate email across users must be rejected with 409");

        var allUsers = await client.GetFromJsonAsync<IReadOnlyCollection<AdminUserResponse>>("/api/admin/users");
        allUsers.Should().NotBeNull();
        allUsers!.Count(u => u.Email == sharedEmail).Should().Be(1, "only the first user should exist with that email");
    }

    [Fact]
    public async Task CreateUser_DuplicateEmailCaseInsensitive_Returns409()
    {
        var adminId = await factory.CreateUserAsync("validation-admin-ci-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var uniquePart = Guid.NewGuid().ToString("N")[..8];
        var email = $"validation-ci-{uniquePart}@example.com";
        var emailUpperCased = email.ToUpperInvariant();

        var first = new CreateAdminUserRequest(
            UserName: "validation-ci-first-" + uniquePart,
            DisplayName: "CI First",
            Email: email,
            Status: "Active",
            Password: ArrangePassword,
            RoleIds: [SeedIds.HouseholdMemberRoleId]);
        (await client.PostAsJsonAsync("/api/admin/users", first)).EnsureSuccessStatusCode();

        var second = new CreateAdminUserRequest(
            UserName: "validation-ci-second-" + uniquePart,
            DisplayName: "CI Second",
            Email: emailUpperCased,
            Status: "Active",
            Password: ArrangePassword,
            RoleIds: [SeedIds.HouseholdMemberRoleId]);
        var response = await client.PostAsJsonAsync("/api/admin/users", second);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "email uniqueness check must be case-insensitive");
    }

    [Fact]
    public async Task UpdateUser_DuplicateEmail_Returns409()
    {
        var adminId = await factory.CreateUserAsync("validation-admin-upd-dup-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var uniquePart = Guid.NewGuid().ToString("N")[..8];
        var takenEmail = $"validation-taken-{uniquePart}@example.com";

        var userARequest = new CreateAdminUserRequest(
            UserName: "validation-userA-" + uniquePart,
            DisplayName: "User A",
            Email: takenEmail,
            Status: "Active",
            Password: ArrangePassword,
            RoleIds: [SeedIds.HouseholdMemberRoleId]);
        (await client.PostAsJsonAsync("/api/admin/users", userARequest)).EnsureSuccessStatusCode();

        var userBRequest = new CreateAdminUserRequest(
            UserName: "validation-userB-" + uniquePart,
            DisplayName: "User B",
            Email: $"validation-otherB-{uniquePart}@example.com",
            Status: "Active",
            Password: ArrangePassword,
            RoleIds: [SeedIds.HouseholdMemberRoleId]);
        var userBResponse = await client.PostAsJsonAsync("/api/admin/users", userBRequest);
        userBResponse.EnsureSuccessStatusCode();
        var userB = await userBResponse.Content.ReadFromJsonAsync<AdminUserResponse>();

        var updateRequest = new UpdateAdminUserRequest(
            DisplayName: "User B Updated",
            Email: takenEmail,
            Status: "Active",
            Password: null);
        var updateResponse = await client.PutAsJsonAsync($"/api/admin/users/{userB!.Id}", updateRequest);

        updateResponse.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "updating a user with an email already taken by another user must be rejected");
    }

    [Fact]
    public async Task UpdateUser_SameEmailForSameUser_Succeeds()
    {
        var adminId = await factory.CreateUserAsync("validation-admin-self-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var uniquePart = Guid.NewGuid().ToString("N")[..8];
        var email = $"validation-self-{uniquePart}@example.com";

        var createRequest = new CreateAdminUserRequest(
            UserName: "validation-self-" + uniquePart,
            DisplayName: "Self User",
            Email: email,
            Status: "Active",
            Password: ArrangePassword,
            RoleIds: [SeedIds.HouseholdMemberRoleId]);
        var createResponse = await client.PostAsJsonAsync("/api/admin/users", createRequest);
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<AdminUserResponse>();

        var updateRequest = new UpdateAdminUserRequest(
            DisplayName: "Self User Updated",
            Email: email,
            Status: "Active",
            Password: null);
        var updateResponse = await client.PutAsJsonAsync($"/api/admin/users/{created!.Id}", updateRequest);

        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "updating a user's own email to the same value must not be treated as a duplicate");
    }

    #endregion

    #region Home coordinate range validation

    [Theory]
    [InlineData(91.0, 0.0)]
    [InlineData(-91.0, 0.0)]
    [InlineData(0.0, 181.0)]
    [InlineData(0.0, -181.0)]
    [InlineData(90.1, 180.1)]
    public async Task UpdateHomeLocation_OutOfRangeCoordinates_Returns400(double latitude, double longitude)
    {
        var adminId = await factory.CreateUserAsync("validation-admin-coords-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var request = new UpdateHomeLocationRequest(latitude, longitude, 100.0);
        var response = await client.PutAsJsonAsync("/api/home/location", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            $"latitude={latitude}, longitude={longitude} is out of valid range");
    }

    [Theory]
    [InlineData(51.1, 17.0, 200.0)]
    [InlineData(-90.0, -180.0, 50.0)]
    [InlineData(90.0, 180.0, 50.0)]
    [InlineData(0.0, 0.0, 100.0)]
    public async Task UpdateHomeLocation_ValidCoordinates_Succeeds(double latitude, double longitude, double radius)
    {
        var adminId = await factory.CreateUserAsync("validation-admin-coords-ok-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var request = new UpdateHomeLocationRequest(latitude, longitude, radius);
        var response = await client.PutAsJsonAsync("/api/home/location", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            $"latitude={latitude}, longitude={longitude} is within valid range");
    }

    [Theory]
    [InlineData("{\"radiusMeters\":100}")]
    [InlineData("{\"longitude\":21.0,\"radiusMeters\":100}")]
    [InlineData("{\"latitude\":52.2,\"radiusMeters\":100}")]
    [InlineData("{}")]
    public async Task UpdateHomeLocation_MissingCoordinate_Returns400(string json)
    {
        var adminId = await factory.CreateUserAsync("location-coord-admin-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        var response = await client.PutAsync("/api/home/location", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            $"an omitted latitude/longitude ({json}) must be a 400, never a silent move to (0,0)");
    }

    [Theory]
    [InlineData("{\"latitude\":52.2,\"longitude\":21.0,\"radiusMeters\":1e400}")]
    [InlineData("{\"latitude\":52.2,\"longitude\":21.0,\"radiusMeters\":NaN}")]
    [InlineData("{\"latitude\":52.2,\"longitude\":21.0,\"radiusMeters\":-10}")]
    [InlineData("{\"latitude\":52.2,\"longitude\":21.0,\"radiusMeters\":0}")]
    public async Task UpdateHomeLocation_NonFiniteOrOutOfRangeRadius_Returns400(string json)
    {
        var adminId = await factory.CreateUserAsync("location-radius-admin-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        var response = await client.PutAsync("/api/home/location", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            $"a non-finite / out-of-range radius ({json}) must be rejected with 400, not persisted or serialized");
    }

    [Fact]
    public async Task UpdateHomeLocation_ValidFiniteRadius_Succeeds()
    {
        var adminId = await factory.CreateUserAsync("location-radius-admin-ok-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var request = new UpdateHomeLocationRequest(52.2, 21.0, 150.0);
        var response = await client.PutAsJsonAsync("/api/home/location", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK, "a finite in-range radius must be accepted");
    }

    #endregion

    #region Home settings coordinate/radius validation

    [Theory]
    [InlineData("{\"timeZoneId\":\"Europe/Warsaw\",\"longitude\":21.0,\"radiusMeters\":100}")]
    [InlineData("{\"timeZoneId\":\"Europe/Warsaw\",\"latitude\":52.2,\"radiusMeters\":100}")]
    [InlineData("{\"timeZoneId\":\"Europe/Warsaw\",\"latitude\":52.2,\"longitude\":null,\"radiusMeters\":100}")]
    [InlineData("{\"timeZoneId\":\"Europe/Warsaw\",\"radiusMeters\":100}")]
    public async Task UpdateHomeSettings_MissingCoordinate_Returns400(string json)
    {
        var adminId = await factory.CreateUserAsync("settings-coord-admin-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        var response = await client.PutAsync("/api/home/settings", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            $"an omitted coordinate or one without the other ({json}) is a 400, never a cleared or half location");
    }

    [Fact]
    public async Task UpdateHomeSettings_WithExplicitNullCoordinates_SavesAHomeWithoutALocation()
    {
        var adminId = await factory.CreateUserAsync("r31n-admin-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        using var content = new StringContent("{\"timeZoneId\":\"Europe/Warsaw\",\"latitude\":null,\"longitude\":null,\"radiusMeters\":100}", System.Text.Encoding.UTF8, "application/json");
        var response = await client.PutAsync("/api/home/settings", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var home = await response.Content.ReadFromJsonAsync<HomeResponse>();
        (home!.Latitude, home.Longitude).Should().Be(((double?)null, (double?)null));
    }

    [Theory]
    [InlineData("{\"timeZoneId\":\"Europe/Warsaw\",\"latitude\":52.2,\"longitude\":21.0,\"radiusMeters\":1e400}")]
    [InlineData("{\"timeZoneId\":\"Europe/Warsaw\",\"latitude\":52.2,\"longitude\":21.0,\"radiusMeters\":NaN}")]
    [InlineData("{\"timeZoneId\":\"Europe/Warsaw\",\"latitude\":52.2,\"longitude\":21.0,\"radiusMeters\":-10}")]
    [InlineData("{\"timeZoneId\":\"Europe/Warsaw\",\"latitude\":52.2,\"longitude\":21.0,\"radiusMeters\":0}")]
    [InlineData("{\"timeZoneId\":\"Europe/Warsaw\",\"latitude\":NaN,\"longitude\":21.0,\"radiusMeters\":100}")]
    public async Task UpdateHomeSettings_NonFiniteOrOutOfRange_Returns400(string json)
    {
        var adminId = await factory.CreateUserAsync("settings-radius-admin-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        var response = await client.PutAsync("/api/home/settings", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            $"a non-finite / out-of-range value ({json}) must be rejected with 400, never persisted or serialized");
    }

    [Fact]
    public async Task UpdateHomeSettings_ValidRequest_Succeeds()
    {
        var adminId = await factory.CreateUserAsync("settings-admin-ok-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var request = new UpdateHomeSettingsRequest("Europe/Warsaw", 52.2, 21.0, 150.0);
        var response = await client.PutAsJsonAsync("/api/home/settings", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK, "a valid, finite, in-range settings update must be accepted");
    }

    #endregion

    #region Onboarding timezone validation

    [Theory]
    [InlineData("NOT_VALID_TZ")]
    [InlineData("../../../etc/passwd")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("junk timezone string")]
    [InlineData("Fakeland/UnknownCity")]
    public async Task CompleteOnboarding_InvalidTimezone_Returns400(string badTimezone)
    {
        var userId = await factory.CreateUserAsync("validation-tz-inv-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = userId;

        var request = new CompleteOnboardingRequest(
            HomeName: "Test Home",
            Timezone: badTimezone,
            Locale: "en-US",
            Currency: "EUR",
            FirstRoomName: null,
            ChoseDemo: false);

        var response = await client.PostAsJsonAsync("/api/users/me/onboarding/complete", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            $"timezone '{badTimezone}' is not a valid IANA/Windows timezone");
    }

    [Theory]
    [InlineData("Europe/Warsaw")]
    [InlineData("America/New_York")]
    [InlineData("UTC")]
    public async Task CompleteOnboarding_ValidTimezone_Succeeds(string validTimezone)
    {
        var userId = await factory.CreateUserAsync("validation-tz-ok-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = userId;

        var request = new CompleteOnboardingRequest(
            HomeName: "Test Home",
            Timezone: validTimezone,
            Locale: "en-US",
            Currency: "EUR",
            FirstRoomName: null,
            ChoseDemo: false);

        var response = await client.PostAsJsonAsync("/api/users/me/onboarding/complete", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            $"timezone '{validTimezone}' is a valid timezone identifier");
    }

    #endregion

    #region Tariff component rate validation

    [Theory]
    [InlineData(-0.01)]
    [InlineData(-1.0)]
    [InlineData(-100.0)]
    public async Task UpsertTariffComponent_NegativeFixedValue_Returns400(double negativeRate)
    {
        var adminId = await factory.CreateUserAsync("validation-tariff-neg-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var planRequest = new CreateTariffPlanRequest(
            Name: "Test Plan",
            UtilityType: "Electricity",
            Currency: "EUR",
            ValidFrom: null,
            ValidTo: null,
            BillingPeriodStartDay: 1,
            Mode: "SimpleComponents");
        var planResponse = await client.PostAsJsonAsync("/api/utility/tariffs", planRequest);
        planResponse.EnsureSuccessStatusCode();
        var plan = await planResponse.Content.ReadFromJsonAsync<TariffPlanResponse>();

        var componentRequest = new UpsertTariffComponentRequest(
            Name: "Fixed Fee",
            ComponentType: "FixedPerMonth",
            UsageVariableName: null,
            RateVariableName: null,
            FixedValue: negativeRate,
            Unit: "EUR");
        var componentResponse = await client.PostAsJsonAsync($"/api/utility/tariffs/{plan!.Id}/components", componentRequest);

        componentResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            $"negative tariff rate {negativeRate} must be rejected");
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.01)]
    [InlineData(1.5)]
    public async Task UpsertTariffComponent_NonNegativeFixedValue_Succeeds(double validRate)
    {
        var adminId = await factory.CreateUserAsync("validation-tariff-ok-" + Guid.NewGuid().ToString("N")[..6], SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var planRequest = new CreateTariffPlanRequest(
            Name: "Valid Plan",
            UtilityType: "Electricity",
            Currency: "EUR",
            ValidFrom: null,
            ValidTo: null,
            BillingPeriodStartDay: 1,
            Mode: "SimpleComponents");
        var planResponse = await client.PostAsJsonAsync("/api/utility/tariffs", planRequest);
        planResponse.EnsureSuccessStatusCode();
        var plan = await planResponse.Content.ReadFromJsonAsync<TariffPlanResponse>();

        var componentRequest = new UpsertTariffComponentRequest(
            Name: "Valid Fee",
            ComponentType: "FixedPerMonth",
            UsageVariableName: null,
            RateVariableName: null,
            FixedValue: validRate,
            Unit: "EUR");
        var componentResponse = await client.PostAsJsonAsync($"/api/utility/tariffs/{plan!.Id}/components", componentRequest);

        componentResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            $"non-negative tariff rate {validRate} must be accepted");
    }

    #endregion
}
