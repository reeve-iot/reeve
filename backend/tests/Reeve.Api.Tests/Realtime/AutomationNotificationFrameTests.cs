using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Application.Notifications;
using Reeve.Contracts.Automations;

namespace Reeve.Api.Tests.Realtime;

public class AutomationNotificationFrameTests
{
    private static readonly Guid Owner = Guid.Parse("6f4d2b10-0000-4000-8000-000000000003");
    private const string Detection = "1755940123.456789-abc123";

    private static (AutomationNotificationService Service, IClientProxy Proxy) Create()
    {
        var proxy = Substitute.For<IClientProxy>();
        var clients = Substitute.For<IHubClients>();
        clients.Group(Arg.Any<string>()).Returns(proxy);

        var hubContext = Substitute.For<IHubContext<DeviceUpdatesHub>>();
        hubContext.Clients.Returns(clients);

        return (new AutomationNotificationService(hubContext, Substitute.For<IUserNotificationStore>(), Substitute.For<IOutboxKick>(),
            NullLogger<AutomationNotificationService>.Instance), proxy);
    }

    private static AutomationNotificationEvent SentFrame(IClientProxy proxy)
    {
        var call = proxy.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IClientProxy.SendCoreAsync));
        var arguments = call.GetArguments();
        arguments[0].Should().Be("notification", "the web app subscribes to this name; the phone does not yet");
        return ((object?[])arguments[1]!).Single().Should().BeOfType<AutomationNotificationEvent>().Subject;
    }

    private static JsonElement OnTheWire(CameraNotificationMedia? media)
    {
        var frame = new AutomationNotificationEvent("Gate", "At the gate.", "warning", DateTimeOffset.UtcNow)
        {
            CameraMedia = media,
        };

        var bytes = new JsonHubProtocol().GetMessageBytes(new InvocationMessage("notification", [frame]));
        var json = Encoding.UTF8.GetString(bytes.ToArray()).TrimEnd((char)0x1e);
        return JsonElement.Parse(json).GetProperty("arguments")[0].Clone();
    }

    [Fact]
    public async Task Carries_the_detection_as_fields_the_client_can_act_on()
    {
        var (service, proxy) = Create();
        var media = new CameraNotificationMedia(Owner, Detection, CameraNotificationMediaKind.Clip);

        await service.SendNotificationAsync(Owner, "Gate", "Someone is at the gate.", "warning", media);

        SentFrame(proxy).Should().BeEquivalentTo(new
        {
            Title = "Gate",
            Message = "Someone is at the gate.",
            Level = "warning",
            CameraMedia = media,
        });
    }

    [Fact]
    public async Task A_notification_about_nothing_visual_carries_no_media()
    {
        var (service, proxy) = Create();

        await service.SendNotificationAsync(Owner, "Backup done", "Nightly backup finished.", null, null);

        var frame = SentFrame(proxy);
        frame.CameraMedia.Should().BeNull();
        frame.Level.Should().Be("info", "the backend resolves the default so no client has to guess one");
    }

    [Fact]
    public void The_frame_is_camel_cased_on_the_wire()
    {
        OnTheWire(new CameraNotificationMedia(Owner, Detection, CameraNotificationMediaKind.Snapshot))
            .EnumerateObject().Select(property => property.Name)
            .Should().BeEquivalentTo("title", "message", "level", "timestamp", "cameraMedia", "id");
    }

    [Theory]
    [InlineData(CameraNotificationMediaKind.Snapshot, "Snapshot")]
    [InlineData(CameraNotificationMediaKind.Clip, "Clip")]
    public void The_media_kind_travels_as_a_string_spelled_as_the_member(
        CameraNotificationMediaKind kind, string expected)
    {
        var media = OnTheWire(new CameraNotificationMedia(Owner, Detection, kind)).GetProperty("cameraMedia");

        media.EnumerateObject().Select(property => property.Name)
            .Should().BeEquivalentTo("deviceId", "eventId", "kind");
        media.GetProperty("kind").GetString()
            .Should().Be(expected, "a number here makes every client's kind comparison silently false");
    }
}
