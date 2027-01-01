using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Contracts;

namespace Reeve.Api.Tests.Hubs;

internal sealed class DeviceHubRig
{
    public const string Connection = "conn-1";

    public DeviceHubRig(Guid? userId, IEnumerable<Claim> claims, params string[] permissions)
    {
        var hubContext = Substitute.For<IHubContext<DeviceUpdatesHub>>();
        hubContext.Groups.Returns(Groups);
        Hub = new DeviceUpdatesHub(Registry, hubContext);
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns(Connection);
        context.UserIdentifier.Returns(userId?.ToString());
        List<Claim> all = [.. claims, .. permissions.Select(code => new Claim(AuthenticationConstants.PermissionsClaim, code))];
        context.User.Returns(new ClaimsPrincipal(new ClaimsIdentity(all, "test")));
        Hub.Context = context;
        Hub.Groups = Groups;
        Groups.When(groups => groups.AddToGroupAsync(Connection, Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => Held.Add(call.ArgAt<string>(1)));
        Groups.When(groups => groups.RemoveFromGroupAsync(Connection, Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => Held.Remove(call.ArgAt<string>(1)));
    }

    public DeviceUpdatesHub Hub { get; }

    public DeviceConnectionRegistry Registry { get; } = new(NullLogger<DeviceConnectionRegistry>.Instance);

    public IGroupManager Groups { get; } = Substitute.For<IGroupManager>();

    public HashSet<string> Held { get; } = [];
}
