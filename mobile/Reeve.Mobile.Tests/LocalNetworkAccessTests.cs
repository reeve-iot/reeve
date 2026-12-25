using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;
using Xunit;

namespace Reeve.Mobile.Tests;

public sealed class LocalNetworkAccessTests
{
    private sealed class FakePermission(bool granted, bool grantOnRequest = true) : ILocalNetworkPermission
    {
        public int Requests { get; private set; }

        private bool granted = granted;

        public Task<bool> IsGrantedAsync() => Task.FromResult(granted);

        public Task<bool> RequestAsync()
        {
            Requests++;
            granted = grantOnRequest;
            return Task.FromResult(granted);
        }
    }

    private sealed class FakeResolver(params string[] addresses) : IHostAddressResolver
    {
        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken)
            => addresses.Length == 0
                ? throw new SocketException((int)SocketError.HostNotFound)
                : Task.FromResult<IReadOnlyList<IPAddress>>(addresses.Select(IPAddress.Parse).ToArray());
    }

    [Theory]
    [InlineData("https://192.168.1.20:8443")]
    [InlineData("https://10.1.2.3")]
    [InlineData("https://172.31.0.4")]
    [InlineData("https://169.254.10.1")]
    [InlineData("https://100.64.0.7")]
    [InlineData("https://[fe80::1]")]
    [InlineData("https://[fd12:3456::1]")]
    public async Task Asks_for_an_address_on_the_home_network(string address)
    {
        var permission = new FakePermission(granted: false);

        var allowed = await new LocalNetworkAccess(permission, new FakeResolver()).EnsureAsync(address, CancellationToken.None);

        allowed.Should().BeTrue();
        permission.Requests.Should().Be(1);
    }

    [Fact]
    public async Task Asks_for_a_name_that_points_into_the_home_network()
    {
        var permission = new FakePermission(granted: false);

        await new LocalNetworkAccess(permission, new FakeResolver("203.0.113.5", "192.168.1.20"))
            .EnsureAsync("https://home.example.com", CancellationToken.None);

        permission.Requests.Should().Be(1);
    }

    [Fact]
    public async Task Asks_for_a_dot_local_name_that_cannot_be_resolved_without_the_permission()
    {
        var permission = new FakePermission(granted: false);

        await new LocalNetworkAccess(permission, new FakeResolver()).EnsureAsync("https://reeve.local", CancellationToken.None);

        permission.Requests.Should().Be(1);
    }

    [Theory]
    [InlineData("https://203.0.113.5")]
    [InlineData("https://172.32.0.1")]
    [InlineData("https://[2001:db8::1]")]
    [InlineData("not an address")]
    public async Task Does_not_ask_for_a_server_on_the_internet(string address)
    {
        var permission = new FakePermission(granted: false);

        var allowed = await new LocalNetworkAccess(permission, new FakeResolver()).EnsureAsync(address, CancellationToken.None);

        allowed.Should().BeTrue();
        permission.Requests.Should().Be(0);
    }

    [Fact]
    public async Task Does_not_ask_again_once_granted()
    {
        var permission = new FakePermission(granted: true);

        await new LocalNetworkAccess(permission, new FakeResolver()).EnsureAsync("https://192.168.1.20", CancellationToken.None);

        permission.Requests.Should().Be(0);
    }

    private static LoginViewModel BuildLogin(FakeAuthApiClient authApi, FakePermission permission) =>
        new(
            LoginStepFlowTests.BuildSessionService(authApi), new FakeNavigator(), new FakeBootstrapPasswordFlowState(),
            new TwoFactorChallengeState(), new ChallengeBinding(), new LocalNetworkAccess(permission, new FakeResolver()));

    [Fact]
    public async Task Sign_in_asks_before_it_contacts_a_server_at_home()
    {
        var permission = new FakePermission(granted: false);
        var requestsAtFirstCall = -1;
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) =>
            {
                requestsAtFirstCall = permission.Requests;
                return Task.FromResult(new LoginOptionsResponse(true, []));
            },
        };
        var sut = BuildLogin(authApi, permission);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = "https://192.168.1.20";

        await sut.ContinueCommand.ExecuteAsync(null);

        requestsAtFirstCall.Should().Be(1);
        sut.Step.Should().Be(LoginStep.Credentials);
    }

    [Fact]
    public async Task Sign_in_names_the_missing_permission_when_the_server_does_not_answer()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => throw new TaskCanceledException("timeout", new TimeoutException()),
        };
        var sut = BuildLogin(authApi, new FakePermission(granted: false, grantOnRequest: false));
        await sut.InitializeAsync();
        sut.ServerBaseUrl = "https://192.168.1.20";

        await sut.ContinueCommand.ExecuteAsync(null);

        sut.ErrorMessage.Should().Contain(LoginViewModel.LocalNetworkBlockedMessage);
    }

    [Fact]
    public async Task Sign_in_does_not_mention_the_permission_when_it_is_granted()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => throw new TaskCanceledException("timeout", new TimeoutException()),
        };
        var sut = BuildLogin(authApi, new FakePermission(granted: true));
        await sut.InitializeAsync();
        sut.ServerBaseUrl = "https://192.168.1.20";

        await sut.ContinueCommand.ExecuteAsync(null);

        sut.ErrorMessage.Should().Be(LoginViewModel.LoginOptionsTimedOutMessage);
    }
}
