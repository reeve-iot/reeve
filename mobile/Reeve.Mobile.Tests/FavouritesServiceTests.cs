using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class FavouritesServiceTests
{
    private static readonly IReadOnlyDictionary<string, object?> EmptyProps =
        new Dictionary<string, object?>();

    [Fact]
    public async Task GetAsync_returns_server_favourites()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var api = new RecordingApiClient { StoredFavourites = new[] { a, b } };
        var svc = new FavouritesService(api);

        var favourites = await svc.GetAsync();

        favourites.Should().Equal(a, b);
    }

    [Fact]
    public async Task AddAsync_puts_full_list_with_new_id_appended()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var d = Guid.NewGuid();
        var api = new RecordingApiClient { StoredFavourites = new[] { a, b } };
        var svc = new FavouritesService(api);

        var result = await svc.AddAsync(d);

        api.PutBodies.Should().ContainSingle().Which.Should().Equal(a, b, d);
        result.Favourites.Should().Equal(a, b, d);
        result.AppliedAsRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Unconfirmed_add_invalidates_the_base_before_the_next_toggle()
    {
        var original = Guid.NewGuid();
        var accepted = Guid.NewGuid();
        var next = Guid.NewGuid();
        var api = new RecordingApiClient { StoredFavourites = [original] };
        var first = true;
        api.UpdateHandler = request =>
        {
            api.StoredFavourites = request.FavoriteDeviceIds.ToList();
            if (first)
            {
                first = false;
                throw new WriteUnconfirmedException();
            }
            return Task.FromResult(new UserPreferencesResponse(request.FavoriteDeviceIds.ToList(), EmptyProps));
        };
        var service = new FavouritesService(api);
        await FluentActions.Awaiting(() => service.AddAsync(accepted)).Should().ThrowAsync<WriteUnconfirmedException>();

        await service.AddAsync(next);

        api.PutBodies.Last().Should().Equal(original, accepted, next);
    }

    [Fact]
    public async Task RemoveAsync_puts_full_list_without_removed_id()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var d = Guid.NewGuid();
        var api = new RecordingApiClient { StoredFavourites = new[] { a, b, d } };
        var svc = new FavouritesService(api);

        var result = await svc.RemoveAsync(b);

        api.PutBodies.Should().ContainSingle().Which.Should().Equal(a, d);
        result.Favourites.Should().Equal(a, d);
        result.AppliedAsRequested.Should().BeTrue();
    }

    [Fact]
    public async Task AddAsync_when_server_drops_id_adopts_server_list_and_reports_not_applied()
    {
        var a = Guid.NewGuid();
        var d = Guid.NewGuid();
        var api = new RecordingApiClient { StoredFavourites = new[] { a } };
        api.UpdateHandler = _ => Task.FromResult(new UserPreferencesResponse(new[] { a }, EmptyProps));
        var svc = new FavouritesService(api);

        var result = await svc.AddAsync(d);

        result.Favourites.Should().Equal(a);
        result.AppliedAsRequested.Should().BeFalse();
        (await svc.GetAsync()).Should().Equal(a);
    }

    [Fact]
    public async Task Concurrent_adds_serialize_so_second_write_includes_first()
    {
        var x = Guid.NewGuid();
        var y = Guid.NewGuid();
        var firstPutEntered = new TaskCompletionSource();
        var releaseFirstPut = new TaskCompletionSource();
        var api = new RecordingApiClient { StoredFavourites = Array.Empty<Guid>() };

        var putCount = 0;
        api.UpdateHandler = async req =>
        {
            var n = Interlocked.Increment(ref putCount);
            if (n == 1)
            {
                firstPutEntered.SetResult();
                await releaseFirstPut.Task;
            }

            return new UserPreferencesResponse(req.FavoriteDeviceIds.ToList(), EmptyProps);
        };

        var svc = new FavouritesService(api);

        var addX = svc.AddAsync(x);
        await firstPutEntered.Task;

        var addY = svc.AddAsync(y);
        addY.IsCompleted.Should().BeFalse();
        api.PutBodies.Should().HaveCount(1);

        releaseFirstPut.SetResult();

        var resultX = await addX;
        var resultY = await addY;

        api.PutBodies.Should().HaveCount(2);
        api.PutBodies[0].Should().Equal(x);
        api.PutBodies[1].Should().Equal(x, y);
        resultX.Favourites.Should().Equal(x);
        resultY.Favourites.Should().Equal(x, y);
        resultY.AppliedAsRequested.Should().BeTrue();
    }

    [Fact]
    public async Task GetAsync_serializes_with_mutations_so_it_cannot_clobber_the_rmw_base()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var putEntered = new TaskCompletionSource();
        var releasePut = new TaskCompletionSource();
        var api = new RecordingApiClient { StoredFavourites = new[] { a } };
        var putCount = 0;
        api.UpdateHandler = async req =>
        {
            if (Interlocked.Increment(ref putCount) == 1)
            {
                putEntered.SetResult();
                await releasePut.Task;
            }

            return new UserPreferencesResponse(req.FavoriteDeviceIds.ToList(), EmptyProps);
        };

        var svc = new FavouritesService(api);

        var set = svc.SetAsync(new[] { a, b });
        await putEntered.Task;

        var get = svc.GetAsync();
        get.IsCompleted.Should().BeFalse();

        releasePut.SetResult();
        await set;
        (await get).Should().Equal(a, b);

        var add = await svc.AddAsync(c);
        api.PutBodies.Last().Should().Equal(a, b, c);
        add.Favourites.Should().Equal(a, b, c);
    }

    [Fact]
    public async Task ClearCache_drops_base_so_next_mutation_reloads_from_server()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var api = new RecordingApiClient { StoredFavourites = new[] { a } };
        var svc = new FavouritesService(api);

        (await svc.GetAsync()).Should().Equal(a);

        api.StoredFavourites = new[] { b };
        svc.ClearCache();

        var result = await svc.AddAsync(c);

        api.PutBodies.Last().Should().Equal(b, c);
        result.Favourites.Should().Equal(b, c);
    }

    [Fact]
    public async Task ClearCache_does_not_block_while_a_write_holds_the_gate()
    {
        var a = Guid.NewGuid();
        var putEntered = new TaskCompletionSource();
        var releasePut = new TaskCompletionSource();
        var api = new RecordingApiClient { StoredFavourites = new[] { a } };
        api.UpdateHandler = async req =>
        {
            putEntered.SetResult();
            await releasePut.Task;
            return new UserPreferencesResponse(req.FavoriteDeviceIds.ToList(), EmptyProps);
        };
        var svc = new FavouritesService(api);

        var add = svc.AddAsync(Guid.NewGuid());
        await putEntered.Task;

        var clear = Task.Run(() => svc.ClearCache());
        var finished = await Task.WhenAny(clear, Task.Delay(TimeSpan.FromSeconds(5)));
        finished.Should().BeSameAs(clear, "ClearCache must not park the caller on an in-flight write's gate");
        await clear;

        releasePut.SetResult();
        await add;
    }

    [Fact]
    public async Task Without_ClearCache_stale_base_persists_across_a_simulated_user_switch()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var api = new RecordingApiClient { StoredFavourites = new[] { a } };
        var svc = new FavouritesService(api);

        (await svc.GetAsync()).Should().Equal(a);

        api.StoredFavourites = new[] { b };
        await svc.AddAsync(c);

        api.PutBodies.Last().Should().Equal(a, c);
    }

    [Fact]
    public async Task Writes_leave_custom_properties_null()
    {
        var api = new RecordingApiClient { StoredFavourites = Array.Empty<Guid>() };
        var svc = new FavouritesService(api);

        await svc.AddAsync(Guid.NewGuid());

        api.LastRequest.Should().NotBeNull();
        api.LastRequest!.CustomProperties.Should().BeNull();
    }

    [Fact]
    public async Task SetAsync_reports_not_applied_when_server_drops_a_requested_id_without_throwing()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var api = new RecordingApiClient { StoredFavourites = Array.Empty<Guid>() };
        api.UpdateHandler = _ => Task.FromResult(new UserPreferencesResponse(new[] { a }, EmptyProps));
        var svc = new FavouritesService(api);

        var result = await svc.SetAsync(new[] { a, b });

        result.Favourites.Should().Equal(a);
        result.AppliedAsRequested.Should().BeFalse();
    }

    [Fact]
    public async Task SetAsync_replaces_full_list()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var api = new RecordingApiClient { StoredFavourites = new[] { a } };
        var svc = new FavouritesService(api);

        var result = await svc.SetAsync(new[] { b, c });

        api.PutBodies.Should().ContainSingle().Which.Should().Equal(b, c);
        result.Favourites.Should().Equal(b, c);
        result.AppliedAsRequested.Should().BeTrue();
    }

    private sealed class RecordingApiClient : IReeveApiClient
    {
        private static readonly IReadOnlyDictionary<string, object?> EmptyProps =
            new Dictionary<string, object?>();

        public IReadOnlyCollection<Guid> StoredFavourites { get; set; } = Array.Empty<Guid>();
        public List<IReadOnlyList<Guid>> PutBodies { get; } = new();
        public UpdateUserPreferencesRequest? LastRequest { get; private set; }
        public Func<UpdateUserPreferencesRequest, Task<UserPreferencesResponse>>? UpdateHandler { get; set; }

        public Task<UserPreferencesResponse> GetMyPreferencesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new UserPreferencesResponse(StoredFavourites.ToList(), EmptyProps));

        public async Task<UserPreferencesResponse> UpdateMyPreferencesAsync(
            UpdateUserPreferencesRequest request, CancellationToken cancellationToken = default)
        {
            PutBodies.Add(request.FavoriteDeviceIds.ToList());
            LastRequest = request;

            var response = UpdateHandler is not null
                ? await UpdateHandler(request).ConfigureAwait(false)
                : new UserPreferencesResponse(request.FavoriteDeviceIds.ToList(), EmptyProps);

            StoredFavourites = response.FavoriteDeviceIds.ToList();
            return response;
        }

        public Task<IReadOnlyCollection<RoomResponse>> GetRoomsAsync(CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetDevicesAsync(CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<DeviceAreaLabelsResponse> GetDeviceAreaLabelsAsync(Guid deviceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<TypedDeviceDetailResponse> GetDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<DeviceHistoryResponse> GetDeviceHistoryAsync(Guid deviceId, string? metricName = null, CancellationToken cancellationToken = default, DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, int? limit = null)
            => throw new NotImplementedException();

        public Task<IReadOnlyCollection<SceneSummaryResponse>> GetScenesAsync(CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<MainMeterDevicesResponse> GetMainMeterDevicesAsync(CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<SceneActivationResult> ActivateSceneAsync(Guid sceneId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<HistoricalChartResponse> GetChartSeriesAsync(Guid deviceId, string metricName, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid deviceId, DeviceCommand command, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<DeviceMetadataResponse> UpdateDeviceMetadataAsync(Guid deviceId, UpdateDeviceMetadataRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<DeviceAssignmentResponse> UpdateDeviceAssignmentAsync(Guid deviceId, UpdateDeviceAssignmentRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<PagedResult<LogicalDeviceDto>> GetLogicalDevicesAsync(int pageIndex = 0, int pageSize = 20, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<LogicalDeviceDto> GetLogicalDeviceAsync(Guid logicalDeviceId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyCollection<AutomationSummaryResponse>> GetAutomationsAsync(CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task UpdateMyLocationAsync(UpdateUserLocationRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<UserLocationResponse> GetMyLatestLocationAsync(DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<UserLocationResponse> GetUserLatestLocationAsync(Guid userId, DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyCollection<UserLocationResponse>> GetLatestUserLocationsAsync(CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyCollection<UserLocationResponse>> GetMyLatestDeviceLocationsAsync(CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyCollection<AdminUserResponse>> GetUsersAsync(CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<AdminUserResponse> UpdateUserAsync(Guid userId, UpdateAdminUserRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyCollection<UserDeviceAccessResponse>> GetUserDeviceAccessAsync(Guid userId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<UserDeviceAccessResponse> UpdateUserDeviceAccessAsync(Guid userId, Guid deviceId, UpdateUserDeviceAccessRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyCollection<AuditEntryResponse>> GetAuditEntriesAsync(AuditLogFilter filter, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<HomeResponse> GetHomeAsync(CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<HomeResponse> UpdateHomeLocationAsync(UpdateHomeLocationRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<string?> GetServerVersionAsync(CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }
}
