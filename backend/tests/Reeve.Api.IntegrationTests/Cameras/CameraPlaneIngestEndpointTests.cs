using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.Fixtures;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Api.IntegrationTests.Cameras;

[Collection("IntegrationTests")]
public sealed class CameraPlaneIngestEndpointTests : IAsyncLifetime
{
    private const string Offer =
        "v=0\r\no=- 1 1 IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:0\r\na=recvonly\r\n";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly List<Guid> registeredPlugins = [];

    public CameraPlaneIngestEndpointTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        foreach (var instanceId in registeredPlugins)
        {
            factory.UnregisterOnboardingProviderForTests(instanceId);
        }

        client.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task The_plane_gets_the_cameras_answer_with_its_candidates_inside_it()
    {
        var (instanceId, _) = await ArrangeAsync();

        var response = await PostOfferAsync(instanceId);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/sdp");
        var answer = await response.Content.ReadAsStringAsync();
        answer.Should().Contain(FakePlaneNegotiatedCameraPlugin.CandidateAddress,
            "the plane applies an answer once and takes no candidate after it");
    }

    [Fact]
    public async Task The_session_is_ended_at_an_address_naming_this_replica()
    {
        var (instanceId, plugin) = await ArrangeAsync();

        var response = await PostOfferAsync(instanceId);
        var location = response.Headers.Location!;

        location.IsAbsoluteUri.Should().BeTrue();
        location.ToString().Should().StartWith(ReeveApiFactory.IngestAddress);

        var ended = await SendAsync(HttpMethod.Delete, location.PathAndQuery.TrimStart('/'), instanceId);

        ended.StatusCode.Should().Be(HttpStatusCode.OK);
        plugin.Session!.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_teardown_the_plane_repeats_ends_nothing_a_second_time()
    {
        var (instanceId, _) = await ArrangeAsync();
        var location = (await PostOfferAsync(instanceId)).Headers.Location!;
        var route = location.PathAndQuery.TrimStart('/');

        await SendAsync(HttpMethod.Delete, route, instanceId);

        (await SendAsync(HttpMethod.Delete, route, instanceId)).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_re_pull_ends_the_session_it_had_here_before_it_offers_again()
    {
        var (instanceId, plugin) = await ArrangeAsync();

        (await PostOfferAsync(instanceId)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await PostOfferAsync(instanceId)).StatusCode.Should().Be(HttpStatusCode.Created);

        plugin.Events.Should().Equal("open", "offer", "dispose", "open", "offer");
    }

    [Fact]
    public async Task A_caller_with_no_credential_is_refused()
    {
        var (instanceId, _) = await ArrangeAsync();

        var response = await client.PostAsync(RouteFor(instanceId), Sdp());

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_credential_derived_for_another_camera_is_refused()
    {
        var (instanceId, _) = await ArrangeAsync();
        var elsewhere = new MediaPlaneIngestCredential(ReeveApiFactory.IngestSecret)
            .PasswordFor(MediaPlanePathNames.For(instanceId, "some-other-camera"));

        var response = await SendAsync(HttpMethod.Post, RouteFor(instanceId), instanceId, password: elsewhere);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_camera_reference_nothing_here_wrote_is_refused()
    {
        var (instanceId, _) = await ArrangeAsync();

        var response = await SendAsync(
            HttpMethod.Post, $"{MediaPlaneIngestRoute.Prefix}/{instanceId:N}/not-a-reference", instanceId);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_camera_that_never_answers_is_refused_rather_than_left_hanging()
    {
        var (instanceId, _) = await ArrangeAsync(answers: false);

        var response = await PostOfferAsync(instanceId);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task The_route_advertises_a_post_and_no_trickle()
    {
        var (instanceId, _) = await ArrangeAsync();

        var response = await SendAsync(HttpMethod.Options, RouteFor(instanceId), instanceId);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        response.Headers.GetValues("Accept-Post").Should().Contain("application/sdp");
        response.Headers.Contains("Accept-Patch").Should().BeFalse(
            "the plane's client applies an answer once and would only be invited to trickle in vain");
    }

    private static string RouteFor(Guid instanceId) => MediaPlaneIngestRoute.For(instanceId, "camera-1");

    private static StringContent Sdp() => new(Offer, Encoding.UTF8, "application/sdp");

    private Task<HttpResponseMessage> PostOfferAsync(Guid instanceId) =>
        SendAsync(HttpMethod.Post, RouteFor(instanceId), instanceId);

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string route,
        Guid instanceId,
        string? password = null)
    {
        var path = MediaPlanePathNames.For(instanceId, "camera-1");
        var secret = password
                     ?? new MediaPlaneIngestCredential(ReeveApiFactory.IngestSecret).PasswordFor(path);

        using var request = new HttpRequestMessage(method, route);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{path}:{secret}")));
        if (method == HttpMethod.Post)
        {
            request.Content = Sdp();
        }

        return await client.SendAsync(request);
    }

    private async Task<(Guid InstanceId, FakePlaneNegotiatedCameraPlugin Plugin)> ArrangeAsync(bool answers = true)
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            $"plane-ingest-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        var plugin = new FakePlaneNegotiatedCameraPlugin { Answers = answers };
        var instanceId = await factory.CreateRunningPluginInstanceAsync("fake-plane-negotiated", "Fake Negotiated Camera", plugin);
        registeredPlugins.Add(instanceId);
        await factory.CreateLogicalDeviceAsync("Camera", "Front Door", null, instanceId, "camera-1");

        return (instanceId, plugin);
    }
}
