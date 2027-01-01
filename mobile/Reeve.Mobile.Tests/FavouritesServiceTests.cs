using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class FavouritesServiceTests
{
    private static (FavouritesService Service, FakePreferencesServer Server) Create(params Guid[] stored)
    {
        var server = new FakePreferencesServer(stored);
        var client = new ReeveApiClient(new HttpClient(server), new FakeSessionManager());
        return (new FavouritesService(client, TestLists.NoSavedFavourites()), server);
    }

    [Fact]
    public async Task GetAsync_returns_server_favourites()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var (service, _) = Create(a, b);

        var favourites = await service.GetAsync();

        favourites.Should().Equal(a, b);
    }

    [Fact]
    public async Task AddAsync_from_a_stale_copy_keeps_a_favourite_added_elsewhere()
    {
        var a = Guid.NewGuid();
        var fromBrowser = Guid.NewGuid();
        var fromPhone = Guid.NewGuid();
        var (service, server) = Create(a);
        await service.GetAsync();
        server.Favourites.Add(fromBrowser);

        var result = await service.AddAsync(fromPhone);

        server.Favourites.Should().Equal(a, fromBrowser, fromPhone);
        result.Favourites.Should().Equal(a, fromBrowser, fromPhone);
        result.AppliedAsRequested.Should().BeTrue();
    }

    [Fact]
    public async Task RemoveAsync_from_a_stale_copy_keeps_a_favourite_added_elsewhere()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var fromBrowser = Guid.NewGuid();
        var (service, server) = Create(a, b);
        await service.GetAsync();
        server.Favourites.Add(fromBrowser);

        var result = await service.RemoveAsync(b);

        server.Favourites.Should().Equal(a, fromBrowser);
        result.Favourites.Should().Equal(a, fromBrowser);
        result.AppliedAsRequested.Should().BeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.MethodNotAllowed, false)]
    [InlineData(HttpStatusCode.MethodNotAllowed, true)]
    public async Task A_server_without_the_commands_refuses_the_change_as_too_old(HttpStatusCode status, bool remove)
    {
        var a = Guid.NewGuid();
        var (service, server) = Create(a);
        server.CommandStatus = status;
        var raises = 0;
        service.Changed += (_, _) => raises++;

        var change = () => remove ? service.RemoveAsync(a) : service.AddAsync(Guid.NewGuid());

        (await change.Should().ThrowAsync<ApiException>())
            .Which.Message.Should().Contain("too old").And.Contain("Update the server");
        raises.Should().Be(0);
        server.Favourites.Should().Equal(a);
        (await service.GetAsync()).Should().Equal(a);
    }

    [Fact]
    public async Task Another_server_failure_keeps_its_own_status_and_message()
    {
        var (service, server) = Create();
        server.CommandStatus = HttpStatusCode.InternalServerError;

        var change = () => service.AddAsync(Guid.NewGuid());

        var exception = (await change.Should().ThrowAsync<ApiException>()).Which;
        exception.StatusCode.Should().Be(500);
        exception.Message.Should().NotContain("too old");
    }

    [Fact]
    public async Task AddAsync_of_an_inaccessible_device_reports_that_the_change_did_not_stick()
    {
        var a = Guid.NewGuid();
        var hidden = Guid.NewGuid();
        var (service, server) = Create(a);
        server.Inaccessible.Add(hidden);

        var result = await service.AddAsync(hidden);

        result.Favourites.Should().Equal(a);
        result.AppliedAsRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_second_write_waits_for_the_first_to_be_answered()
    {
        var x = Guid.NewGuid();
        var y = Guid.NewGuid();
        var (service, server) = Create();
        server.HoldNextCommand();

        var addX = service.AddAsync(x);
        await server.CommandHeld;
        var addY = service.AddAsync(y);

        addY.IsCompleted.Should().BeFalse();
        server.CommandCount.Should().Be(1);

        server.ReleaseCommand();
        (await addX).Favourites.Should().Equal(x);
        (await addY).Favourites.Should().Equal(x, y);
    }

    [Fact]
    public async Task GetAsync_waits_for_a_write_in_flight()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var (service, server) = Create(a);
        server.HoldNextCommand();

        var add = service.AddAsync(b);
        await server.CommandHeld;
        var get = service.GetAsync();

        get.IsCompleted.Should().BeFalse();

        server.ReleaseCommand();
        await add;
        (await get).Should().Equal(a, b);
    }

    private sealed class FakePreferencesServer(IEnumerable<Guid> stored) : HttpMessageHandler
    {
        private const string CommandPrefix = "/api/users/me/preferences/favorites/";

        private readonly TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool holdNext;

        public List<Guid> Favourites { get; } = [.. stored];

        public HashSet<Guid> Inaccessible { get; } = [];

        public HttpStatusCode? CommandStatus { get; set; }

        public int CommandCount { get; private set; }

        public Task CommandHeld => held.Task;

        public void HoldNextCommand() => holdNext = true;

        public void ReleaseCommand() => release.SetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/api/users/me/preferences")
            {
                return Preferences();
            }

            if (!path.StartsWith(CommandPrefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
            }

            CommandCount++;
            if (holdNext)
            {
                holdNext = false;
                held.SetResult();
                await release.Task;
            }

            if (CommandStatus is { } status)
            {
                return new HttpResponseMessage(status);
            }

            Apply(request.Method, Guid.Parse(path[CommandPrefix.Length..]));
            return Preferences();
        }

        private void Apply(HttpMethod method, Guid deviceId)
        {
            if (method == HttpMethod.Delete)
            {
                Favourites.Remove(deviceId);
            }
            else if (method != HttpMethod.Put)
            {
                throw new InvalidOperationException($"Unexpected method: {method}");
            }
            else if (!Inaccessible.Contains(deviceId) && !Favourites.Contains(deviceId))
            {
                Favourites.Add(deviceId);
            }
        }

        private HttpResponseMessage Preferences() => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new UserPreferencesResponse([.. Favourites], new Dictionary<string, object?>())),
        };
    }
}
