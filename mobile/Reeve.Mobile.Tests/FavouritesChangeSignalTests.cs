using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class FavouritesChangeSignalTests
{
    private static readonly IReadOnlyDictionary<string, object?> EmptyProps = new Dictionary<string, object?>();

    private static (FavouritesService Service, FakeReeveApiClient Api) CreateService(params Guid[] stored)
    {
        var favourites = stored.ToList();
        var api = new FakeReeveApiClient
        {
            MyPreferencesHandler = _ => Task.FromResult(new UserPreferencesResponse(favourites.ToList(), EmptyProps)),
            UpdateMyPreferencesHandler = (request, _) =>
            {
                favourites = request.FavoriteDeviceIds.ToList();
                return Task.FromResult(new UserPreferencesResponse(favourites.ToList(), EmptyProps));
            },
        };

        return (new FavouritesService(api), api);
    }

    private static IFavouritesChangeSignal AsSignal(FavouritesService service) =>
        service.Should().BeAssignableTo<IFavouritesChangeSignal>(
                "the shortcut publisher consumes the change signal as a standalone seam")
            .Subject;

    [Fact]
    public async Task AddAsync_raises_Changed_once()
    {
        var existing = Guid.NewGuid();
        var added = Guid.NewGuid();
        var (service, _) = CreateService(existing);

        var raises = 0;
        AsSignal(service).Changed += (_, _) => raises++;

        await service.AddAsync(added);

        raises.Should().Be(1);
    }

    [Fact]
    public async Task RemoveAsync_raises_Changed_once()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var (service, _) = CreateService(a, b);

        var raises = 0;
        AsSignal(service).Changed += (_, _) => raises++;

        await service.RemoveAsync(b);

        raises.Should().Be(1);
    }

    [Fact]
    public async Task SetAsync_raises_Changed_once_per_write()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var (service, _) = CreateService(a);

        var raises = 0;
        AsSignal(service).Changed += (_, _) => raises++;

        await service.SetAsync(new[] { b, a });
        await service.SetAsync(new[] { a });

        raises.Should().Be(2);
    }

    [Fact]
    public async Task GetAsync_does_not_raise_Changed()
    {
        var (service, _) = CreateService(Guid.NewGuid());

        var raises = 0;
        AsSignal(service).Changed += (_, _) => raises++;

        await service.GetAsync();
        await service.GetAsync();

        raises.Should().Be(0);
    }

    [Fact]
    public async Task Changed_handler_can_read_favourites_without_deadlocking()
    {
        var existing = Guid.NewGuid();
        var added = Guid.NewGuid();
        var (service, _) = CreateService(existing);

        var readCompleted = false;
        IReadOnlyList<Guid> observed = Array.Empty<Guid>();
        AsSignal(service).Changed += (_, _) =>
        {
            var read = service.GetAsync();
            readCompleted = read.Wait(TimeSpan.FromSeconds(5));
            if (readCompleted)
            {
                observed = read.Result;
            }
        };

        await service.AddAsync(added);

        readCompleted.Should().BeTrue("the signal must be raised after the write gate is released");
        observed.Should().Equal(existing, added);
    }

    [Fact]
    public async Task Failed_write_does_not_raise_Changed()
    {
        var (service, api) = CreateService(Guid.NewGuid());
        api.UpdateMyPreferencesHandler = (_, _) => throw new HttpRequestException("offline");

        var raises = 0;
        AsSignal(service).Changed += (_, _) => raises++;

        await Assert.ThrowsAsync<HttpRequestException>(() => service.AddAsync(Guid.NewGuid()));

        raises.Should().Be(0);
    }

    [Fact]
    public async Task Server_filtered_write_still_raises_Changed()
    {
        var kept = Guid.NewGuid();
        var (service, api) = CreateService(kept);
        api.UpdateMyPreferencesHandler = (_, _) =>
            Task.FromResult(new UserPreferencesResponse(new[] { kept }, EmptyProps));

        var raises = 0;
        AsSignal(service).Changed += (_, _) => raises++;

        var result = await service.AddAsync(Guid.NewGuid());

        result.AppliedAsRequested.Should().BeFalse();
        raises.Should().Be(1);
    }

    [Fact]
    public void ClearCache_does_not_raise_Changed()
    {
        var (service, _) = CreateService(Guid.NewGuid());

        var raises = 0;
        AsSignal(service).Changed += (_, _) => raises++;

        service.ClearCache();

        raises.Should().Be(0);
    }

    [Fact]
    public async Task Throwing_subscriber_neither_fails_the_write_nor_silences_the_next_subscriber()
    {
        var existing = Guid.NewGuid();
        var added = Guid.NewGuid();
        var (service, _) = CreateService(existing);

        var signal = AsSignal(service);
        signal.Changed += (_, _) => throw new InvalidOperationException("widget surface blew up");
        var secondRan = false;
        signal.Changed += (_, _) => secondRan = true;

        var result = await service.AddAsync(added);

        result.Favourites.Should().Equal(existing, added);
        result.AppliedAsRequested.Should().BeTrue();
        secondRan.Should().BeTrue();
    }
}
