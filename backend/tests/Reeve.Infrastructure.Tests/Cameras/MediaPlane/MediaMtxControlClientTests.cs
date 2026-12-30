using System.Text.RegularExpressions;
using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public partial class MediaMtxControlClientTests
{
    private sealed record Call(HttpMethod Method, string Path, string Body, string? Credential);

    private sealed class Plane : HttpMessageHandler
    {
        private readonly Dictionary<string, string> paths = [];
        private readonly Dictionary<string, bool> onDemand = [];

        public void AlreadyOnDemand(string name, string source)
        {
            paths[name] = source;
            onDemand[name] = true;
        }

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public Exception? Throws { get; set; }

        public (HttpStatusCode Status, string Body)? RefusesAdds { get; set; }

        public (HttpStatusCode Status, string Body)? RefusesPatches { get; set; }

        public string? Holding(string path) => paths.GetValueOrDefault(path);

        public string? AnotherReplicaAddsFirst { get; set; }

        public Func<HttpStatusCode?>? OnRead { get; set; }

        public HttpStatusCode ReadsAnswer { set => OnRead = () => value; }

        public string? HoldsWithoutSource { get; set; }

        public bool HidesCredentials { get; set; }

        private string Shown(string source) => !HidesCredentials
            ? source
            : CredentialedUrl().Replace(
                source,
                match => match.Groups[1].Value + "<redacted>"
                    + (match.Groups[2].Success ? ":" + (match.Groups[3].Value.Length > 0 ? "<redacted>" : string.Empty) : string.Empty)
                    + "@");

        public List<Call> Calls { get; } = [];

        public void AlreadyHolds(string path, string source) => paths[path] = source;

        public Dictionary<string, (string Codec, int? Width)[]> Publishing { get; } = [];

        public Dictionary<string, int> NotReadyReads { get; } = [];

        public HttpStatusCode? RuntimeStatus { get; set; }
        public bool RuntimeThrows { get; set; }
        public bool RuntimeStalls { get; set; }
        public TaskCompletionSource RuntimeReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int RuntimeReads(string path) => Calls.Count(call =>
            call.Method == HttpMethod.Get
            && call.Path.Contains("/paths/get/", StringComparison.Ordinal)
            && !call.Path.Contains("/config/", StringComparison.Ordinal)
            && call.Path.EndsWith("/" + path, StringComparison.Ordinal));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Throws is not null)
            {
                throw Throws;
            }

            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
            Calls.Add(new Call(request.Method, path, body, request.Headers.Authorization?.ToString()));

            if (Status != HttpStatusCode.OK)
            {
                return new HttpResponseMessage(Status);
            }

            var name = path.Split('/').Last();
            if (path.Contains("/paths/add/", StringComparison.Ordinal))
            {
                if (AnotherReplicaAddsFirst is { } theirs)
                {
                    paths[name] = theirs;
                    AnotherReplicaAddsFirst = null;
                }

                if (paths.ContainsKey(name))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"status":"error","error":"path already exists"}"""),
                    };
                }

                if (RefusesAdds is { } refusal)
                {
                    return new HttpResponseMessage(refusal.Status) { Content = new StringContent(refusal.Body) };
                }

                var added = JsonElement.Parse(body);
                paths[name] = added.GetProperty("source").GetString()!;
                onDemand[name] = added.GetProperty("sourceOnDemand").GetBoolean();
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (path.Contains("/paths/patch/", StringComparison.Ordinal))
            {
                if (!paths.ContainsKey(name))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                if (RefusesPatches is { } refused)
                {
                    return new HttpResponseMessage(refused.Status) { Content = new StringContent(refused.Body) };
                }

                var patched = JsonElement.Parse(body);
                if (patched.TryGetProperty("source", out var source))
                {
                    paths[name] = source.GetString()!;
                }

                if (patched.TryGetProperty("sourceOnDemand", out var hold))
                {
                    onDemand[name] = hold.GetBoolean();
                }

                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (path.Contains("/paths/delete/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(paths.Remove(name) ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            }

            if (path.EndsWith("/paths/list", StringComparison.Ordinal))
            {
                return Listing(request.RequestUri!.Query);
            }

            if (path.Contains("/paths/get/", StringComparison.Ordinal)
                && !path.Contains("/config/", StringComparison.Ordinal))
            {
                if (RuntimeThrows)
                {
                    throw new HttpRequestException("the plane reset the connection");
                }

                if (RuntimeStatus is { } failing)
                {
                    return new HttpResponseMessage(failing);
                }

                if (RuntimeStalls)
                {
                    RuntimeReadStarted.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }

                if (!Publishing.TryGetValue(name, out var tracks))
                {
                    if (!paths.ContainsKey(name))
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }

                    var waiting = NotReadyReads.GetValueOrDefault(name);
                    NotReadyReads[name] = Math.Max(0, waiting - 1);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new { name, ready = waiting <= 0, tracks2 = Array.Empty<object>() })),
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        name,
                        ready = true,
                        tracks2 = tracks.Select(track => track.Width is null
                            ? (object)new { codec = track.Codec, codecProps = (object?)null }
                            : new { codec = track.Codec, codecProps = new { width = track.Width.Value, height = 720 } }),
                    })),
                };
            }

            if (path.Contains("/paths/get/", StringComparison.Ordinal))
            {
                if (OnRead?.Invoke() is { } answer)
                {
                    return new HttpResponseMessage(answer);
                }

                if (name == HoldsWithoutSource)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"name":"{{name}}"}""") };
                }

                return paths.TryGetValue(name, out var source)
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(
                            new { name, source = Shown(source), sourceOnDemand = onDemand.GetValueOrDefault(name, true) })),
                    }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        private HttpResponseMessage Listing(string query)
        {
            var page = Number(query, "page") ?? 0;
            var perPage = Number(query, "itemsPerPage") ?? 100;
            var all = paths.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToList();
            var items = all.Skip(page * perPage).Take(perPage)
                .Select(entry => new
                {
                    name = entry.Key,
                    source = Shown(entry.Value),
                    sourceOnDemand = onDemand.GetValueOrDefault(entry.Key, true),
                });

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    itemCount = all.Count,
                    pageCount = (all.Count + perPage - 1) / perPage,
                    items,
                })),
            };
        }

        private static int? Number(string query, string name)
        {
            var match = System.Text.RegularExpressions.Regex.Match(query, $@"[?&]{name}=(\d+)");
            return match.Success ? int.Parse(match.Groups[1].Value) : null;
        }
    }

    private sealed class Recorder : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, error));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 9, 23, 18, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static MediaMtxControlClient Client(
        Plane plane,
        ILogger<MediaMtxControlClient>? logger = null,
        MediaPlaneAddRefusals? refusals = null,
        TimeSpan? readyWait = null,
        StepClock? clock = null,
        MediaPlaneRegisteredCredentials? credentials = null) =>
        new(
            new HttpClient(plane),
            FixedMediaPlaneSettings.Of(new MediaPlaneSettings
            {
                ControlAddress = new Uri("http://plane.invalid:9997/"),
                SignallingAddress = new Uri("http://plane.invalid:8889/"),
                Username = "reeve",
                Password = "plane-password",
                PathReadyWait = readyWait ?? TimeSpan.FromSeconds(5),
            }),
            refusals ?? new MediaPlaneAddRefusals(new Clock()),
            new MediaPlaneUnreadyPaths(clock ?? new StepClock()),
            credentials ?? new MediaPlaneRegisteredCredentials(),
            logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<MediaMtxControlClient>.Instance);

    private static Call Added(Plane plane) =>
        plane.Calls.Single(call => call.Path.Contains("/paths/add/", StringComparison.Ordinal));

    private static int Adds(Plane plane) =>
        plane.Calls.Count(call => call.Path.Contains("/paths/add/", StringComparison.Ordinal));

    private static List<Call> Patches(Plane plane) =>
        [.. plane.Calls.Where(call => call.Path.Contains("/paths/patch/", StringComparison.Ordinal))];

    private static MediaPlaneSource ACamera() => new(new Uri("rtsp://camera.invalid:554/stream"), "operator", "p@ss word/1");

    private const string PulledAddress = "rtsp://operator:p%40ss%20word%2F1@camera.invalid:554/stream";

    [Fact]
    public async Task Holds_a_camera_it_can_dial_itself_open_so_the_plane_can_say_it_is_alive()
    {
        var plane = new Plane();

        await Client(plane).EnsurePathAsync(
            "cam-1", ACamera() with { HeldOpen = true }, CancellationToken.None);

        Added(plane).Body.Should().Contain("\"sourceOnDemand\":false");
    }

    [Fact]
    public async Task Leaves_a_camera_the_host_negotiates_for_on_demand()
    {
        var plane = new Plane();

        await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        Added(plane).Body.Should().Contain("\"sourceOnDemand\":true");
    }

    [Fact]
    public async Task Leaves_the_hold_of_a_path_this_installation_registered_before_it_held_any()
    {
        var plane = new Plane();
        plane.AlreadyOnDemand("cam-1", PulledAddress);

        var ensured = await Client(plane).EnsurePathAsync(
            "cam-1", ACamera() with { HeldOpen = true }, CancellationToken.None);

        ensured.Should().BeTrue();
        plane.Calls.Should().NotContain(call => call.Path.Contains("/paths/patch/", StringComparison.Ordinal),
            "a viewer already watching this path must not be cut by the next viewer arriving");
        plane.Calls.Should().NotContain(call => call.Path.Contains("/paths/delete/", StringComparison.Ordinal));
    }

    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(100);

    private static MediaPlaneSource AHeldCamera() => ACamera() with { HeldOpen = true };

    [Fact]
    public async Task A_path_it_just_created_and_holds_open_is_not_handed_over_before_the_plane_carries_it()
    {
        var plane = new Plane();
        var clock = new StepClock();
        plane.NotReadyReads["cam-1"] = 3;

        var ensured = await clock.DriveAsync(
            Client(plane, clock: clock).EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None), Step);

        ensured.Should().BeTrue();
        plane.NotReadyReads["cam-1"].Should().Be(0, "the call returned only after the plane reported the path ready");
        plane.RuntimeReads("cam-1").Should().Be(4);
    }

    [Fact]
    public async Task A_held_open_path_another_viewer_registered_is_waited_for_too()
    {
        var plane = new Plane();
        var clock = new StepClock();
        await clock.DriveAsync(Client(plane, clock: clock).EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None), Step);
        plane.NotReadyReads["cam-1"] = 2;
        var before = plane.RuntimeReads("cam-1");

        await clock.DriveAsync(Client(plane, clock: clock).EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None), Step);

        plane.NotReadyReads["cam-1"].Should().Be(0);
        plane.RuntimeReads("cam-1").Should().Be(before + 3);
    }

    [Fact]
    public async Task A_path_recreated_for_a_new_address_is_waited_for_again()
    {
        var plane = new Plane();
        var clock = new StepClock();
        var client = Client(plane, clock: clock);
        await clock.DriveAsync(client.EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None), Step);
        plane.NotReadyReads["cam-1"] = 2;
        var moved = new MediaPlaneSource(new Uri("rtsp://other.invalid:554/stream"), "operator", "p@ss word/1") { HeldOpen = true };

        await clock.DriveAsync(client.EnsurePathAsync("cam-1", moved, CancellationToken.None), Step);

        plane.NotReadyReads["cam-1"].Should().Be(0, "the recreated path was waited for before it was handed over");
    }

    [Fact]
    public async Task A_reader_of_a_held_path_registered_elsewhere_waits_for_the_plane_to_carry_it()
    {
        var plane = new Plane();
        var clock = new StepClock();
        await clock.DriveAsync(Client(plane, clock: clock).EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None), Step);
        plane.NotReadyReads["cam-1"] = 3;

        var holds = await clock.DriveAsync(Client(plane, clock: clock).HoldsReadyPathAsync("cam-1", CancellationToken.None), Step);

        holds.Should().BeTrue();
        plane.NotReadyReads["cam-1"].Should().Be(0);
    }

    [Fact]
    public async Task A_reader_of_a_path_nobody_registered_is_told_so_without_waiting()
    {
        var plane = new Plane();

        var holds = await Client(plane).HoldsReadyPathAsync("cam-1", CancellationToken.None);

        holds.Should().BeFalse();
        plane.RuntimeReads("cam-1").Should().Be(0);
    }

    [Fact]
    public async Task An_on_demand_path_is_not_waited_for()
    {
        var plane = new Plane();
        plane.NotReadyReads["cam-1"] = 100;

        await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);
        plane.AlreadyOnDemand("cam-2", PulledAddress);
        plane.NotReadyReads["cam-2"] = 100;
        await Client(plane).EnsurePathAsync("cam-2", AHeldCamera(), CancellationToken.None);
        await Client(plane).HoldsReadyPathAsync("cam-2", CancellationToken.None);

        plane.RuntimeReads("cam-1").Should().Be(0);
        plane.RuntimeReads("cam-2").Should().Be(0, "a path still registered on demand is held by the plane, whatever is wanted of it");
    }

    [Fact]
    public async Task A_camera_that_never_comes_up_costs_one_wait_and_not_one_per_viewer()
    {
        var plane = new Plane();
        var clock = new StepClock();
        plane.NotReadyReads["cam-1"] = int.MaxValue;
        var client = Client(plane, clock: clock, readyWait: TimeSpan.FromSeconds(4));

        var first = await clock.DriveAsync(client.EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None), Step);
        var readsAfterFirst = plane.RuntimeReads("cam-1");
        var second = await client.EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None);

        (first && second).Should().BeTrue("a camera that is down is still registered, exactly as before the wait");
        readsAfterFirst.Should().BeInRange(40, 41, "one read per step until the whole budget was spent");
        plane.RuntimeReads("cam-1").Should().Be(readsAfterFirst, "the second viewer does not pay the budget again");
    }

    [Fact]
    public async Task A_camera_that_was_down_is_waited_for_again_once_the_cooldown_has_passed()
    {
        var plane = new Plane();
        var clock = new StepClock();
        plane.NotReadyReads["cam-1"] = int.MaxValue;
        var client = Client(plane, clock: clock, readyWait: TimeSpan.FromSeconds(1));
        await clock.DriveAsync(client.EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None), Step);
        var afterFirst = plane.RuntimeReads("cam-1");
        clock.Advance(MediaPlaneUnreadyPaths.Cooldown - TimeSpan.FromSeconds(1));
        await client.EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None);
        plane.RuntimeReads("cam-1").Should().Be(afterFirst, "still inside the cooldown");

        clock.Advance(TimeSpan.FromSeconds(2));
        plane.NotReadyReads["cam-1"] = 1;
        await clock.DriveAsync(client.EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None), Step);

        plane.RuntimeReads("cam-1").Should().BeGreaterThan(afterFirst, "the camera may be back, so the next viewer asks");
    }

    [Fact]
    public async Task A_path_recreated_inside_the_cooldown_of_a_camera_that_was_down_is_still_waited_for()
    {
        var plane = new Plane();
        var clock = new StepClock();
        plane.NotReadyReads["cam-1"] = int.MaxValue;
        var client = Client(plane, clock: clock, readyWait: TimeSpan.FromSeconds(1));
        await clock.DriveAsync(client.EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None), Step);
        var moved = new MediaPlaneSource(new Uri("rtsp://other.invalid:554/stream"), "operator", "p@ss word/1") { HeldOpen = true };
        plane.NotReadyReads["cam-1"] = 2;

        await clock.DriveAsync(client.EnsurePathAsync("cam-1", moved, CancellationToken.None), Step);

        plane.NotReadyReads["cam-1"].Should().Be(0);
    }

    [Fact]
    public async Task A_viewer_that_leaves_mid_wait_is_cancelled_and_costs_the_next_one_nothing()
    {
        var plane = new Plane();
        var clock = new StepClock();
        plane.NotReadyReads["cam-1"] = int.MaxValue;
        var client = Client(plane, clock: clock);
        using var gone = new CancellationTokenSource();
        var leaving = client.EnsurePathAsync("cam-1", AHeldCamera(), gone.Token);
        while (clock.Waiting < 2)
        {
            await Task.Yield();
        }

        await gone.CancelAsync();
        var outcome = await Record.ExceptionAsync(() => leaving);
        var readsBefore = plane.RuntimeReads("cam-1");
        plane.NotReadyReads["cam-1"] = 1;
        await clock.DriveAsync(client.EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None), Step);

        outcome.Should().BeAssignableTo<OperationCanceledException>();
        plane.RuntimeReads("cam-1").Should().BeGreaterThan(readsBefore, "no cooldown was recorded, so the next viewer waits as usual");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_plane_that_cannot_say_whether_the_path_is_ready_is_waited_on_until_the_budget_and_then_handed_over(
        bool throws)
    {
        var plane = new Plane { RuntimeThrows = throws };
        if (!throws)
        {
            plane.RuntimeStatus = HttpStatusCode.InternalServerError;
        }

        var clock = new StepClock();

        var ensured = await clock.DriveAsync(
            Client(plane, clock: clock, readyWait: TimeSpan.FromSeconds(1))
                .EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None),
            Step);

        ensured.Should().BeTrue();
        plane.RuntimeReads("cam-1").Should().BeInRange(10, 11);
    }

    [Fact]
    public async Task A_read_that_stalls_does_not_stretch_the_wait_past_its_budget()
    {
        var plane = new Plane { RuntimeStalls = true };
        var clock = new StepClock();
        var ensuring = Client(plane, clock: clock, readyWait: TimeSpan.FromSeconds(4))
            .EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None);

        await plane.RuntimeReadStarted.Task;
        clock.Advance(TimeSpan.FromSeconds(4));

        (await ensuring).Should().BeTrue();
    }

    [Fact]
    public async Task A_path_that_is_already_ready_costs_one_read()
    {
        var plane = new Plane();

        await Client(plane).EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None);

        plane.RuntimeReads("cam-1").Should().Be(1);
    }

    [Fact]
    public async Task Leaves_a_path_that_is_already_registered_exactly_as_it_is()
    {
        var plane = new Plane();
        await Client(plane).EnsurePathAsync("cam-1", ACamera() with { HeldOpen = true }, CancellationToken.None);
        var afterFirst = plane.Calls.Count;

        var ensured = await Client(plane).EnsurePathAsync(
            "cam-1", ACamera() with { HeldOpen = true }, CancellationToken.None);

        ensured.Should().BeTrue();
        plane.Calls.Skip(afterFirst).Should().NotContain(
            call => call.Path.Contains("/paths/patch/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Patching_the_hold_sends_only_the_hold()
    {
        var plane = new Plane();
        plane.AlreadyHolds("cam-1", PulledAddress);

        (await Client(plane).PatchHoldAsync("cam-1", heldOpen: false, CancellationToken.None))
            .Should().BeTrue();

        var patch = plane.Calls.Single();
        patch.Path.Should().Contain("/paths/patch/cam-1");
        patch.Body.Should().Be("""{"sourceOnDemand":true}""");
    }

    [Fact]
    public async Task A_path_is_read_back_as_its_scheme_and_its_hold_and_no_more_of_its_source()
    {
        var plane = new Plane();
        plane.AlreadyHolds("reeve-pulled", "rtsp://user:secret@camera.invalid/stream");
        plane.AlreadyOnDemand("reeve-negotiated", "whep://backend.invalid/api/ingest");

        var registered = await Client(plane).RegisteredPathsAsync(CancellationToken.None);

        registered.Should().BeEquivalentTo([
            new MediaMtxRegisteredPath("reeve-pulled", "rtsp", HeldOpen: false),
            new MediaMtxRegisteredPath("reeve-negotiated", "whep", HeldOpen: false),
        ]);
        registered.Should().NotContain(path => path.SourceScheme!.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_path_that_is_published_to_reads_back_with_no_scheme()
    {
        var plane = new Plane();
        plane.AlreadyHolds("reeve-published", "publisher");

        var registered = await Client(plane).RegisteredPathsAsync(CancellationToken.None);

        registered.Single().SourceScheme.Should().BeNull();
        MediaPlaneCameraPaths.IsPullScheme(registered.Single().SourceScheme).Should().BeFalse();
    }

    [Fact]
    public async Task Registering_a_camera_asks_the_plane_to_add_that_path()
    {
        var plane = new Plane();

        var added = await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        added.Should().BeTrue();
        Added(plane).Path.Should().Be("/v3/config/paths/add/cam-1");
    }

    [Fact]
    public async Task The_registered_source_carries_the_credential_escaped_into_the_address()
    {
        var plane = new Plane();

        await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        Added(plane).Body.Should().Contain("operator:p%40ss%20word%2F1@camera.invalid:554");
    }

    [Fact]
    public async Task The_registered_source_keeps_a_non_ascii_credential_escaped()
    {
        var plane = new Plane();
        var camera = new MediaPlaneSource(new Uri("rtsp://camera.invalid:554/stream"), "operator", "has\u0142o1");

        await Client(plane).EnsurePathAsync("cam-1", camera, CancellationToken.None);

        var body = Added(plane).Body;
        body.Should().Contain("operator:has%C5%82o1@camera.invalid:554");
        body.ToCharArray().Should().NotBeEmpty().And.OnlyContain(c => c <= '\u007f');
    }

    [Fact]
    public async Task A_registered_camera_is_pulled_over_TCP()
    {
        var plane = new Plane();

        await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        Added(plane).Body.Should().Contain("\"rtspTransport\":\"tcp\"");
    }

    [Fact]
    public async Task Removing_a_camera_asks_the_plane_to_delete_that_path()
    {
        var plane = new Plane();
        plane.AlreadyHolds("cam-1", PulledAddress);

        var removed = await Client(plane).RemovePathAsync("cam-1", CancellationToken.None);

        removed.Should().BeTrue();
        plane.Calls.Should().ContainSingle()
            .Which.Path.Should().Be("/v3/config/paths/delete/cam-1");
    }

    [Fact]
    public async Task A_camera_the_plane_already_holds_is_registered_already()
    {
        var plane = new Plane();
        plane.AlreadyHolds("cam-1", PulledAddress);

        var registered = await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        registered.Should().BeTrue();
        plane.Calls.Should().NotContain(call => call.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task A_camera_the_plane_already_holds_is_not_asked_to_be_added_again()
    {
        var plane = new Plane();
        plane.AlreadyHolds("cam-1", PulledAddress);
        var recorder = new Recorder();

        for (var viewer = 0; viewer < 3; viewer++)
        {
            (await Client(plane, new Logger<MediaMtxControlClient>(new Wrapper(recorder)))
                .EnsurePathAsync("cam-1", ACamera(), CancellationToken.None)).Should().BeTrue();
        }

        Adds(plane).Should().Be(0);
        recorder.Lines.Should().BeEmpty();
    }

    [Fact]
    public async Task A_camera_a_plane_that_hides_credentials_already_holds_is_left_as_it_is()
    {
        var plane = new Plane { HidesCredentials = true };
        plane.AlreadyHolds("cam-1", PulledAddress);

        for (var viewer = 0; viewer < 3; viewer++)
        {
            (await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None)).Should().BeTrue();
        }

        plane.Calls.Should().NotContain(call => call.Method == HttpMethod.Delete);
        Adds(plane).Should().Be(0);
    }

    [Fact]
    public async Task A_path_this_replica_registered_on_a_plane_that_hides_credentials_is_not_recreated_by_its_next_viewer()
    {
        var plane = new Plane { HidesCredentials = true };
        var client = Client(plane);

        await client.EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);
        var again = await client.EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        again.Should().BeTrue();
        plane.Calls.Should().NotContain(call => call.Method == HttpMethod.Delete);
        Adds(plane).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_password_reaches_a_plane_that_hides_credentials_whether_or_not_the_backend_was_restarted(
        bool restarted)
    {
        var plane = new Plane { HidesCredentials = true };
        var client = Client(plane);
        await client.EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None);

        var changed = await (restarted ? Client(plane) : client).EnsurePathAsync(
            "cam-1", AHeldCamera() with { Password = "rotated" }, CancellationToken.None);

        changed.Should().BeTrue();
        plane.Holding("cam-1").Should().Be("rtsp://operator:rotated@camera.invalid:554/stream");
    }

    [Fact]
    public async Task A_replica_that_does_not_know_the_password_the_plane_holds_sends_the_address_once_and_nothing_else()
    {
        var plane = new Plane { HidesCredentials = true };
        plane.AlreadyHolds("cam-1", PulledAddress);
        var client = Client(plane);

        for (var viewer = 0; viewer < 3; viewer++)
        {
            (await client.EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None)).Should().BeTrue();
        }

        var patch = Patches(plane).Should().ContainSingle().Subject;
        JsonElement.Parse(patch.Body).EnumerateObject().Select(field => field.Name).Should().Equal("source");
        plane.Holding("cam-1").Should().Be(PulledAddress);
        plane.Calls.Should().NotContain(call => call.Method == HttpMethod.Delete);
        Adds(plane).Should().Be(0);
    }

    [Fact]
    public async Task A_new_password_that_another_replica_already_sent_does_not_recreate_the_path()
    {
        var plane = new Plane { HidesCredentials = true };
        var first = Client(plane);
        var second = Client(plane);
        await first.EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);
        await second.EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        var rotated = ACamera() with { Password = "rotated" };
        await first.EnsurePathAsync("cam-1", rotated, CancellationToken.None);
        await second.EnsurePathAsync("cam-1", rotated, CancellationToken.None);

        plane.Calls.Should().NotContain(call => call.Method == HttpMethod.Delete);
        Adds(plane).Should().Be(1);
    }

    [Fact]
    public async Task An_address_the_plane_did_not_take_is_sent_again_by_the_next_viewer_and_its_password_is_not_logged()
    {
        var plane = new Plane { HidesCredentials = true };
        plane.AlreadyHolds("cam-1", PulledAddress);
        plane.RefusesPatches = (HttpStatusCode.InternalServerError, """{"error":"cannot use operator:rotated"}""");
        var recorder = new Recorder();
        var client = Client(plane, new Logger<MediaMtxControlClient>(new Wrapper(recorder)));
        var rotated = ACamera() with { Password = "rotated" };

        (await client.EnsurePathAsync("cam-1", rotated, CancellationToken.None)).Should().BeFalse();
        plane.RefusesPatches = null;
        (await client.EnsurePathAsync("cam-1", rotated, CancellationToken.None)).Should().BeTrue();

        plane.Holding("cam-1").Should().Be("rtsp://operator:rotated@camera.invalid:554/stream");
        recorder.Lines.Should().NotBeEmpty().And.NotContain(line => line.Contains("rotated"));
    }

    [Fact]
    public async Task A_new_password_for_a_camera_that_was_down_is_waited_for()
    {
        var plane = new Plane { HidesCredentials = true };
        var clock = new StepClock();
        plane.NotReadyReads["cam-1"] = int.MaxValue;
        var client = Client(plane, clock: clock, readyWait: TimeSpan.FromSeconds(1));
        await clock.DriveAsync(client.EnsurePathAsync("cam-1", AHeldCamera(), CancellationToken.None), Step);
        plane.NotReadyReads["cam-1"] = 2;

        await clock.DriveAsync(
            client.EnsurePathAsync("cam-1", AHeldCamera() with { Password = "rotated" }, CancellationToken.None), Step);

        plane.NotReadyReads["cam-1"].Should().Be(0);
    }

    [Fact]
    public async Task A_plane_that_hides_credentials_but_holds_another_camera_address_has_the_path_recreated()
    {
        var plane = new Plane { HidesCredentials = true };
        plane.AlreadyHolds("cam-1", "rtsp://operator:secret@elsewhere.invalid:554/stream");

        await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        plane.Calls.Should().ContainSingle(call => call.Method == HttpMethod.Delete);
        Added(plane).Body.Should().Contain("camera.invalid:554/stream");
    }

    [Fact]
    public async Task A_path_held_without_credentials_is_recreated_for_a_camera_that_now_needs_them()
    {
        var plane = new Plane { HidesCredentials = true };
        plane.AlreadyHolds("cam-1", "rtsp://camera.invalid:554/stream");

        await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        plane.Calls.Should().ContainSingle(call => call.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task A_camera_another_replica_registered_between_the_read_and_the_add_is_registered_already()
    {
        var plane = new Plane { AnotherReplicaAddsFirst = PulledAddress };

        var registered = await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        registered.Should().BeTrue();
        plane.Calls.Should().NotContain(call => call.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task The_plane_s_reason_for_a_refusal_reaches_the_log_without_the_camera_password()
    {
        var plane = new Plane
        {
            RefusesAdds = (HttpStatusCode.BadRequest,
                $$"""{"status":"error","error":"'{{PulledAddress}}' is not a valid URL"}"""),
        };
        var recorder = new Recorder();

        await Client(plane, new Logger<MediaMtxControlClient>(new Wrapper(recorder)))
            .EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        recorder.Lines.Should().Contain(line => line.Contains("is not a valid URL", StringComparison.Ordinal));
        recorder.Lines.Should().NotContainMatch("*p%40ss*");
        recorder.Lines.Should().NotContainMatch("*p@ss word/1*");
    }

    [Fact]
    public async Task A_registration_the_plane_refused_is_not_sent_again_until_its_pause_ends()
    {
        var clock = new Clock();
        var refusals = new MediaPlaneAddRefusals(clock);
        var plane = new Plane { RefusesAdds = (HttpStatusCode.BadRequest, """{"error":"invalid"}""") };

        async Task<bool> Viewer() =>
            await Client(plane, refusals: refusals).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        (await Viewer()).Should().BeFalse();
        clock.Now += TimeSpan.FromSeconds(2);
        (await Viewer()).Should().BeFalse();
        Adds(plane).Should().Be(1, "the second still arrived inside the pause the first refusal earned");

        clock.Now += MediaPlaneAddRefusals.FirstPause;
        await Viewer();
        Adds(plane).Should().Be(2);

        clock.Now += MediaPlaneAddRefusals.FirstPause + TimeSpan.FromSeconds(1);
        await Viewer();
        Adds(plane).Should().Be(2);
    }

    [Fact]
    public async Task The_pause_never_grows_past_its_ceiling()
    {
        var clock = new Clock();
        var refusals = new MediaPlaneAddRefusals(clock);
        var plane = new Plane { RefusesAdds = (HttpStatusCode.BadRequest, """{"error":"invalid"}""") };

        for (var round = 0; round < 12; round++)
        {
            await Client(plane, refusals: refusals).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);
            clock.Now += MediaPlaneAddRefusals.LongestPause;
        }

        Adds(plane).Should().Be(12);
    }

    [Fact]
    public async Task A_changed_registration_is_asked_at_once_even_while_the_old_one_is_paused()
    {
        var refusals = new MediaPlaneAddRefusals(new Clock());
        var plane = new Plane { RefusesAdds = (HttpStatusCode.BadRequest, """{"error":"invalid"}""") };
        await Client(plane, refusals: refusals).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);
        plane.RefusesAdds = null;

        var registered = await Client(plane, refusals: refusals).EnsurePathAsync(
            "cam-1", ACamera() with { Password = "corrected" }, CancellationToken.None);

        registered.Should().BeTrue();
        Adds(plane).Should().Be(2);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_refusal_about_the_channel_and_not_the_body_is_asked_again_by_the_next_viewer(
        HttpStatusCode status)
    {
        var refusals = new MediaPlaneAddRefusals(new Clock());
        var plane = new Plane { RefusesAdds = (status, "not the body") };

        await Client(plane, refusals: refusals).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);
        await Client(plane, refusals: refusals).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        Adds(plane).Should().Be(2);
    }

    [Fact]
    public async Task The_already_exists_answer_of_a_race_does_not_pause_the_camera()
    {
        var refusals = new MediaPlaneAddRefusals(new Clock());
        var plane = new Plane { AnotherReplicaAddsFirst = PulledAddress };
        await Client(plane, refusals: refusals).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);
        await Client(plane).RemovePathAsync("cam-1", CancellationToken.None);

        var registered = await Client(plane, refusals: refusals)
            .EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        registered.Should().BeTrue();
        Adds(plane).Should().Be(2);
    }

    [Fact]
    public async Task A_plane_that_would_not_answer_the_read_is_not_sent_an_add()
    {
        var plane = new Plane { ReadsAnswer = HttpStatusCode.ServiceUnavailable };

        var registered = await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        registered.Should().BeFalse();
        Adds(plane).Should().Be(0, "an add to a plane that would not answer a read only costs the viewer a timeout");
    }

    [Fact]
    public async Task A_path_that_exists_with_no_readable_source_is_not_mistaken_for_an_absent_one()
    {
        var plane = new Plane { HoldsWithoutSource = "cam-1" };

        await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        Adds(plane).Should().Be(0);
        plane.Calls.Should().NotContain(call => call.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task A_refused_add_whose_read_back_went_unanswered_does_not_pause_the_camera()
    {
        var refusals = new MediaPlaneAddRefusals(new Clock());
        var plane = new Plane { RefusesAdds = (HttpStatusCode.BadRequest, """{"error":"invalid"}""") };
        var client = Client(plane, refusals: refusals);
        var reads = 0;
        plane.OnRead = () => ++reads == 2 ? HttpStatusCode.ServiceUnavailable : null;

        await client.EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);
        await client.EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        Adds(plane).Should().Be(2, "nothing established that the plane was judging the body");
    }

    [Fact]
    public async Task A_recreated_path_another_replica_registered_first_is_registered_and_not_paused()
    {
        var refusals = new MediaPlaneAddRefusals(new Clock());
        var plane = new Plane { AnotherReplicaAddsFirst = PulledAddress };
        plane.AlreadyHolds("cam-1", "rtsp://operator:old@camera.invalid:554/stream");

        var registered = await Client(plane, refusals: refusals)
            .EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);
        await Client(plane).RemovePathAsync("cam-1", CancellationToken.None);
        await Client(plane, refusals: refusals).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        registered.Should().BeTrue();
        Adds(plane).Should().Be(2, "the race's already-exists answer is not a verdict on the body");
    }

    [Fact]
    public async Task A_recreated_path_another_replica_registered_first_takes_this_replica_s_password_when_the_plane_hides_it()
    {
        var plane = new Plane
        {
            HidesCredentials = true,
            AnotherReplicaAddsFirst = "rtsp://operator:old@camera.invalid:554/stream",
        };
        plane.AlreadyHolds("cam-1", "rtsp://operator:old@elsewhere.invalid:554/stream");

        var registered = await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        registered.Should().BeTrue();
        plane.Holding("cam-1").Should().Be(PulledAddress);
    }

    [Fact]
    public void Viewers_refused_together_when_a_pause_ends_are_one_retry_and_not_one_each()
    {
        var clock = new Clock();
        var refusals = new MediaPlaneAddRefusals(clock);

        var first = refusals.Refused("cam-1", "body");
        clock.Now += first;
        var retried = refusals.Refused("cam-1", "body");
        var alongside = refusals.Refused("cam-1", "body");

        alongside.Should().Be(retried);
        clock.Now += retried;
        refusals.IsPaused("cam-1", "body").Should().BeFalse();
    }

    [Fact]
    public async Task A_reason_that_echoes_only_the_password_still_never_logs_it()
    {
        var plane = new Plane
        {
            RefusesAdds = (HttpStatusCode.BadRequest,
                """{"error":"invalid credential 'p%40ss%20word%2F1' (raw 'p@ss word/1')"}"""),
        };
        var recorder = new Recorder();

        await Client(plane, new Logger<MediaMtxControlClient>(new Wrapper(recorder)))
            .EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        recorder.Lines.Should().Contain(line => line.Contains("invalid credential", StringComparison.Ordinal));
        recorder.Lines.Should().NotContainMatch("*p%40ss*");
        recorder.Lines.Should().NotContainMatch("*p@ss word/1*");
    }

    [Fact]
    public async Task A_paused_replacement_leaves_the_registration_the_plane_already_holds()
    {
        var refusals = new MediaPlaneAddRefusals(new Clock());
        var plane = new Plane { RefusesAdds = (HttpStatusCode.BadRequest, """{"error":"invalid"}""") };
        await Client(plane, refusals: refusals).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);
        plane.AlreadyHolds("cam-1", "rtsp://operator:old@camera.invalid:554/stream");

        await Client(plane, refusals: refusals).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        plane.Calls.Should().NotContain(call => call.Method == HttpMethod.Delete,
            "removing a working registration for an add that will not be sent leaves the camera with nothing");
    }

    [Fact]
    public async Task A_camera_whose_address_changed_is_removed_before_it_is_added_again()
    {
        var plane = new Plane();
        plane.AlreadyHolds("cam-1", "rtsp://operator:old@camera.invalid:554/stream");

        var registered = await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        registered.Should().BeTrue();
        plane.Calls.Select(call => call.Path).Should().ContainInOrder(
            "/v3/config/paths/delete/cam-1", "/v3/config/paths/add/cam-1");
        plane.Calls.Should().NotContain(call => call.Path.Contains("patch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Removal_uses_the_verb_the_plane_routes()
    {
        var plane = new Plane();

        await Client(plane).RemovePathAsync("cam-1", CancellationToken.None);

        plane.Calls.Should().ContainSingle().Which.Method.Should().Be(HttpMethod.Delete);
    }

    [Fact]
    public async Task Every_call_carries_the_credential_the_plane_knows_the_backend_by()
    {
        var plane = new Plane();
        plane.AlreadyHolds("cam-1", "rtsp://operator:old@camera.invalid:554/stream");

        await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        plane.Calls.Should().HaveCountGreaterThan(1);
        plane.Calls.Should().NotBeEmpty().And.OnlyContain(call => call.Credential == "Basic cmVldmU6cGxhbmUtcGFzc3dvcmQ=");
    }

    [Fact]
    public async Task A_camera_password_never_reaches_the_log_when_the_plane_refuses()
    {
        var plane = new Plane { Status = HttpStatusCode.BadRequest };
        var recorder = new Recorder();

        var added = await Client(plane, new Logger<MediaMtxControlClient>(new Wrapper(recorder)))
            .EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        added.Should().BeFalse();
        recorder.Lines.Should().NotBeEmpty();
        recorder.Lines.Should().NotContainMatch("*p@ss word/1*");
        recorder.Lines.Should().NotContainMatch("*p%40ss*");
    }

    [Fact]
    public async Task A_plane_that_does_not_answer_costs_the_caller_a_false_and_not_an_exception()
    {
        var plane = new Plane { Throws = new HttpRequestException("no route to host") };

        var added = await Client(plane).EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        added.Should().BeFalse();
    }

    [Fact]
    public async Task Every_path_the_plane_holds_is_read_back_past_the_first_page()
    {
        var plane = new Plane();
        for (var index = 0; index < 250; index++)
        {
            plane.AlreadyHolds($"reeve-{index:000}", PulledAddress);
        }

        var names = await Client(plane).RegisteredPathsAsync(CancellationToken.None);

        names.Should().HaveCount(250);
    }

    [Fact]
    public async Task Reading_the_paths_back_never_logs_a_camera_password()
    {
        var plane = new Plane();
        plane.AlreadyHolds("cam-1", PulledAddress);
        var recorder = new Recorder();

        await Client(plane, new Logger<MediaMtxControlClient>(new Wrapper(recorder)))
            .RegisteredPathsAsync(CancellationToken.None);

        recorder.Lines.Should().NotContainMatch("*p%40ss*");
    }

    [Fact]
    public async Task A_plane_that_does_not_answer_the_list_yields_no_paths_rather_than_throwing()
    {
        var plane = new Plane { Throws = new HttpRequestException("no route to host") };

        var names = await Client(plane).RegisteredPathsAsync(CancellationToken.None);

        names.Should().BeEmpty();
    }

    [Fact]
    public async Task A_plane_with_no_control_address_registers_nothing()
    {
        var plane = new Plane();
        var client = new MediaMtxControlClient(
            new HttpClient(plane),
            FixedMediaPlaneSettings.Of(new MediaPlaneSettings ()),
            new MediaPlaneAddRefusals(new Clock()),
            new MediaPlaneUnreadyPaths(TimeProvider.System),
            new MediaPlaneRegisteredCredentials(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MediaMtxControlClient>.Instance);

        var added = await client.EnsurePathAsync("cam-1", ACamera(), CancellationToken.None);

        added.Should().BeFalse();
        plane.Calls.Should().BeEmpty();
    }

    private sealed class Wrapper(ILogger inner) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider) { }

        public ILogger CreateLogger(string categoryName) => inner;

        public void Dispose() { }
    }

    [Fact]
    public async Task Reports_the_video_codec_a_camera_is_actually_publishing()
    {
        var plane = new Plane();
        plane.Publishing["cam"] = [("H265", 1280)];

        var codec = await Client(plane).PublishedVideoCodecAsync("cam", CancellationToken.None);

        codec.Should().Be("H265");
        plane.Calls.Should().Contain(call =>
            call.Path.Contains("/paths/get/cam", StringComparison.Ordinal)
            && !call.Path.Contains("/config/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Answers_with_the_video_track_and_not_the_sound()
    {
        var plane = new Plane();
        plane.Publishing["cam"] = [("Opus", null), ("H264", 1920)];

        var codec = await Client(plane).PublishedVideoCodecAsync("cam", CancellationToken.None);

        codec.Should().Be("H264");
    }

    [Fact]
    public async Task Says_nothing_about_a_path_the_plane_is_not_carrying()
    {
        var codec = await Client(new Plane()).PublishedVideoCodecAsync("cam", CancellationToken.None);

        codec.Should().BeNull();
    }

    [Fact]
    public async Task Says_nothing_when_a_path_carries_no_video_at_all()
    {
        var plane = new Plane();
        plane.Publishing["cam"] = [("Opus", null)];

        var codec = await Client(plane).PublishedVideoCodecAsync("cam", CancellationToken.None);

        codec.Should().BeNull();
    }

    [Fact]
    public async Task A_plane_that_cannot_be_reached_says_nothing_rather_than_failing_the_request()
    {
        var plane = new Plane { Throws = new HttpRequestException("no route") };

        var codec = await Client(plane).PublishedVideoCodecAsync("cam", CancellationToken.None);

        codec.Should().BeNull();
    }

    private sealed class StubHandler(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requested.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private static MediaMtxControlClient ClientOver(HttpMessageHandler handler) =>
        new(new HttpClient(handler),
            FixedMediaPlaneSettings.Of(new MediaPlaneSettings
            {
                ControlAddress = new Uri("http://plane.invalid:9997/"),
                SignallingAddress = new Uri("http://plane.invalid:8889/"),
                Username = "reeve",
                Password = "p",
            }),
            new MediaPlaneAddRefusals(new Clock()),
            new MediaPlaneUnreadyPaths(TimeProvider.System),
            new MediaPlaneRegisteredCredentials(),
            NullLogger<MediaMtxControlClient>.Instance);

    [Fact]
    public async Task Live_paths_are_projected_without_the_camera_password()
    {
        var handler = new StubHandler("""
            {"itemCount":1,"pageCount":1,"items":[
              {"name":"reeve-abc","source":{"type":"rtspSource","id":"s1"},
               "ready":true,"readyTime":"2026-09-08T10:00:00Z",
               "tracks":["H264"],
               "tracks2":[{"codec":"H264","codecProps":{"width":1920,"height":1080}}],
               "bytesReceived":1024,"bytesSent":2048,
               "readers":[{"type":"webRTCSession","id":"r1"}]}]}
            """);
        var client = ClientOver(handler);

        var paths = await client.LivePathsAsync(CancellationToken.None);

        paths.Should().ContainSingle();
        var path = paths[0];
        path.Name.Should().Be("reeve-abc");
        path.Ready.Should().BeTrue();
        path.Readers.Should().Be(1);
        path.BytesReceived.Should().Be(1024);
        path.VideoCodec.Should().Be("H264");
        typeof(MediaMtxLivePath).GetProperties().Select(p => p.Name)
            .Should().NotContain("Source");
    }

    [Fact]
    public async Task A_camera_that_publishes_its_sound_first_still_names_the_picture()
    {
        var handler = new StubHandler("""
            {"itemCount":1,"pageCount":1,"items":[
              {"name":"reeve-e703","ready":true,"tracks":["MPEG-4 Audio","H264"],
               "tracks2":[{"codec":"MPEG-4 Audio","codecProps":{"sampleRate":16000,"channelCount":1}},
                          {"codec":"H264","codecProps":{"width":2688,"height":1520,"profile":"Main"}}],
               "bytesReceived":10,"bytesSent":20}]}
            """);

        var paths = await ClientOver(handler).LivePathsAsync(CancellationToken.None);

        paths.Single().VideoCodec.Should().Be("H264");
    }

    [Fact]
    public async Task A_row_with_an_unreadable_field_does_not_cost_the_rest_of_the_page()
    {
        var handler = new StubHandler("""
            {"itemCount":2,"pageCount":1,"items":[
              {"name":"reeve-odd","bytesReceived":"not-a-number","bytesSent":null,"tracks2":[123]},
              {"name":"reeve-fine","bytesReceived":10,"bytesSent":20,
               "tracks2":[{"codec":"H264","codecProps":{"width":1920}}]}]}
            """);
        var client = ClientOver(handler);

        var paths = await client.LivePathsAsync(CancellationToken.None);

        paths.Should().HaveCount(2);
        paths.Should().Contain(p => p.Name == "reeve-fine" && p.BytesReceived == 10 && p.VideoCodec == "H264");
        paths.Should().Contain(p => p.Name == "reeve-odd" && p.BytesReceived == 0 && p.VideoCodec == null);
    }

    [Fact]
    public async Task A_null_codecProps_on_a_live_row_does_not_hide_the_track_behind_it()
    {
        var handler = new StubHandler("""
            {"itemCount":1,"pageCount":1,"items":[
              {"name":"reeve-null-props","ready":true,
               "tracks2":[{"codec":"Opus","codecProps":null},
                          {"codec":"H265","codecProps":{"width":3840,"height":2160}}]}]}
            """);

        var paths = await ClientOver(handler).LivePathsAsync(CancellationToken.None);

        paths.Single().VideoCodec.Should().Be("H265");
    }

    [Fact]
    public async Task Session_counts_come_from_their_own_endpoints()
    {
        var handler = new StubHandler("""{"itemCount":3,"pageCount":1,"items":[{},{},{}]}""");
        var client = ClientOver(handler);

        (await client.WebRtcSessionCountAsync(CancellationToken.None)).Should().Be(3);
        (await client.RtspReaderCountAsync(CancellationToken.None)).Should().Be(3);
    }

    [Fact]
    public async Task A_count_reads_the_servers_own_total_instead_of_walking_every_page()
    {
        var handler = new StubHandler("""{"itemCount":7,"pageCount":3,"items":[{}]}""");
        var client = ClientOver(handler);

        var count = await client.WebRtcSessionCountAsync(CancellationToken.None);

        count.Should().Be(7);
        handler.Requested.Should().ContainSingle();
    }

    [Fact]
    public async Task An_unauthenticated_plane_is_not_reported_as_an_empty_one()
    {
        var handler = new StubHandler(
            body: """{"status":"error","error":"authentication error"}""",
            status: HttpStatusCode.Unauthorized);
        var client = ClientOver(handler);

        (await client.WebRtcSessionCountAsync(CancellationToken.None)).Should().BeNull();
        (await client.LivePathsAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Each_diagnostic_read_requests_its_own_endpoint()
    {
        var handler = new StubHandler("""{"itemCount":0,"pageCount":0,"items":[]}""");
        var client = ClientOver(handler);

        await client.LivePathsAsync(CancellationToken.None);
        await client.WebRtcSessionCountAsync(CancellationToken.None);
        await client.RtspReaderCountAsync(CancellationToken.None);

        handler.Requested.Should().ContainSingle(
            path => path.StartsWith("/v3/paths/list", StringComparison.Ordinal));
        handler.Requested.Should().ContainSingle(
            path => path.StartsWith("/v3/webrtcsessions/list", StringComparison.Ordinal));
        handler.Requested.Should().ContainSingle(
            path => path.StartsWith("/v3/rtspsessions/list", StringComparison.Ordinal));
    }

    private sealed class Wedged : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromException<HttpResponseMessage>(
                new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."));
    }

    private sealed class Attentive : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task A_plane_that_times_out_reads_as_one_that_did_not_answer()
    {
        var client = ClientOver(new Wedged());

        (await client.WebRtcSessionCountAsync(CancellationToken.None)).Should().BeNull();
        (await client.RtspReaderCountAsync(CancellationToken.None)).Should().BeNull();
        (await client.RegisteredPathsAsync(CancellationToken.None)).Should().BeEmpty();
        (await client.LivePathsAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_plane_that_times_out_holds_nothing_this_call_can_see()
    {
        var client = ClientOver(new Wedged());

        (await client.HoldsPathAsync("cam-1", CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_caller_who_gave_up_still_gets_the_cancellation()
    {
        var client = ClientOver(new Attentive());
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        await FluentActions.Awaiting(() => client.WebRtcSessionCountAsync(caller.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => client.HoldsPathAsync("cam-1", caller.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [GeneratedRegex("^([a-z]+://)[^:@/]*(:([^@/]*))?@")]
    private static partial Regex CredentialedUrl();
}
