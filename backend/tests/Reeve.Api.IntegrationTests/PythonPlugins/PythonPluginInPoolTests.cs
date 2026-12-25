using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Contracts;
using Reeve.Contracts.Applications;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Workloads.Testing;

namespace Reeve.Api.IntegrationTests.PythonPlugins;

[Collection("IntegrationTests")]
public sealed class PythonPluginInPoolTests(ReeveApiFactory factory) : IDisposable
{
    private const string PoolId = "python-garage";
    private const string Fault = "The lamp at 192.0.2.7 does not answer.";

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    [Fact]
    public async Task A_signed_python_plugin_lives_in_a_pool_process_from_its_refusal_to_its_uninstall()
    {
        var parts = PythonPluginParts.OrSkip();
        await parts.PrepareHostAsync();
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync($"python-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        await using var published = await PublishedFiles.StartAsync();
        var (archive, content) = parts.PythonArchive();
        published.PublishPython(archive, content);
        using var key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
        Publish(published, parts.Package("1.0.0", parts.Python), key);

        await using var backend = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Workflow:Engine:ReplicaId", $"python-{Guid.NewGuid():N}");
            builder.UseSetting("Repositories:AllowedHosts:3", published.Registry);
            builder.UseSetting("Repositories:PlainHttpRegistries:0", published.Registry);
        });
        backend.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = backend.CreateClient();
        var workload = await DeployPoolAsync(backend, client);
        var repository = await AddRepositoryAsync(client, published, key);

