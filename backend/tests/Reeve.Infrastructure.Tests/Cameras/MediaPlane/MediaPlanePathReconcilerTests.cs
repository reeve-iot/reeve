using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class MediaPlanePathReconcilerTests
{
    private sealed record Held(string Source, bool HeldOpen, int Readers, bool Live = true);

    private sealed class Plane : HttpMessageHandler
    {
        private readonly Dictionary<string, Held> paths = new(StringComparer.Ordinal);

        public Action? OnList { get; set; }

        public Action<string>? OnRuntimeRead { get; set; }

        public void Reading(string path, int readers) =>
            paths[path] = paths[path] with { Readers = readers };

        public IReadOnlyCollection<string> Paths => paths.Keys;

        public List<string> Deleted { get; } = [];

        public List<(string Path, bool HeldOpen)> Patched { get; } = [];

        public bool IsHeldOpen(string path) => paths[path].HeldOpen;

        public void Holds(string path) => Holds(path, heldOpen: false);

        public void Holds(string path, bool heldOpen, int readers = 0, bool live = true) =>
            paths[path] = new Held("rtsp://user:secret@camera/s", heldOpen, readers, live);

        public void HoldsHostNegotiated(string path, bool heldOpen = false) =>
            paths[path] = new Held("whep://backend/api/ingest", heldOpen, 0);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var route = request.RequestUri!.AbsolutePath;
            if (route.EndsWith("/config/paths/list", StringComparison.Ordinal))
            {
                OnList?.Invoke();
                OnList = null;
                return Task.FromResult(Configured(request.RequestUri.Query));
            }

            if (route.EndsWith("/v3/paths/list", StringComparison.Ordinal))
            {
                return Task.FromResult(Live(request.RequestUri.Query));
            }

            if (route.Contains("/v3/paths/get/", StringComparison.Ordinal))
            {
                return Task.FromResult(Runtime(Uri.UnescapeDataString(route.Split('/').Last())));
            }

            var name = Uri.UnescapeDataString(route.Split('/').Last());
            if (route.Contains("/patch/", StringComparison.Ordinal))
            {
                return Task.FromResult(Patch(name, request));
            }

            Deleted.Add(name);
            return Task.FromResult(new HttpResponseMessage(
                paths.Remove(name) ? HttpStatusCode.OK : HttpStatusCode.NotFound));
        }

        private HttpResponseMessage Patch(string name, HttpRequestMessage request)
        {
            var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result);
            var heldOpen = !body.RootElement.GetProperty("sourceOnDemand").GetBoolean();
            Patched.Add((name, heldOpen));
            paths[name] = paths[name] with { HeldOpen = heldOpen };
            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        private HttpResponseMessage Runtime(string name)
        {
            if (!paths.TryGetValue(name, out var held) || !held.Live)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            OnRuntimeRead?.Invoke(name);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    name,
                    ready = held.HeldOpen || held.Readers > 0,
                    readers = Enumerable.Range(0, paths[name].Readers).Select(_ => new { type = "rtspSession" }),
                })),
            };
        }

        private HttpResponseMessage Configured(string query) =>
            Page(query, paths.Count, page => page == 0
                ? paths.Select(entry => new
                {
                    name = entry.Key,
                    source = entry.Value.Source,
                    sourceOnDemand = !entry.Value.HeldOpen,
                })
                : []);

        private HttpResponseMessage Live(string query)
        {
            var named = paths.Where(entry => entry.Value.Live).ToList();
            return Page(query, named.Count, page => page == 0
                ? named.Select(entry => new
                {
                    name = entry.Key,
                    ready = entry.Value.HeldOpen || entry.Value.Readers > 0,
                    readers = Enumerable.Range(0, entry.Value.Readers).Select(_ => new { type = "rtspSession" }),
                })
                : []);
        }

        private static HttpResponseMessage Page(string query, int count, Func<int, object> items)
        {
            var page = query.Contains("page=", StringComparison.Ordinal)
                ? int.Parse(query.Split("page=")[1].Split('&')[0])
                : 0;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    itemCount = count,
                    pageCount = count == 0 ? 0 : 1,
                    items = items(page),
                })),
            };
        }
    }

    private static readonly Guid Instance = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static ReeveDbContext Database() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static MediaPlanePathReconciler Reconciler(
        Plane plane,
        ReeveDbContext database,
        bool configured = true,
        StoredMediaPlaneSwitches? asked = null)
    {
        var options = Options_(configured);
        return new MediaPlanePathReconciler(
            new MediaMtxControlClient(
                new HttpClient(plane),
                Options.Create(options),
                new MediaPlaneAddRefusals(TimeProvider.System),
                new MediaPlaneUnreadyPaths(TimeProvider.System),
                new MediaPlaneRegisteredCredentials(),
                NullLogger<MediaMtxControlClient>.Instance),
            database,
            MediaPlaneSwitchesTests.Over(options, asked ?? new StoredMediaPlaneSwitches(true, true, true)),
            Options.Create(options),
            NullLogger<MediaPlanePathReconciler>.Instance);
    }

    private static CameraMediaPlaneOptions Options_(bool configured) =>
        new()
        {
            Enabled = configured,
            ControlAddress = new Uri("http://plane.invalid:9997/"),
            SignallingAddress = new Uri("http://plane.invalid:8889/"),
            Username = configured ? "reeve" : null,
        };

    private static StoredMediaPlaneSwitches AllOff => new(false, false, false);

    private static DeviceSource ACamera(string externalId) =>
        new(Instance, externalId, "camera", null, DateTimeOffset.UtcNow);

    [Fact]
    public async Task A_path_whose_camera_no_longer_exists_is_removed_from_the_plane()
    {
        var plane = new Plane();
        plane.Holds(MediaPlanePathNames.For(Instance, "deleted-camera"));
        using var database = Database();

        await Reconciler(plane, database).SweepAsync(CancellationToken.None);

        plane.Paths.Should().BeEmpty();
    }

    [Fact]
    public async Task A_path_whose_camera_still_exists_is_left_alone()
    {
        var plane = new Plane();
        var path = MediaPlanePathNames.For(Instance, "front-door");
        plane.Holds(path);
        using var database = Database();
        database.DeviceSources.Add(ACamera("front-door"));
        await database.SaveChangesAsync();

        await Reconciler(plane, database).SweepAsync(CancellationToken.None);

        plane.Deleted.Should().BeEmpty();
        plane.Paths.Should().Contain(path);
    }

    [Fact]
    public async Task A_path_this_backend_never_registered_is_left_alone()
    {
        var plane = new Plane();
        plane.Holds("all_others");
        plane.Holds("operators-own-camera");
        using var database = Database();

        await Reconciler(plane, database).SweepAsync(CancellationToken.None);

        plane.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_camera_that_was_re_keyed_loses_the_path_its_old_source_id_had()
    {
        var plane = new Plane();
        var stale = MediaPlanePathNames.For(Instance, "old-source-id");
        var current = MediaPlanePathNames.For(Instance, "new-source-id");
        plane.Holds(stale);
        plane.Holds(current);
        using var database = Database();
        database.DeviceSources.Add(ACamera("new-source-id"));
        await database.SaveChangesAsync();

        await Reconciler(plane, database).SweepAsync(CancellationToken.None);

        plane.Deleted.Should().Equal(stale);
        plane.Paths.Should().Equal(current);
    }

    [Fact]
    public async Task A_camera_registered_while_the_sweep_runs_keeps_its_path()
    {
        var plane = new Plane();
        using var database = Database();
        var path = MediaPlanePathNames.For(Instance, "just-discovered");
        plane.OnList = () =>
        {
            database.DeviceSources.Add(ACamera("just-discovered"));
            database.SaveChanges();
            plane.Holds(path);
        };

        await Reconciler(plane, database).SweepAsync(CancellationToken.None);

        plane.Deleted.Should().BeEmpty();
        plane.Paths.Should().Contain(path);
    }

    [Fact]
    public async Task A_held_open_path_is_released_to_its_camera_when_both_live_rungs_are_off()
    {
        var plane = new Plane();
        var path = MediaPlanePathNames.For(Instance, "front-door");
        plane.Holds(path, heldOpen: true);
        using var database = Database();
        database.DeviceSources.Add(ACamera("front-door"));
        await database.SaveChangesAsync();

        await Reconciler(plane, database, asked: AllOff).SweepAsync(CancellationToken.None);

        plane.Patched.Should().Equal((path, false));
        plane.IsHeldOpen(path).Should().BeFalse();
        plane.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_path_someone_is_reading_keeps_its_hold_until_the_reader_leaves()
    {
        var plane = new Plane();
        var path = MediaPlanePathNames.For(Instance, "front-door");
        plane.Holds(path, heldOpen: true, readers: 1);
        using var database = Database();
        database.DeviceSources.Add(ACamera("front-door"));
        await database.SaveChangesAsync();

        await Reconciler(plane, database, asked: AllOff).SweepAsync(CancellationToken.None);

        plane.Patched.Should().BeEmpty();
        plane.IsHeldOpen(path).Should().BeTrue();
    }

    [Fact]
    public async Task A_path_the_runtime_listing_never_named_is_left_alone()
    {
        var plane = new Plane();
        var path = MediaPlanePathNames.For(Instance, "front-door");
        plane.Holds(path, heldOpen: true, live: false);
        using var database = Database();
        database.DeviceSources.Add(ACamera("front-door"));
        await database.SaveChangesAsync();

        await Reconciler(plane, database, asked: AllOff).SweepAsync(CancellationToken.None);

        plane.Patched.Should().BeEmpty();
    }

    [Fact]
    public async Task A_released_path_is_held_open_again_when_a_rung_comes_back()
    {
        var plane = new Plane();
        var path = MediaPlanePathNames.For(Instance, "front-door");
        plane.Holds(path, heldOpen: false);
        using var database = Database();
        database.DeviceSources.Add(ACamera("front-door"));
        await database.SaveChangesAsync();

        await Reconciler(plane, database, asked: new StoredMediaPlaneSwitches(true, false, false))
            .SweepAsync(CancellationToken.None);

        plane.Patched.Should().Equal((path, true));
        plane.IsHeldOpen(path).Should().BeTrue();
    }

    [Fact]
    public async Task A_host_negotiated_path_is_never_held_open_however_the_rungs_read()
    {
        var plane = new Plane();
        var path = MediaPlanePathNames.For(Instance, "doorbell");
        plane.HoldsHostNegotiated(path);
        using var database = Database();
        database.DeviceSources.Add(ACamera("doorbell"));
        await database.SaveChangesAsync();

        await Reconciler(plane, database).SweepAsync(CancellationToken.None);

        plane.Patched.Should().BeEmpty();
    }

    [Fact]
    public async Task Transcoding_left_on_does_not_keep_a_camera_dialled_by_itself()
    {
        var plane = new Plane();
        var path = MediaPlanePathNames.For(Instance, "front-door");
        plane.Holds(path, heldOpen: true);
        using var database = Database();
        database.DeviceSources.Add(ACamera("front-door"));
        await database.SaveChangesAsync();

        await Reconciler(plane, database, asked: new StoredMediaPlaneSwitches(false, false, true))
            .SweepAsync(CancellationToken.None);

        plane.Patched.Should().Equal((path, false));
    }

    [Fact]
    public async Task A_path_already_holding_what_the_switches_ask_for_is_not_patched()
    {
        var plane = new Plane();
        plane.Holds(MediaPlanePathNames.For(Instance, "front-door"), heldOpen: true);
        using var database = Database();
        database.DeviceSources.Add(ACamera("front-door"));
        await database.SaveChangesAsync();

        await Reconciler(plane, database).SweepAsync(CancellationToken.None);

        plane.Patched.Should().BeEmpty();
    }

    [Fact]
    public async Task A_path_whose_camera_is_gone_is_dropped_rather_than_patched()
    {
        var plane = new Plane();
        var stale = MediaPlanePathNames.For(Instance, "deleted-camera");
        plane.Holds(stale, heldOpen: true);
        using var database = Database();

        await Reconciler(plane, database, asked: AllOff).SweepAsync(CancellationToken.None);

        plane.Deleted.Should().Equal(stale);
        plane.Patched.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pass_that_left_a_hold_alone_reports_itself_unfinished()
    {
        var plane = new Plane();
        plane.Holds(MediaPlanePathNames.For(Instance, "front-door"), heldOpen: true, readers: 1);
        using var database = Database();
        database.DeviceSources.Add(ACamera("front-door"));
        await database.SaveChangesAsync();

        var outcome = await Reconciler(plane, database, asked: AllOff).SweepAsync(CancellationToken.None);

        outcome.Pending.Should().BeTrue();
    }

    [Fact]
    public async Task A_pass_with_every_hold_where_it_belongs_reports_itself_finished()
    {
        var plane = new Plane();
        plane.Holds(MediaPlanePathNames.For(Instance, "front-door"), heldOpen: true);
        using var database = Database();
        database.DeviceSources.Add(ACamera("front-door"));
        await database.SaveChangesAsync();

        var outcome = await Reconciler(plane, database).SweepAsync(CancellationToken.None);

        outcome.Pending.Should().BeFalse();
    }

    [Fact]
    public async Task A_viewer_who_arrives_after_the_listing_still_keeps_their_stream()
    {
        var plane = new Plane();
        var watched = MediaPlanePathNames.For(Instance, "front-door");
        var idle = MediaPlanePathNames.For(Instance, "garage");
        plane.Holds(watched, heldOpen: true);
        plane.Holds(idle, heldOpen: true);
        using var database = Database();
        database.DeviceSources.AddRange(ACamera("front-door"), ACamera("garage"));
        await database.SaveChangesAsync();

        plane.OnRuntimeRead = name =>
        {
            if (name == watched)
            {
                plane.Reading(watched, 1);
            }
        };

        var outcome = await Reconciler(plane, database, asked: AllOff).SweepAsync(CancellationToken.None);

        plane.Patched.Should().Equal((idle, false));
        plane.IsHeldOpen(watched).Should().BeTrue();
        outcome.Pending.Should().BeTrue();
    }

    [Fact]
    public async Task A_plane_that_is_not_configured_is_never_asked_anything()
    {
        var plane = new Plane();
        plane.Holds(MediaPlanePathNames.For(Instance, "deleted-camera"));
        using var database = Database();

        await Reconciler(plane, database, configured: false).SweepAsync(CancellationToken.None);

        plane.Deleted.Should().BeEmpty();
        plane.Paths.Should().HaveCount(1);
    }
}
