using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class Go2RtcRemuxClientTests
{
    private sealed record Call(HttpMethod Method, string Path, string Query);

    private sealed class Remux : HttpMessageHandler
    {
        private readonly Dictionary<string, string?> streams = [];

        public List<Call> Calls { get; } = [];

        public HttpStatusCode WriteStatus { get; set; } = HttpStatusCode.OK;

        public bool Applies { get; set; } = true;

        public Exception? Throws { get; set; }

        public TimeSpan Stalls { get; set; } = TimeSpan.Zero;

        public TimeSpan StallsGet { get; set; } = TimeSpan.Zero;

        public void AlreadyHolds(string name, string source) => streams[name] = source;

        public void AlreadyHoldsWithNoProducer(string name) => streams[name] = null;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Throws is not null)
            {
                throw Throws;
            }

            var uri = request.RequestUri!;
            Calls.Add(new Call(request.Method, uri.AbsolutePath, uri.Query));

            var stall = request.Method == HttpMethod.Get && StallsGet > TimeSpan.Zero ? StallsGet : Stalls;
            if (stall > TimeSpan.Zero)
            {
                return Stall(ct);
            }

            if (request.Method == HttpMethod.Get)
            {
                var body = JsonSerializer.Serialize(streams.ToDictionary(
                    entry => entry.Key,
                    entry => new
                    {
                        producers = entry.Value is null
                            ? Array.Empty<object>()
                            : [new { url = entry.Value }],
                    }));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body),
                });
            }

            var query = uri.Query.TrimStart('?')
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(pair => pair.Split('=', 2))
                .Where(pair => pair.Length == 2)
                .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]), StringComparer.Ordinal);
            if (Applies && query.TryGetValue("name", out var name) && query.TryGetValue("src", out var src))
            {
                streams[name] = src;
            }

            return Task.FromResult(new HttpResponseMessage(WriteStatus));
        }

        private async Task<HttpResponseMessage> Stall(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return new HttpResponseMessage(WriteStatus);
        }
    }

    private const string PlanePath = "rtsp://plane.invalid:8554/reeve-abc-123";

    private static Go2RtcRemuxClient Client(Remux remux, bool deployed = true, TimeSpan? patience = null)
    {
        var options = Options.Create(new CameraMediaPlaneOptions
        {
            Enabled = true,
            ControlAddress = new Uri("http://plane.invalid:9997/"),
            SignallingAddress = new Uri("http://plane.invalid:8889/"),
            Username = "reeve",
            Password = "plane-password",
            RemuxAddress = deployed ? new Uri("http://remux.invalid:1984/") : null,
            RtspAddress = deployed ? new Uri("rtsp://plane.invalid:8554/") : null,
        });

        var http = new HttpClient(remux);
        if (patience is not null)
        {
            http.Timeout = patience.Value;
        }

        return new Go2RtcRemuxClient(http, options, NullLogger<Go2RtcRemuxClient>.Instance);
    }

    [Fact]
    public async Task Registers_the_stream_under_the_name_the_plane_knows_it_by()
    {
        var remux = new Remux();

        var registered = await Client(remux).EnsureStreamAsync("reeve-abc-123", PlanePath, CancellationToken.None);

        registered.Should().BeTrue();
        var write = remux.Calls.Single(call => call.Method == HttpMethod.Put);
        write.Path.Should().Be("/api/streams");
        write.Query.Should().Contain("name=reeve-abc-123");
        write.Query.Should().Contain(Uri.EscapeDataString(PlanePath));
    }

    [Fact]
    public async Task Believes_the_stream_table_rather_than_a_status_code()
    {
        var remux = new Remux { WriteStatus = HttpStatusCode.BadRequest, Applies = true };

        var registered = await Client(remux).EnsureStreamAsync("reeve-abc-123", PlanePath, CancellationToken.None);

        registered.Should().BeTrue();
        remux.Calls.Should().Contain(call => call.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task Recognises_a_re_encoding_source_it_registered_and_had_to_read_back()
    {
        const string reEncoded = $"ffmpeg:{PlanePath}#video=h264#hardware=vaapi";
        var remux = new Remux { WriteStatus = HttpStatusCode.BadRequest, Applies = true };

        var registered = await Client(remux).EnsureStreamAsync("reeve-abc-123", reEncoded, CancellationToken.None);

        registered.Should().BeTrue();
    }

    [Fact]
    public async Task A_source_re_encoded_differently_is_not_the_one_that_was_asked_for()
    {
        var remux = new Remux { WriteStatus = HttpStatusCode.BadRequest, Applies = false };
        remux.AlreadyHolds("reeve-abc-123", $"ffmpeg:{PlanePath}#video=h264#hardware=vaapi");

        var registered = await Client(remux)
            .EnsureStreamAsync("reeve-abc-123", $"ffmpeg:{PlanePath}#video=h264", CancellationToken.None);

        registered.Should().BeFalse("the held source re-encodes on a card this one was not asked to use");
    }

    [Fact]
    public async Task A_refusal_that_really_refused_is_a_refusal()
    {
        var remux = new Remux { WriteStatus = HttpStatusCode.BadRequest, Applies = false };

        var registered = await Client(remux).EnsureStreamAsync("reeve-abc-123", PlanePath, CancellationToken.None);

        registered.Should().BeFalse();
    }

    [Fact]
    public async Task A_name_pointing_somewhere_else_is_not_this_camera()
    {
        var remux = new Remux { WriteStatus = HttpStatusCode.BadRequest, Applies = false };
        remux.AlreadyHolds("reeve-abc-123", "rtsp://plane.invalid:8554/reeve-someone-else");

        var registered = await Client(remux).EnsureStreamAsync("reeve-abc-123", PlanePath, CancellationToken.None);

        registered.Should().BeFalse();
    }

    [Fact]
    public async Task A_remux_that_cannot_be_reached_costs_a_rung_rather_than_the_request()
    {
        var remux = new Remux { Throws = new HttpRequestException("no route") };

        var registered = await Client(remux).EnsureStreamAsync("reeve-abc-123", PlanePath, CancellationToken.None);

        registered.Should().BeFalse();
    }

    [Fact]
    public async Task A_remux_that_stops_answering_costs_a_rung_rather_than_the_request()
    {
        var remux = new Remux { Stalls = TimeSpan.FromSeconds(30) };

        var registered = await Client(remux, patience: TimeSpan.FromMilliseconds(100))
            .EnsureStreamAsync("reeve-abc-123", PlanePath, CancellationToken.None);

        registered.Should().BeFalse();
    }

    [Fact]
    public async Task A_caller_who_gave_up_is_not_reported_as_a_refusal()
    {
        var remux = new Remux { Stalls = TimeSpan.FromSeconds(30) };
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var registering = Client(remux).EnsureStreamAsync("reeve-abc-123", PlanePath, caller.Token);

        await FluentActions.Awaiting(() => registering).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Asks_nothing_of_a_remux_that_is_not_deployed()
    {
        var remux = new Remux();

        var registered = await Client(remux, deployed: false)
            .EnsureStreamAsync("reeve-abc-123", PlanePath, CancellationToken.None);

        registered.Should().BeFalse();
        remux.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_remux_that_stops_answering_the_stream_table_costs_a_rung_rather_than_the_request()
    {
        var remux = new Remux
        {
            WriteStatus = HttpStatusCode.BadRequest,
            StallsGet = TimeSpan.FromSeconds(30),
        };

        var registered = await Client(remux, patience: TimeSpan.FromMilliseconds(100))
            .EnsureStreamAsync("reeve-abc-123", PlanePath, CancellationToken.None);

        registered.Should().BeFalse();
        remux.Calls.Should().Contain(call => call.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task A_name_held_with_no_producer_is_not_confirmation()
    {
        var remux = new Remux { WriteStatus = HttpStatusCode.BadRequest, Applies = false };
        remux.AlreadyHoldsWithNoProducer("reeve-abc-123");

        var registered = await Client(remux).EnsureStreamAsync("reeve-abc-123", PlanePath, CancellationToken.None);

        registered.Should().BeFalse();
    }

    [Fact]
    public async Task A_running_re_encode_is_transcoded_though_its_url_no_longer_says_so()
    {
        var handler = new StubHandler("""
            {"reeve-plain":{"producers":[{"url":"rtsp://plane/reeve-plain","bytes_recv":161845}]},
             "reeve-enc":{"producers":[{"url":"rtsp://plane/reeve-enc","bytes_recv":5552951,
               "source":"exec:ffmpeg -hide_banner -v error -hwaccel vaapi -hwaccel_output_format vaapi -i rtsp://plane/reeve-enc -c:v h264_vaapi -f rtsp rtsp://127.0.0.1:8654/0a53"}]}}
            """);
        var client = RemuxOver(handler);

        var streams = await client.StreamsAsync(CancellationToken.None);

        streams.Should().HaveCount(2);
        streams.Single(s => s.Name == "reeve-plain").Transcoded.Should().BeFalse();
        var encoded = streams.Single(s => s.Name == "reeve-enc");
        encoded.Transcoded.Should().BeTrue();
        encoded.Hardware.Should().Be("vaapi");
    }

    [Fact]
    public async Task A_producer_whose_source_is_not_a_command_is_not_transcoding()
    {
        var handler = new StubHandler("""
            {"reeve-relay":{"producers":[{"url":"rtsp://plane/reeve-relay","bytes_recv":900,
               "source":"rtsp://elsewhere/reeve-relay"}]}}
            """);

        var streams = await RemuxOver(handler).StreamsAsync(CancellationToken.None);

        streams.Single().Transcoded.Should().BeFalse();
        streams.Single().Hardware.Should().BeNull();
    }

    [Fact]
    public async Task A_re_encode_that_never_dialled_is_not_transcoding_yet()
    {
        var handler = new StubHandler("""
            {"reeve-idle":{"producers":[{"url":"ffmpeg:rtsp://plane/reeve-idle#video=h264#hardware=vaapi"}]}}
            """);

        var streams = await RemuxOver(handler).StreamsAsync(CancellationToken.None);

        streams.Single().Transcoded.Should().BeFalse();
        streams.Single().Hardware.Should().BeNull();
    }

    [Fact]
    public async Task An_accelerator_is_read_from_its_own_flag_not_a_neighbouring_one()
    {
        var handler = new StubHandler("""
            {"reeve-cuda":{"producers":[{"url":"rtsp://plane/reeve-cuda",
               "source":"exec:ffmpeg -hwaccel_flags allow_profile_mismatch -hwaccel cuda -hwaccel_output_format cuda -i rtsp://plane/reeve-cuda -c:v h264_nvenc"}]}}
            """);

        var streams = await RemuxOver(handler).StreamsAsync(CancellationToken.None);

        streams.Single().Hardware.Should().Be("cuda");
    }

    [Fact]
    public async Task Software_transcoding_reports_no_hardware()
    {
        var handler = new StubHandler("""
            {"reeve-cpu":{"producers":[{"url":"rtsp://plane/reeve-cpu",
               "source":"exec:ffmpeg -i rtsp://plane/reeve-cpu -c:v libx264 -f rtsp rtsp://127.0.0.1:8654/0a53"}]}}
            """);

        var streams = await RemuxOver(handler).StreamsAsync(CancellationToken.None);

        streams.Single().Transcoded.Should().BeTrue();
        streams.Single().Hardware.Should().BeNull();
    }

    [Fact]
    public async Task A_stream_with_no_producers_is_not_transcoded()
    {
        var handler = new StubHandler("""
            {"reeve-never-dialled":{"producers":[]},"reeve-no-producers-key":{}}
            """);

        var streams = await RemuxOver(handler).StreamsAsync(CancellationToken.None);

        streams.Should().HaveCount(2);
        streams.Should().NotBeEmpty().And.OnlyContain(s => !s.Transcoded && s.Hardware == null);
    }

    [Fact]
    public async Task A_stream_whose_value_is_not_an_object_still_appears_untranscoded()
    {
        var handler = new StubHandler("""{"reeve-weird": "just-a-string"}""");

        var streams = await RemuxOver(handler).StreamsAsync(CancellationToken.None);

        streams.Should().ContainSingle(s => s.Name == "reeve-weird" && !s.Transcoded && s.Hardware == null);
    }

    [Fact]
    public async Task A_probe_entry_that_is_not_an_object_is_left_out()
    {
        var handler = new StubHandler("""{"sources": ["just-a-string"]}""");

        var probe = await RemuxOver(handler).HardwareAsync(CancellationToken.None);

        probe.Should().BeEmpty();
    }

    [Fact]
    public async Task A_trailing_accelerator_flag_names_no_accelerator()
    {
        var handler = new StubHandler("""
            {"reeve-empty-hw":{"producers":[{"url":"rtsp://plane/reeve-empty-hw",
               "source":"exec:ffmpeg -i rtsp://plane/reeve-empty-hw -hwaccel"}]}}
            """);

        var streams = await RemuxOver(handler).StreamsAsync(CancellationToken.None);

        streams.Single().Transcoded.Should().BeTrue();
        streams.Single().Hardware.Should().BeNull();
    }

    [Fact]
    public async Task The_hardware_probe_reports_each_pair_and_whether_it_answered()
    {
        var handler = new StubHandler("""
            {"sources":[{"name":"ERROR","url":"ffmpeg:...#video=h264#hardware=vaapi"},
                        {"name":"VAAPI","url":"ffmpeg:...#video=h265#hardware=vaapi"}]}
            """);

        var probe = await RemuxOver(handler).HardwareAsync(CancellationToken.None);

        probe.Should().HaveCount(2);
        probe[0].Should().BeEquivalentTo(
            new MediaPlaneHardwareProbeEntry("h264", "vaapi", false, null));
        probe[1].Should().BeEquivalentTo(
            new MediaPlaneHardwareProbeEntry("h265", "vaapi", true, "VAAPI"));
    }

    [Fact]
    public async Task A_remux_that_does_not_answer_probes_nothing()
    {
        var handler = new StubHandler("nope", HttpStatusCode.InternalServerError);

        (await RemuxOver(handler).HardwareAsync(CancellationToken.None)).Should().BeNull();
    }

    private sealed class StubHandler(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    private static Go2RtcRemuxClient RemuxOver(HttpMessageHandler handler) =>
        new(new HttpClient(handler),
            Options.Create(new CameraMediaPlaneOptions
            {
                Enabled = true,
                ControlAddress = new Uri("http://plane.invalid:9997/"),
                SignallingAddress = new Uri("http://plane.invalid:8889/"),
                Username = "reeve",
                RemuxAddress = new Uri("http://plane.invalid:1984/"),
                RtspAddress = new Uri("rtsp://plane.invalid:8554/"),
            }),
            NullLogger<Go2RtcRemuxClient>.Instance);
}
