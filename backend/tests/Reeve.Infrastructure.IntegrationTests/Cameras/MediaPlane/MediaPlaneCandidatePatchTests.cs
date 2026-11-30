using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.IntegrationTests.Cameras.MediaPlane;

public sealed class MediaPlaneCandidatePatchTests(MediaMtxFixture plane) : IClassFixture<MediaMtxFixture>
{
    private const string OfferMediaLine = "m=video 9 UDP/TLS/RTP/SAVPF 96";

    private static readonly string Offer = string.Join("\r\n",
        "v=0",
        "o=- 4611731400430051336 2 IN IP4 127.0.0.1",
        "s=-",
        "t=0 0",
        "a=group:BUNDLE 0",
        OfferMediaLine,
        "c=IN IP4 0.0.0.0",
        "a=rtcp:9 IN IP4 0.0.0.0",
        "a=ice-ufrag:abcd",
        "a=ice-pwd:0123456789abcdef01234567",
        "a=ice-options:trickle",
        "a=fingerprint:sha-256 " + string.Join(":", Enumerable.Repeat("AB", 32)),
        "a=setup:actpass",
        "a=mid:0",
        "a=recvonly",
        "a=rtcp-mux",
        "a=rtpmap:96 H264/90000",
        "a=fmtp:96 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f",
        string.Empty);

    private sealed class StatusRecorder(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public List<(HttpMethod Method, HttpStatusCode Status)> Responses { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            Responses.Add((request.Method, response.StatusCode));
            return response;
        }
    }

    private static string Fragment(string candidate) =>
        $"{OfferMediaLine}\r\na=mid:0\r\na={candidate}\r\n";

    [Fact]
    public async Task MediaMtx_answers_204_to_a_well_formed_candidate_and_500_to_a_malformed_one()
    {
        var recorder = new StatusRecorder(new SocketsHttpHandler());
        var client = new MediaPlaneWhepClient(
            new HttpClient(recorder),
            Options.Create(new CameraMediaPlaneOptions
            {
                Enabled = true,
                SignallingAddress = plane.SignallingAddress,
                Username = "reeve",
                Password = "plane-password",
            }),
            NullLogger<MediaPlaneWhepClient>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        MediaPlaneWhepAnswer? answer = null;
        while (answer?.Resource is null)
        {
            answer = await client.OpenAsync(MediaMtxFixture.PathName, Offer, deadline.Token);
            if (answer?.Resource is null)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
            }
        }

        var accepted = await client.PatchCandidateAsync(
            answer.Resource, Fragment("candidate:1 1 udp 2113937151 192.0.2.10 54321 typ host"), deadline.Token);
        var refused = await client.PatchCandidateAsync(
            answer.Resource, Fragment("candidate:1 1 udp 2113937151 192.0.2.10 notaport typ host"), deadline.Token);
        await client.CloseAsync(answer.Resource, CancellationToken.None);

        accepted.Should().BeTrue();
        refused.Should().BeFalse();
        recorder.Responses.Where(response => response.Method == HttpMethod.Patch).Select(response => response.Status)
            .Should().Equal(HttpStatusCode.NoContent, HttpStatusCode.InternalServerError);
    }
}