        await using (var withoutPython = await StartPoolAsync(client, workload))
        {
            await WaitForPoolAsync(client, static pool => pool.Connected);
            using var refused = await InstallAsync(client, repository);
            refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await refused.Content.ReadAsStringAsync()).Should().Contain("pool_python_unfit")
                .And.Contain($"The pool '{PoolId}' has no Python. Choose Python {parts.Python} or later in the settings of the pool");
            (await withoutPython.StopAsync()).Should().Be(0, withoutPython.ErrorText);
        }

        await SendAsync(client, HttpMethod.Put, $"/api/workloads/{workload}/parameters", new WorkloadParameterEditRequest
        {
            Parameters = new Dictionary<string, string?> { ["python"] = parts.Python.ToString(), ["pythonSource"] = published.PythonMirror },
        });
        await using var process = await StartPoolAsync(client, workload);
        await WaitForPoolAsync(client, static pool => pool.Connected);
        using (var installed = await InstallAsync(client, repository))
        {
            installed.StatusCode.Should().Be(HttpStatusCode.Created, await installed.Content.ReadAsStringAsync());
        }

        var lamp = await CreateInstanceAsync(client, []);
        var running = await WaitForInstanceAsync(client, lamp, static instance => instance.HealthMessage == "The lamp is ready.", process);
        running.SignatureStatus.Should().Be(PluginSignatureStatusDto.Verified);
        (await WaitForPoolAsync(client, static pool => pool.Types is { Count: 1 })).Python.Should().Be($"Python {parts.Python}");

        var device = await WaitForLampAsync(client, isOn: false);
        await SendAsync(client, HttpMethod.Post, $"/api/devices/{device}/canonical-commands/by-value",
            new { values = new Dictionary<string, bool> { ["light.isOn"] = true } });
        await WaitForLampAsync(client, isOn: true);

        var broken = await CreateInstanceAsync(client, new() { [PythonPluginParts.FaultField] = Fault });
        await WaitForInstanceAsync(client, broken, static instance => instance.HealthMessage?.Contains(Fault, StringComparison.Ordinal) == true, process);

        await SendAsync(client, HttpMethod.Post, $"/api/plugins/types/{NativePackage.TypeId}/auto-update", new SetAutoUpdateModeRequest("FollowLatestMinor"));
        var next = new Version(parts.Python.Major, parts.Python.Minor + 1);
        Publish(published, parts.Package("1.1.0", next), key);
        await SendAsync(client, HttpMethod.Post, $"/api/plugins/repositories/{repository}/sync");
        var held = await client.GetFromJsonAsync<AutoUpdateSubscriptionDto>($"/api/plugins/types/{NativePackage.TypeId}/auto-update");
        held!.PendingApprovalVersion.Should().Be("1.1.0");
        held.PendingApprovalAnomalies.Should().ContainSingle(anomaly => anomaly.Code == "pool_python_unfit")
            .Which.Candidate.Should().Contain($"The pool '{PoolId}' has Python {parts.Python}. Choose Python {next} or later");
        (await InstanceAsync(client, lamp)).InstalledVersion.Should().Be("1.0.0");

        await SendAsync(client, HttpMethod.Delete, $"/api/plugins/instances/{lamp}");
        await SendAsync(client, HttpMethod.Delete, $"/api/plugins/instances/{broken}");
        await SendAsync(client, HttpMethod.Delete, $"/api/plugins/types/{NativePackage.TypeId}");
        await WaitForPoolAsync(client, static pool => pool.Types is null or { Count: 0 });
        (await LampAsync(client)).Should().BeNull();
        process.HasExited.Should().BeFalse(process.ErrorText);
    }

    private static void Publish(PublishedFiles published, NativePackage package, MLDsa key) =>
        published.PublishPlugin(package.Version, package.Manifest(key), package.Layer());

    private static async Task<Guid> DeployPoolAsync(WebApplicationFactory<Program> backend, HttpClient client)
    {
        await SendAsync(client, HttpMethod.Put, "/api/integrations/workload-orchestrator/providers/manual",
            new { externalGatewayUrl = client.BaseAddress!.GetLeftPart(UriPartial.Authority) });
        await SendAsync(client, HttpMethod.Put, "/api/integrations/workload-orchestrator/selection", new { provider = "manual", mirrors = Array.Empty<object>() });
        var preview = await SendAsync(client, HttpMethod.Post, $"/api/applications/types/{PluginPoolApplication.TypeId}/preview", new ApplicationPreviewRequest());
        await SendAsync(client, HttpMethod.Post, "/api/plugins/pools", new PluginPoolDeployRequest
        {
            Id = PoolId,
            Name = "Garage",
            RequirementsFingerprint = preview.GetProperty("requirementsFingerprint").GetString(),
        });

        await using var scope = backend.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var application = await db.PluginPools.Where(pool => pool.Id == PoolId).Select(pool => pool.ApplicationId).SingleAsync();
        return await db.Workloads().WorkloadInstances.Where(instance => instance.GroupInstanceId == application).Select(instance => instance.Id).SingleAsync();
    }

    private static async Task<ConnectedPoolProcess> StartPoolAsync(HttpClient client, Guid workload)
    {
        var artifact = (await SendAsync(client, HttpMethod.Post, $"/api/workloads/{workload}/artifacts/reveal?format=env"))
            .Deserialize<WorkloadArtifactResponse>(JsonSerializerOptions.Web)!;
        string[] ofTheMachine =
        [
            ConnectedPoolProcess.SiloPortVariable, ConnectedPoolProcess.GatewayPortVariable, ConnectedPoolProcess.HealthPortVariable,
            ConnectedPoolProcess.AdvertisedAddressVariable, ConnectedPoolProcess.FilesDirectoryVariable,
        ];
        return ConnectedPoolProcess.Start(artifact.Workloads.Single().PrimaryContent.Split('\n')
            .Where(static line => line.StartsWith("REEVE_", StringComparison.Ordinal))
            .Select(static line => line.Split('=', 2))
            .Where(line => !ofTheMachine.Contains(line[0]))
            .ToDictionary(static line => line[0], static line => line[1]));
    }

    private static async Task<Guid> AddRepositoryAsync(HttpClient client, PublishedFiles published, MLDsa key)
    {
        var added = await SendAsync(client, HttpMethod.Post, "/api/plugins/repositories",
            new AddPluginRepositoryRequest(published.PluginRepository, "Acme", Provider: "Oci"));
        var id = added.GetProperty("id").GetGuid();
        await SendAsync(client, HttpMethod.Put, $"/api/plugins/repositories/{id}/signing-key",
            new SetPluginRepositorySigningKeyRequest(Convert.ToBase64String(key.ExportMLDsaPublicKey()), "acme"));
        await SendAsync(client, HttpMethod.Post, $"/api/plugins/repositories/{id}/sync");
        return id;
    }

    private static Task<HttpResponseMessage> InstallAsync(HttpClient client, Guid repository) =>
        client.PostAsJsonAsync($"/api/plugins/repositories/{repository}/install", new InstallPluginFromRepositoryRequest("1.0.0", "Python lamp", PoolId: PoolId));

    private static async Task<Guid> CreateInstanceAsync(HttpClient client, Dictionary<string, string> configuration) =>
        (await SendAsync(client, HttpMethod.Post, "/api/plugins/instances",
            new CreatePluginInstanceRequest(NativePackage.TypeId, $"Lamp {configuration.Count}", true, configuration))).GetProperty("id").GetGuid();

    private static async Task<PluginInstanceResponse> InstanceAsync(HttpClient client, Guid id) =>
        (await client.GetFromJsonAsync<PluginInstanceResponse>($"/api/plugins/instances/{id}"))!;

    private static async Task<PluginInstanceResponse> WaitForInstanceAsync(
        HttpClient client, Guid id, Func<PluginInstanceResponse, bool> reached, ConnectedPoolProcess process)
    {
        PluginInstanceResponse? instance = null;
        try
        {
            await Waits.UntilAsync(async () => reached(instance = await InstanceAsync(client, id)), $"instance {id} reached its state");
        }
        catch (TimeoutException)
        {
            Assert.Fail($"The instance stayed {instance?.HealthStatus}: {instance?.HealthMessage}\n{process.ErrorText}");
        }

        return instance!;
    }

    private static async Task<PluginPoolResponse> WaitForPoolAsync(HttpClient client, Func<PluginPoolResponse, bool> reached)
    {
        PluginPoolResponse? found = null;
        await Waits.UntilAsync(
            async () => (found = (await client.GetFromJsonAsync<PluginPoolResponse[]>("/api/plugins/pools"))!.Single(pool => pool.Id == PoolId)) is { } pool && reached(pool),
            "the pool reached its state");
        return found!;
    }

    private static async Task<TypedDeviceSummaryResponse?> LampAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<TypedDeviceSummaryResponse[]>("/api/devices"))!.SingleOrDefault(device => device.PluginTypeId == NativePackage.TypeId);

    private static async Task<Guid> WaitForLampAsync(HttpClient client, bool isOn)
    {
        TypedDeviceSummaryResponse? lamp = null;
        await Waits.UntilAsync(
            async () => (lamp = await LampAsync(client))?.CanonicalState?.GetValueOrDefault("light.isOn")?.Toggle == isOn,
            $"the lamp reports that its power is {isOn}");
        return lamp!.Id;
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, HttpMethod method, string address, object? body = null)
    {
        using var request = new HttpRequestMessage(method, address) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{method} {address} answered {(int)response.StatusCode} {text}");
        return text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text);
    }
}
