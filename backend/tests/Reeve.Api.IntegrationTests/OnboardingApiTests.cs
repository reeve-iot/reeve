using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Testing;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class OnboardingApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public OnboardingApiTests(ReeveApiFactory factory)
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

    [Fact]
    public async Task Get_returns_should_show_true_for_fresh_user()
    {
        var userId = await factory.CreateUserAsync("onboarding-fresh", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = userId;

        var response = await client.GetFromJsonAsync<OnboardingStatusResponse>("/api/users/me/onboarding");

        response.Should().NotBeNull();
        response!.ShouldShow.Should().BeTrue();
    }

    [Fact]
    public async Task Get_returns_should_show_false_after_complete()
    {
        var userId = await factory.CreateUserAsync("onboarding-done", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = userId;

        var completeResponse = await client.PostAsJsonAsync(
            "/api/users/me/onboarding/complete",
            new CompleteOnboardingRequest(
                HomeName: "Test Home",
                Timezone: "Europe/Warsaw",
                Locale: "en-US",
                Currency: "EUR",
                FirstRoomName: null,
                ChoseDemo: false));
        completeResponse.EnsureSuccessStatusCode();

        var statusResponse = await client.GetFromJsonAsync<OnboardingStatusResponse>("/api/users/me/onboarding");
        statusResponse.Should().NotBeNull();
        statusResponse!.ShouldShow.Should().BeFalse();
    }

    [Theory]
    [InlineData("en-US", "en-US", "USD")]
    [InlineData("pl-PL", "pl-PL", "PLN")]
    [InlineData("de-DE", "de-DE", "EUR")]
    public async Task Get_returns_suggested_locale_based_on_accept_language(
        string acceptLanguage,
        string expectedLocale,
        string expectedCurrency)
    {
        var userId = await factory.CreateUserAsync($"onboarding-locale-{acceptLanguage.Replace("-", "").ToLowerInvariant()}", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = userId;

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/users/me/onboarding");
        request.Headers.Add("Accept-Language", acceptLanguage);
        var httpResponse = await client.SendAsync(request);
        httpResponse.EnsureSuccessStatusCode();
        var response = await httpResponse.Content.ReadFromJsonAsync<OnboardingStatusResponse>();

        response.Should().NotBeNull();
        response!.SuggestedLocale.Should().Be(expectedLocale);
        response.SuggestedCurrency.Should().Be(expectedCurrency);
    }

    [Fact]
    public async Task Complete_creates_home_and_room()
    {
        var userId = await factory.CreateUserAsync("onboarding-create", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = userId;

        var response = await client.PostAsJsonAsync(
            "/api/users/me/onboarding/complete",
            new CompleteOnboardingRequest(
                HomeName: "Smith Residence",
                Timezone: "Europe/Warsaw",
                Locale: "en-US",
                Currency: "EUR",
                FirstRoomName: "Living Room",
                ChoseDemo: false));
        response.EnsureSuccessStatusCode();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var home = db.Homes.FirstOrDefault(h => h.Name == "Smith Residence");
        home.Should().NotBeNull();

        var room = db.Rooms.FirstOrDefault(r => r.Name == "Living Room");
        room.Should().NotBeNull();
    }

    [Fact]
    public async Task A_second_completion_is_refused_and_adds_no_room()
    {
        var userId = await factory.CreateUserAsync("onboarding-idempotent", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = userId;

        var request = new CompleteOnboardingRequest(
            HomeName: "My Home",
            Timezone: "Europe/Warsaw",
            Locale: "en-US",
            Currency: "EUR",
            FirstRoomName: "Bedroom",
            ChoseDemo: false);

        var r1 = await client.PostAsJsonAsync("/api/users/me/onboarding/complete", request);
        r1.EnsureSuccessStatusCode();

        var r2 = await client.PostAsJsonAsync("/api/users/me/onboarding/complete", request);
        r2.StatusCode.Should().Be(HttpStatusCode.Conflict);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var roomCount = db.Rooms.Count(r => r.Name.ToLower() == "bedroom");
        roomCount.Should().Be(1);
    }

    [Fact]
    public async Task Complete_demo_path_starts_one_run_and_does_not_write_demo_devices()
    {
        var userId = await factory.CreateUserAsync("onboarding-demo", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = userId;

        var pluginInstanceId = await factory.CreatePluginInstanceAsync("virtual-devices", "Virtual Devices", true);
        await AddHealthyWorkloadAsync(pluginInstanceId);

        var request = new CompleteOnboardingRequest(
            HomeName: "Demo Home Owner",
            Timezone: "Europe/Warsaw",
            Locale: "en-US",
            Currency: "EUR",
            FirstRoomName: null,
            ChoseDemo: true);

        var r1 = await client.PostAsJsonAsync("/api/users/me/onboarding/complete", request);
        r1.EnsureSuccessStatusCode();
        var body1 = await r1.Content.ReadFromJsonAsync<CompleteOnboardingResponse>();
        body1.Should().NotBeNull();
        body1!.DemoRequested.Should().BeTrue();
        body1.DemoStatus.Should().Be("queued");
        body1.DemoSeed.Should().NotBeNull();

        var r2 = await client.PostAsJsonAsync("/api/users/me/onboarding/complete", request);
        r2.StatusCode.Should().Be(HttpStatusCode.Conflict);

        DemoContentSeedStatusResponse? run = null;
        for (var attempt = 0; attempt < 60; attempt++)
        {
            run = await client.GetFromJsonAsync<DemoContentSeedStatusResponse>("/api/home/demo-content/latest");
            if (run!.State is DemoContentSeedStates.Succeeded or DemoContentSeedStates.Failed)
            {
                break;
            }
        }

        run!.State.Should().Be(DemoContentSeedStates.Failed, "the simulator is unreachable in tests — the run says so");
        run.Outcome.Should().Be("simulatorUnavailable");
        run.Detail.Should().Contain("simulator", "the reason names what failed instead of a generic 'unavailable'");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        db.Homes.Count(h => h.Name == "Demo Home").Should().Be(0);
        db.LogicalDevices.Count().Should().Be(0);
        db.Scenes.Count().Should().Be(0);
        db.Automations.Count().Should().Be(0);
    }

    [Fact]
    public async Task Latest_demo_run_is_the_households_newest_run_whoever_started_it()
    {
        var owner = await factory.CreateUserAsync("demo-latest-owner", SeedIds.AdministratorRoleId);
        var otherAdmin = await factory.CreateUserAsync("demo-latest-admin", SeedIds.AdministratorRoleId);
        await AddHealthyWorkloadAsync(await factory.CreatePluginInstanceAsync("virtual-devices", "Virtual Devices", true));

        TestAuthHandler.UserId = otherAdmin;
        var before = await client.GetFromJsonAsync<DemoContentSeedStatusResponse>("/api/home/demo-content/latest");
        before!.State.Should().Be(DemoContentSeedStates.None);

        TestAuthHandler.UserId = owner;
        var completed = await client.PostAsJsonAsync(
            "/api/users/me/onboarding/complete",
            new CompleteOnboardingRequest("Demo Home", "Europe/Warsaw", "en-US", "EUR", FirstRoomName: null, ChoseDemo: true));
        completed.EnsureSuccessStatusCode();
        var onboardingRunId = (await completed.Content.ReadFromJsonAsync<CompleteOnboardingResponse>())!.DemoSeed!.RunId!;

        TestAuthHandler.UserId = otherAdmin;
        var afterOnboarding = await client.GetFromJsonAsync<DemoContentSeedStatusResponse>("/api/home/demo-content/latest");
        afterOnboarding!.RunId.Should().Be(onboardingRunId, "another admin sees the run the owner's onboarding started");

        factory.Clock.UtcNow = factory.Clock.UtcNow.AddMinutes(1);
        var reseed = await client.PostAsync("/api/home/demo-content", null);
        reseed.EnsureSuccessStatusCode();
        var reseedRunId = (await reseed.Content.ReadFromJsonAsync<DemoContentSeedStatusResponse>())!.RunId!;

        TestAuthHandler.UserId = owner;
        var afterReseed = await client.GetFromJsonAsync<DemoContentSeedStatusResponse>("/api/home/demo-content/latest");
        afterReseed!.RunId.Should().Be(reseedRunId).And.NotBe(onboardingRunId);

        await WaitForRunToEndAsync(onboardingRunId);
        await WaitForRunToEndAsync(reseedRunId);
    }

    [Fact]
    public async Task Latest_demo_run_is_none_once_its_start_is_older_than_the_run_retention()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("demo-latest-expired", SeedIds.AdministratorRoleId);
        await AddHealthyWorkloadAsync(await factory.CreatePluginInstanceAsync("virtual-devices", "Virtual Devices", true));
        var completed = await client.PostAsJsonAsync(
            "/api/users/me/onboarding/complete",
            new CompleteOnboardingRequest("Demo Home", "Europe/Warsaw", "en-US", "EUR", FirstRoomName: null, ChoseDemo: true));
        completed.EnsureSuccessStatusCode();
        var runId = (await completed.Content.ReadFromJsonAsync<CompleteOnboardingResponse>())!.DemoSeed!.RunId!;
        var fresh = await client.GetFromJsonAsync<DemoContentSeedStatusResponse>("/api/home/demo-content/latest");
        fresh!.RunId.Should().Be(runId);

        var retention = factory.Services.GetRequiredService<IDemoContentSeedRuns>().Retention;
        factory.Clock.UtcNow = factory.Clock.UtcNow + retention + TimeSpan.FromMinutes(1);
        var expired = await client.GetFromJsonAsync<DemoContentSeedStatusResponse>("/api/home/demo-content/latest");

        expired!.State.Should().Be(DemoContentSeedStates.None);

        await WaitForRunToEndAsync(runId);
    }

    [Fact]
    public async Task Skip_marks_user_done_without_side_effects()
    {
        var userId = await factory.CreateUserAsync("onboarding-skip", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = userId;

        var skipResponse = await client.PostAsync("/api/users/me/onboarding/skip", null);
        skipResponse.EnsureSuccessStatusCode();

        var statusResponse = await client.GetFromJsonAsync<OnboardingStatusResponse>("/api/users/me/onboarding");
        statusResponse.Should().NotBeNull();
        statusResponse!.ShouldShow.Should().BeFalse();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rooms = db.Rooms.Count();
        rooms.Should().Be(0);
    }

    [Fact]
    public async Task Endpoints_reject_pat_authentication_with_403()
    {
        var userId = await factory.CreateUserAsync("onboarding-pat", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = userId;

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.fakepayload.fakesignature");

        var getResponse = await patClient.GetAsync("/api/users/me/onboarding");
        var completeResponse = await patClient.PostAsJsonAsync(
            "/api/users/me/onboarding/complete",
            new CompleteOnboardingRequest(null, "Europe/Warsaw", "en-US", "EUR", null, false));
        var skipResponse = await patClient.PostAsync("/api/users/me/onboarding/skip", null);

        getResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        completeResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        skipResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var getBody = await getResponse.Content.ReadAsStringAsync();
        getBody.ToLowerInvariant().Should().Contain("interactive authentication required");
    }

    [Fact]
    public async Task Audit_entries_emitted_on_complete_and_skip()
    {
        var completeUserId = await factory.CreateUserAsync("onboarding-audit-complete", SeedIds.AdministratorRoleId);
        var skipUserId = await factory.CreateUserAsync("onboarding-audit-skip", SeedIds.AdministratorRoleId);

        TestAuthHandler.UserId = completeUserId;
        var completeResp = await client.PostAsJsonAsync(
            "/api/users/me/onboarding/complete",
            new CompleteOnboardingRequest(null, "Europe/Warsaw", "en-US", "EUR", null, false));
        completeResp.EnsureSuccessStatusCode();

        TestAuthHandler.UserId = skipUserId;
        var skipResp = await client.PostAsync("/api/users/me/onboarding/skip", null);
        skipResp.EnsureSuccessStatusCode();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        db.AuditEntries.Any(e => e.UserId == completeUserId && e.EventType == "user.onboarding.completed")
            .Should().BeTrue();
        db.AuditEntries.Any(e => e.UserId == skipUserId && e.EventType == "user.onboarding.skipped")
            .Should().BeTrue();
    }

    [Theory]
    [InlineData(PermissionCodes.HomeManage, true)]
    [InlineData(PermissionCodes.RoomsManage, false)]
    public async Task Completion_is_refused_without_the_permission_its_parts_need(string missingPermission, bool choseDemo)
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync($"onboarding-without-{missingPermission}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.ExcludedPermissions.Add(missingPermission);
        try
        {
            var response = await client.PostAsJsonAsync(
                "/api/users/me/onboarding/complete",
                new CompleteOnboardingRequest("Taken Over", "America/New_York", "en-US", "USD", "Attic", choseDemo));

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            TestAuthHandler.ExcludedPermissions.Remove(missingPermission);
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.Rooms.Any(r => r.Name == "Attic").Should().BeFalse();
        db.Homes.Any(h => h.Name == "Taken Over").Should().BeFalse();
        db.Users.Single(u => u.Id == TestAuthHandler.UserId).OnboardingCompletedAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task Skipping_is_refused_without_the_home_manage_permission_and_leaves_setup_pending()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("onboarding-skip-member", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);
        try
        {
            var response = await client.PostAsync("/api/users/me/onboarding/skip", content: null);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            TestAuthHandler.ExcludedPermissions.Remove(PermissionCodes.HomeManage);
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.Users.Single(u => u.Id == TestAuthHandler.UserId).OnboardingCompletedAtUtc.Should().BeNull();
    }

    [Theory]
    [InlineData("/api/home/demo-content/latest")]
    [InlineData("/api/users/me/onboarding/demo-preflight")]
    public async Task Demo_content_reads_are_refused_without_the_home_manage_permission(string url)
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync($"onboarding-member-{url.Length}", SeedIds.HouseholdMemberRoleId);

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);
        try
        {
            var response = await client.GetAsync(url);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            TestAuthHandler.ExcludedPermissions.Remove(PermissionCodes.HomeManage);
        }
    }

    private async Task AddHealthyWorkloadAsync(Guid pluginInstanceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = DateTimeOffset.UtcNow;
        var workload = WorkloadInstance.Create(Guid.NewGuid(), pluginInstanceId, "virtual-devices", "simulator", now);
        workload.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, now);
        workload.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, now);
        db.Workloads().WorkloadInstances.Add(workload);
        await db.SaveAllAsync();
    }

    private async Task WaitForRunToEndAsync(string runId)
    {
        var runs = factory.Services.GetRequiredService<IDemoContentSeedRuns>();
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var run = await runs.GetAsync(runId, CancellationToken.None);
            if (run.State is DemoContentSeedStates.Succeeded or DemoContentSeedStates.Failed)
            {
                return;
            }
        }

        throw new TimeoutException($"Demo-content run {runId} did not end within 60 status reads.");
    }
}
