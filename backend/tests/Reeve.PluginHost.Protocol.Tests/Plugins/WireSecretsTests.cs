using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed partial class WireSecretsTests
{
    private const string Secret = "hunter2-recognisable-secret-value";

    private static readonly Dictionary<Type, Func<object>> Holders = new()
    {
        [typeof(PoolEgressSettings)] = () => new PoolEgressSettings("127.0.0.1", 1080, "instance", Secret, 5000, 1048576),
        [typeof(ScopeGrant)] = () => new ScopeGrant(
            "reeve.demo", "/plugins/demo.dll", "ab12", "replica", [], true, [], 2, [],
            new PoolEgressSettings("127.0.0.1", 1080, "instance", Secret, 5000, 1048576), 10_000, null),
        [typeof(CreateInstanceRequest)] = () => new CreateInstanceRequest(
            Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(),
            new ScopeGrant("reeve.demo", "/plugins/demo.dll", "ab12", "replica", [], true, [], 2, [], new PoolEgressSettings("127.0.0.1", 1080, "instance", Secret, 5000, 1048576), 10_000, null)),
        [typeof(OpenScopeRequest)] = () => new OpenScopeRequest(
            Guid.NewGuid(), Guid.NewGuid(),
            new ScopeGrant("reeve.demo", "/plugins/demo.dll", "ab12", "replica", [], true, [], 2, [], new PoolEgressSettings("127.0.0.1", 1080, "instance", Secret, 5000, 1048576), 10_000, null)),
        [typeof(OAuthRefreshContext)] = () => new OAuthRefreshContext("https://t.example/token", "client", Secret),
        [typeof(OAuthRefreshContextAnswer)] = () => new OAuthRefreshContextAnswer(new OAuthRefreshContext("https://t.example/token", "client", Secret)),
        [typeof(OAuthClientTokenSet)] = () => new OAuthClientTokenSet(Secret, Secret + "-refresh", DateTimeOffset.UnixEpoch, "read"),
        [typeof(PushDeviceListResponse)] = () => new PushDeviceListResponse([new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "android", Token = Secret }]),
        [typeof(BlockExecuteRequest)] = () => new BlockExecuteRequest(
            "reeve.demo.block", new Dictionary<string, JsonElement> { ["Headers"] = JsonElement.Parse($"{{\"k\":\"{Secret}\"}}") }, "node", Guid.NewGuid(), Guid.NewGuid(), ["Out"], Guid.NewGuid(), new Dictionary<string, string> { ["Headers"] = "Map<String,String>" }, DateTimeOffset.UnixEpoch),
        [typeof(BlockExecuteResponse)] = () => new BlockExecuteResponse(new Dictionary<string, JsonElement> { ["Out"] = JsonElement.Parse($"\"{Secret}\"") }),
        [typeof(TriggerArmRequest)] = () => new TriggerArmRequest("reeve.demo.trigger", Guid.NewGuid(), new Dictionary<string, string> { ["Token"] = Secret }),
        [typeof(ScriptDeviceCommandRequest)] = () => new ScriptDeviceCommandRequest(Guid.NewGuid(), Guid.NewGuid(), JsonElement.Parse($"{{\"code\":\"{Secret}\"}}")),
        [typeof(ScriptRawPropertiesRequest)] = () => new ScriptRawPropertiesRequest(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, JsonElement> { ["pin"] = JsonElement.Parse($"\"{Secret}\"") }),
        [typeof(ScriptHistoryRequest)] = () => new ScriptHistoryRequest(Guid.NewGuid(), Guid.NewGuid(), JsonElement.Parse($"{{\"metricName\":\"{Secret}\"}}")),
        [typeof(ScriptHelperSetRequest)] = () => new ScriptHelperSetRequest(Guid.NewGuid(), Guid.NewGuid(), $"\"{Secret}\""),
        [typeof(ScriptNotifyRequest)] = () => new ScriptNotifyRequest(Guid.NewGuid(), Secret, Secret, "info", null),
        [typeof(ScriptTriggerRequest)] = () => new ScriptTriggerRequest(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, JsonElement> { ["Code"] = JsonElement.Parse($"\"{Secret}\"") }),
        [typeof(ScriptValueResponse)] = () => new ScriptValueResponse(JsonElement.Parse($"\"{Secret}\"")),
        [typeof(ScriptTriggerResponse)] = () => new ScriptTriggerResponse(new Dictionary<string, JsonElement> { ["Code"] = JsonElement.Parse($"\"{Secret}\"") }, null, null),
        [typeof(ScriptStartRefusal)] = () => new ScriptStartRefusal(Guid.NewGuid(), WorkflowStartRefusalReason.DoesNotCompile, Secret, new ScriptRefusedVersion(Guid.NewGuid(), Guid.NewGuid(), JsonElement.Parse($"[\"{Secret}\"]"))),
        [typeof(ScriptRefusedVersion)] = () => new ScriptRefusedVersion(Guid.NewGuid(), Guid.NewGuid(), JsonElement.Parse($"[\"{Secret}\"]")),
        [typeof(TriggerFireRequest)] = () => new TriggerFireRequest(Guid.NewGuid(), Secret, new Dictionary<string, JsonElement> { ["Zone"] = JsonElement.Parse($"\"{Secret}\"") }),
        [typeof(BlockSecretRevealResponse)] = () => new BlockSecretRevealResponse(new Dictionary<string, string> { ["Authorization"] = Secret }),
        [typeof(OAuthTokensResponse)] = () => new OAuthTokensResponse(new OAuthClientTokenSet(Secret, Secret + "-refresh", DateTimeOffset.UnixEpoch, "read")),
        [typeof(OAuth2Wire)] = () => FlowOAuth2(),
        [typeof(FlowStep)] = () => FlowStepOf(FlowOAuth2()),
        [typeof(FlowStepAnswer)] = () => new FlowStepAnswer(FlowStepOf(FlowOAuth2())),
        [typeof(FlowResultWire)] = () => new FlowResultWire(FlowResultKind.Finish, FlowStepOf(FlowOAuth2()), new Dictionary<string, JsonElement> { ["password"] = JsonSerializer.SerializeToElement(Secret) }, Secret, null, null),
        [typeof(OAuthWire)] = () => new OAuthWire(Secret, Secret + "-refresh", DateTimeOffset.UnixEpoch, "read"),
        [typeof(ConfigFlowContextWire)] = () => FlowConfigContext(),
        [typeof(RepairFlowContextWire)] = () => new RepairFlowContextWire("flow", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), FlowPrior()),
        [typeof(ActionContextWire)] = () => new ActionContextWire("flow", Guid.NewGuid(), FlowPrior()),
        [typeof(ConfigSubmitRequest)] = () => new ConfigSubmitRequest("step", FlowAnswers(), FlowConfigContext()),
        [typeof(RepairSubmitRequest)] = () => new RepairSubmitRequest("repair", "step", FlowAnswers(), new RepairFlowContextWire("flow", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), FlowPrior())),
        [typeof(ActionSubmitRequest)] = () => new ActionSubmitRequest(Guid.NewGuid(), "pair", "step", FlowAnswers(), new ActionContextWire("flow", Guid.NewGuid(), FlowPrior())),
        [typeof(StepScope)] = () => new StepScope(
            Guid.NewGuid(), "replica", "incarnation-1",
            new ScopeGrant("reeve.demo", "/plugins/demo.dll", "ab12", "replica", [], true, [], 2, [], new PoolEgressSettings("127.0.0.1", 1080, "instance", Secret, 5000, 1048576), 10_000, null)),
        [typeof(InstanceActionSubmitRequest)] = () => new InstanceActionSubmitRequest(
            Guid.NewGuid(),
            new ActionSubmitRequest(Guid.NewGuid(), "pair", "step", FlowAnswers(), new ActionContextWire("flow", Guid.NewGuid(), FlowPrior())),
            new StepScope(Guid.NewGuid(), null, null, new ScopeGrant("reeve.demo", "/plugins/demo.dll", "ab12", "replica", [], true, [], 2, [], new PoolEgressSettings("127.0.0.1", 1080, "instance", Secret, 5000, 1048576), 10_000, null))),
        [typeof(InstanceRepairSubmitRequest)] = () => new InstanceRepairSubmitRequest(
            Guid.NewGuid(),
            "reeve.demo",
            new RepairSubmitRequest("repair", "step", FlowAnswers(), new RepairFlowContextWire("flow", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), FlowPrior())),
            new StepScope(Guid.NewGuid(), null, null, new ScopeGrant("reeve.demo", "/plugins/demo.dll", "ab12", "replica", [], true, [], 2, [], new PoolEgressSettings("127.0.0.1", 1080, "instance", Secret, 5000, 1048576), 10_000, null))),
        [typeof(ThreadDatasetWire)] = () => new ThreadDatasetWire(Secret, "border-agent"),
        [typeof(OnboardingContextWire)] = () => new OnboardingContextWire(new ThreadDatasetWire(Secret, "border-agent")),
        [typeof(OnboardingResultWire)] = () => OnboardingResult(),
        [typeof(OnboardingCompleteRequest)] = () => new OnboardingCompleteRequest(Guid.NewGuid(), OnboardingResult(), new OnboardingContextWire(new ThreadDatasetWire(Secret, null))),
        [typeof(HttpRequestWire)] = () => new HttpRequestWire("POST", "/hook", Secret, new Dictionary<string, string> { ["x-token"] = Secret }, Secret),
        [typeof(HttpHandleRequest)] = () => new HttpHandleRequest(Guid.NewGuid(), new HttpRequestWire("POST", "/hook", Secret, new Dictionary<string, string> { ["x-token"] = Secret }, Secret)),
        [typeof(HttpResponseWire)] = () => new HttpResponseWire(200, new Dictionary<string, string> { ["x-token"] = Secret }, Secret),
        [typeof(MediaOriginWire)] = () => MediaOrigin(),
        [typeof(MediaOriginAnswer)] = () => new MediaOriginAnswer(MediaOrigin()),
        [typeof(PlaneIngestWire)] = () => PlaneIngest(),
        [typeof(PlaneIngestAnswer)] = () => new PlaneIngestAnswer(PlaneIngest()),
        [typeof(SignalWire)] = () => CameraSignal(),
        [typeof(WebRtcSendRequest)] = () => new WebRtcSendRequest(Guid.NewGuid(), Guid.NewGuid(), CameraSignal()),
        [typeof(CameraSignalRequest)] = () => new CameraSignalRequest(Guid.NewGuid(), Guid.NewGuid(), CameraSignal()),
        [typeof(AdapterMessageRequest)] = () => new AdapterMessageRequest(Guid.NewGuid(), JsonSerializer.SerializeToElement(new { token = Secret })),
        [typeof(AdapterDataFrameRequest)] = () => new AdapterDataFrameRequest(Guid.NewGuid(), "vendor.frame", $"{{\"password\":\"{Secret}\"}}"),
        [typeof(ObservationWire)] = () => Observation(),
        [typeof(ObserveRequest)] = () => new ObserveRequest(Guid.NewGuid(), Observation()),
        [typeof(CheckpointWire)] = () => new CheckpointWire($"{{\"token\":\"{Secret}\"}}", true),
        [typeof(CheckpointAnswer)] = () => new CheckpointAnswer(new CheckpointWire($"{{\"token\":\"{Secret}\"}}", true)),
        [typeof(CheckpointRestoreRequest)] = () => new CheckpointRestoreRequest(Guid.NewGuid(), new WorkloadInstanceRef(Guid.NewGuid(), "wl-1"), $"{{\"token\":\"{Secret}\"}}"),
        [typeof(DrainState)] = () => new DrainState(System.Text.Encoding.UTF8.GetBytes(Secret)),
        [typeof(DiagnosticsData)] = () => new DiagnosticsData(new Dictionary<string, JsonElement> { ["Token"] = JsonSerializer.SerializeToElement(Secret) }),
        [typeof(DrainRestoreRequest)] = () => new DrainRestoreRequest(Guid.NewGuid(), System.Text.Encoding.UTF8.GetBytes(Secret)),
    };

    private static ObservationWire Observation() =>
        new(new WorkloadInstanceRef(Guid.NewGuid(), "wl-1"), Guid.NewGuid(), 1, "vendor.frame", $"{{\"password\":\"{Secret}\"}}", "msg-7", DateTimeOffset.UnixEpoch);

    private static MediaOriginWire MediaOrigin() =>
        new($"http://user:{Secret}@192.0.2.9:1984/", "/snapshot.jpg", "/stream.mp4", new Dictionary<string, string> { ["x-token"] = Secret }, "/events/{eventId}/snapshot.jpg", "/events/{eventId}/clip.mp4");

    private static SignalWire CameraSignal() =>
        new(CameraSignalKindWire.Answer, $"v=0 {Secret}", $"candidate:{Secret}", Secret, 0, Secret, CameraEndReasonWire.IceFailed, "media-plane");

    private static PlaneIngestWire PlaneIngest() =>
        new(PlaneIngestKindWire.Pull, $"rtsp://user:{Secret}@192.0.2.9:554/live", Secret, Secret);

    private static OnboardingResultWire OnboardingResult() =>
        new(new NetworkLocationWire("192.0.2.10", 5540), Secret, new DeviceDescriptorWire(1, 2, 3));

    private static OAuth2Wire FlowOAuth2() =>
        new("https://login.example/authorize", "https://login.example/token", "client", Secret, ["read"], true, new Dictionary<string, string> { ["prompt"] = Secret });

    private static FlowStep FlowStepOf(OAuth2Wire oauth2) =>
        new("login", "Login", null, FlowStepMode.OAuth2, null, null, null, false, oauth2, null, null);

    private static Dictionary<string, JsonElement> FlowAnswers() =>
        new() { ["password"] = JsonSerializer.SerializeToElement(Secret), ["nested"] = JsonSerializer.SerializeToElement(new { value = Secret }) };

    private static Dictionary<string, IReadOnlyDictionary<string, JsonElement>> FlowPrior() =>
        new() { ["step"] = FlowAnswers() };

    private static ConfigFlowContextWire FlowConfigContext() =>
        new("flow", Guid.NewGuid(), FlowPrior(), new OAuthWire(Secret, Secret + "-refresh", DateTimeOffset.UnixEpoch, "read"), Guid.NewGuid());

    public static TheoryData<string> Names => new(Holders.Keys.Select(type => type.Name).OrderBy(name => name));

    [Theory]
    [MemberData(nameof(Names))]
    public void No_record_prints_its_secret(string name)
    {
        var record = Holders.Single(holder => holder.Key.Name == name).Value();

        var text = record.ToString()!;

        text.Should().NotBeNullOrEmpty();
        text.Should().NotContain(Secret);
    }

    [Fact]
    public void Every_wire_record_with_a_secret_looking_member_is_in_the_list()
    {
        var wire = typeof(PoolPluginJson).Assembly.GetTypes()
            .Where(type => type.Namespace == typeof(PoolPluginJson).Namespace && type.IsSealed && !type.IsAbstract && type.GetMethod("<Clone>$") is not null)
            .ToList();

        var unlisted = wire
            .Where(type => !Holders.ContainsKey(type) && MemberNamesReachedFrom(type).Any(member => SecretLikeName().IsMatch(member)))
            .Select(type => type.Name)
            .ToList();

        wire.Should().HaveCountGreaterThan(50);
        unlisted.Should().BeEmpty("a record whose member holds a secret must override PrintMembers and be listed with its secret above");
    }

    private static IEnumerable<string> MemberNamesReachedFrom(Type type)
    {
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            yield return property.Name;
            foreach (var inner in Unwrap(property.PropertyType).Where(candidate => candidate.Namespace?.StartsWith("Reeve.", StringComparison.Ordinal) == true))
            {
                foreach (var member in inner.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    yield return member.Name;
                }
            }
        }
    }

    private static IEnumerable<Type> Unwrap(Type type) =>
        type.IsGenericType ? type.GetGenericArguments().SelectMany(Unwrap) : [Nullable.GetUnderlyingType(type) ?? type];

    [GeneratedRegex("secret|password|token|credential|passcode|networkkey|privatekey", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretLikeName();
}
