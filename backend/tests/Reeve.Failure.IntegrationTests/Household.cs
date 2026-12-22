using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Failure.IntegrationTests;

internal sealed class Household : IDisposable
{
    private const string Administrator = "admin";
    private const string InitialPassword = "admin123!";
    private const string Password = "ReeveFailure-Household!1";
    private const string SwitchSourceId = "failure-switch";
    private const string SwitchCapability = "switch.channels[0].isOn";
    private const string OrchestratorRoute = "/api/integrations/workload-orchestrator";
    private const int SimulatorPort = 5606;

    private readonly CookieContainer cookies = new();
    private readonly HttpClient client;
    private Guid automationId;

    public Household()
    {
        client = new HttpClient(new SocketsHttpHandler { CookieContainer = cookies })
        {
            BaseAddress = ComposeStack.Balancer,
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    public HttpClient Client => client;

    public Guid SwitchId { get; private set; }

    public LiveConnection NewLiveConnection() => new(ComposeStack.Balancer, cookies);

    public static bool? IsSwitchedOn(JsonObject device) =>
        device["canonicalState"]?[SwitchCapability]?["toggle"]?.GetValue<bool>();

    public async Task SetUpAsync(Scenario setup)
    {
        await SignInAsync(setup);
        await SendAsync(setup, HttpMethod.Post, "/api/users/me/onboarding/skip", new { });
        await UseDockerForWorkloadsAsync(setup);
        await InstallVirtualDevicesAsync(setup);
        await PublishSimulatorAsync(setup);
        await AddSwitchAsync(setup);
        await AddMinuteAutomationAsync(setup);
    }

    public async Task SwitchAsync(bool isOn, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync(
            $"/api/devices/{SwitchId}/canonical-commands/by-value",
            new { values = new Dictionary<string, bool> { [SwitchCapability] = isOn } },
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"the command answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(cancellationToken)}");
        }
    }

    public Task<HttpResponseMessage> SaveRoomAsync(CancellationToken cancellationToken) =>
        client.PostAsJsonAsync("/api/rooms", new { name = $"Room {Guid.NewGuid():N}", sortOrder = 0 }, cancellationToken);

    public async Task<IReadOnlyList<DateTimeOffset>> AutomationRunsAsync(DateTimeOffset since, CancellationToken cancellationToken)
    {
        var page = await client.GetFromJsonAsync<JsonObject>($"/api/automations/{automationId}/executions", cancellationToken);
        return [.. page!["items"]!.AsArray()
            .Select(run => run!["startedAtUtc"]!.GetValue<DateTimeOffset>())
            .Where(started => started >= since)
            .Order()];
    }

    public void Dispose() => client.Dispose();

    private async Task SignInAsync(Scenario setup)
    {
        await SendAsync(setup, HttpMethod.Post, "/api/auth/login", new { userName = Administrator, password = InitialPassword });
        await SendAsync(setup, HttpMethod.Post, "/api/auth/change-bootstrap-password",
            new { currentPassword = InitialPassword, newPassword = Password });
        await SendAsync(setup, HttpMethod.Get, "/api/auth/me");
    }

    private async Task UseDockerForWorkloadsAsync(Scenario setup)
    {
        await SendAsync(setup, HttpMethod.Put, $"{OrchestratorRoute}/providers/docker", new
        {
            socketUri = "unix:///var/run/docker.sock",
            networkName = ComposeStack.Network,
            volumeNamePrefix = ComposeStack.Project,
            registryCredentials = Array.Empty<object>(),
            gatewayUrl = "ws://balancer:8080",
        });
        await SendAsync(setup, HttpMethod.Put, $"{OrchestratorRoute}/selection", new
        {
            provider = "docker",
            mirrors = new[]
            {
                new { matchRegistry = "ghcr.io", mirrorRegistry = ComposeStack.MirrorRegistry, provider = "docker" },
            },
        });
    }

    private async Task InstallVirtualDevicesAsync(Scenario setup)
    {
        var repository = await SendAsync(setup, HttpMethod.Post, "/api/plugins/repositories",
            new { slug = ComposeStack.PluginReference, displayName = "Virtual Devices", provider = "Oci" });
        var route = $"/api/plugins/repositories/{repository!["id"]}";
        await SendAsync(setup, HttpMethod.Post, $"{route}/sync");
        var releases = await SendAsync(setup, HttpMethod.Get, $"{route}/releases");
        await SendAsync(setup, HttpMethod.Post, $"{route}/install", new
        {
            version = releases!.AsArray()[0]!["version"]!.GetValue<string>(),
            displayName = "Virtual Devices",
            isEnabled = true,
            grantedPermissions = new[] { "workloads.deploy", "workloads.command" },
            workloadConsentAcknowledged = true,
            acknowledgedAnomalies = new[] { "unsigned_install" },
        });
        await SendAsync(setup, HttpMethod.Post, "/api/plugins/instances", new
        {
            pluginTypeId = "virtual-devices",
            displayName = "Virtual Devices",
            isEnabled = true,
            config = new { },
        });
    }

    private async Task PublishSimulatorAsync(Scenario setup)
    {
        var simulator = await setup.WaitFor("setup: the simulator is deployed", TimeSpan.FromMinutes(2), async cancellationToken =>
        {
            var workloads = await client.GetFromJsonAsync<JsonObject>("/api/workloads", cancellationToken);
            return workloads!["instances"]!.AsArray().FirstOrDefault(row => row!["workloadId"]!.GetValue<string>() == "simulator");
        });
        await SendAsync(setup, HttpMethod.Put, $"/api/workloads/{simulator["id"]}/parameters",
            new { parameters = new Dictionary<string, string> { ["port.http.hostPort"] = $"{SimulatorPort}" } });
    }

    private async Task AddSwitchAsync(Scenario setup)
    {
        await setup.WaitFor("setup: the simulator has a switch", TimeSpan.FromMinutes(2), async cancellationToken =>
        {
            using var added = await client.PostAsJsonAsync($"http://127.0.0.1:{SimulatorPort}/api/devices", new
            {
                sourceId = SwitchSourceId,
                friendlyName = "Hallway switch",
                deviceType = "Switch",
                online = true,
                state = new { state = "OFF" },
            }, cancellationToken);
            return added.IsSuccessStatusCode;
        });
        var device = await setup.WaitFor("setup: Reeve knows the switch", TimeSpan.FromMinutes(2), async cancellationToken =>
        {
            var devices = await client.GetFromJsonAsync<JsonArray>("/api/devices", cancellationToken);
            return devices!.FirstOrDefault(row => row!["sourceId"]!.GetValue<string>() == SwitchSourceId);
        });
        SwitchId = device["id"]!.GetValue<Guid>();
    }

    private async Task AddMinuteAutomationAsync(Scenario setup)
    {
        var saved = await SendAsync(setup, HttpMethod.Post, "/api/workflows", new
        {
            name = "Every minute",
            description = "One step",
            definitionJson = JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
                    new { id = "add", blockTypeId = "Math", position = new { x = 100, y = 0 }, configuration = new { A = 1, B = 2, Op = "Add" } },
                },
                edges = new[] { new { id = "edge", sourceNodeId = "start", targetNodeId = "add", mappings = new { } } },
            }),
        });
        var automation = await SendAsync(setup, HttpMethod.Post, "/api/automations", new
        {
            name = "Every minute",
            workflowId = saved!["workflow"]!["id"]!.GetValue<Guid>(),
            triggers = new[]
            {
                new { triggerTypeId = "Cron", configurationJson = JsonSerializer.Serialize(new { cronExpression = "* * * * *" }) },
            },
        });
        automationId = automation!["id"]!.GetValue<Guid>();
    }

    private async Task<JsonNode?> SendAsync(Scenario setup, HttpMethod method, string path, object? body = null)
    {
        var answer = await setup.WaitFor($"setup: {method} {path}", TimeSpan.FromMinutes(1), async cancellationToken =>
        {
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
            using var response = await client.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            return response switch
            {
                { IsSuccessStatusCode: true } => text,
                { StatusCode: HttpStatusCode.ServiceUnavailable } => throw new HttpRequestException(text),
                _ => throw new InvalidOperationException($"{method} {path} answered {(int)response.StatusCode}: {text}"),
            };
        });
        return answer.Length == 0 ? null : JsonNode.Parse(answer);
    }
}
