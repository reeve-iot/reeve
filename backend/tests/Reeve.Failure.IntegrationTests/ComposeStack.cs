namespace Reeve.Failure.IntegrationTests;

internal sealed class ComposeStack
{
    public const string Project = "reeve-failure";
    public const string Network = Project + "_default";
    public const string Pool = "default-pool";
    public const string Database = "timescaledb";
    public const string MirrorRegistry = "127.0.0.1:5605";
    public const string PluginReference = "host.docker.internal:5605/reeve-iot/reeve-plugin-virtual-devices";
    public static readonly Uri Balancer = new("http://127.0.0.1:5604");

    private const string MirrorContainer = Project + "-mirror";

    public static readonly IReadOnlyDictionary<string, Uri> Backends = new Dictionary<string, Uri>
    {
        ["backend"] = new("http://127.0.0.1:5601"),
        ["backend2"] = new("http://127.0.0.1:5602"),
        ["backend3"] = new("http://127.0.0.1:5603"),
    };

    private readonly string checkout = FindCheckout();
    private readonly Dictionary<string, string> environment = [];

    public async Task StartAsync()
    {
        foreach (var (name, value) in new Dictionary<string, string>
        {
            ["COMPOSE_PROJECT_NAME"] = Project,
            ["COMPOSE_FILE"] = $"{checkout}/deploy/docker-compose.e2e.yml:{checkout}/deploy/docker-compose.failure.yml",
            ["E2E_STACK_PREFIX"] = Project,
            ["DOCKER_GID"] = await Shell.RunAsync("stat", ["-c", "%g", "/var/run/docker.sock"]),
            ["MIRROR_CONTAINER"] = MirrorContainer,
            ["MIRROR_PORT"] = "5605",
            ["BACKEND_PORT"] = "5601",
            ["BACKEND2_PORT"] = "5602",
            ["BACKEND3_PORT"] = "5603",
            ["BALANCER_PORT"] = "5604",
            ["POSTGRES_PORT"] = "",
            ["MQTT_PORT"] = "",
            ["MAILHOG_UI_PORT"] = "",
            ["MAILHOG_SMTP_PORT"] = "",
            ["JAEGER_UI_PORT"] = "",
            ["JAEGER_OTLP_PORT"] = "",
        })
        {
            environment[name] = value;
        }

        await RemoveAsync();
        var reuseImages = Environment.GetEnvironmentVariable("FAILURE_NO_BUILD") == "1";
        await Shell.RunAsync($"{checkout}/deploy/e2e/up.sh", reuseImages ? ["--no-build"] : [], environment);
    }

    public async Task RemoveAsync()
    {
        var containers = Lines(await DockerAsync("ps", "-aq", "--filter", $"network={Network}"));
        if (containers.Length > 0)
        {
            var volumes = Words(await DockerAsync(["inspect", "-f", "{{range .Mounts}}{{.Name}} {{end}}", .. containers]));
            await DockerAsync(["rm", "-f", "-v", .. containers]);
            await DockerAsync(["volume", "rm", "-f", .. volumes]);
        }

        await ComposeAsync("down", "-v", "--remove-orphans");
        await DockerAsync("rm", "-f", "-v", MirrorContainer);
    }

    public Task CompleteAsync() => ComposeAsync("up", "-d", "--no-build", "--no-recreate");

    public static Task KillAsync(string service) => DockerAsync("kill", Container(service));

    public static Task StartAsync(string service) => DockerAsync("start", Container(service));

    public Task StopAsync(params string[] services) => ComposeAsync(["stop", .. services]);

    public Task DeleteAsync(string service) => ComposeAsync("rm", "-f", service);

    public Task RecreateAsync(string service) =>
        ComposeAsync("up", "-d", "--no-build", "--no-deps", "--force-recreate", service);

    public static Task PauseAsync(string service) => DockerAsync("pause", Container(service));

    public static async Task ResumeAsync(string service)
    {
        await DockerAsync("unpause", Container(service));

        // `docker compose up` gives up at once on a dependency that is still marked unhealthy from the pause.
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        while (await DockerAsync("inspect", "-f", "{{.State.Health.Status}}", Container(service)) != "healthy")
            await Task.Delay(TimeSpan.FromSeconds(1), limit.Token);
    }

    public static Task CutNetworkAsync(string service) => DockerAsync("network", "disconnect", "-f", Network, Container(service));

    public static Task RestoreNetworkAsync(string service) =>
        DockerAsync("network", "connect", "--alias", service, Network, Container(service));

    public static Task CutFromDatabaseAsync(string service) => RouteToDatabaseAsync(service, "add");

    public static Task ReconnectToDatabaseAsync(string service) => RouteToDatabaseAsync(service, "del");

    private static async Task RouteToDatabaseAsync(string service, string change)
    {
        var image = await DockerAsync("inspect", "-f", "{{.Config.Image}}", Container(Database));
        await DockerAsync(
            "run", "--rm", "--network", $"container:{Container(service)}", "--cap-add", "NET_ADMIN", "--entrypoint", "ip", image,
            "route", change, "blackhole", $"{await AddressAsync(Database)}/32");
    }

    public static Task<string> AddressAsync(string service) =>
        DockerAsync("inspect", "-f", "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}", Container(service));

    public static Task<string> StartTimeAsync(string service) =>
        DockerAsync("inspect", "-f", "{{.State.StartedAt}}", Container(service));

    public static async Task<IAsyncDisposable> OccupyFreedAddressesAsync()
    {
        var placeholders = Backends.Keys.Select(backend => Container($"placeholder-{backend}")).ToArray();
        var occupied = new RemovedAtTheEnd(placeholders);
        foreach (var placeholder in placeholders)
            await DockerAsync("run", "-d", "--name", placeholder, "--network", Network, "nginx:alpine");
        return occupied;
    }

    public static async Task<IReadOnlyDictionary<string, string>> StartTimesAsync()
    {
        var containers = Lines(await DockerAsync("ps", "-q", "--filter", $"network={Network}"));
        return Lines(await DockerAsync(["inspect", "-f", "{{.Name}} {{.State.StartedAt}}", .. containers]))
            .Select(line => line.Split(' '))
            .ToDictionary(parts => parts[0], parts => parts[1]);
    }

    public static async Task WriteLogsAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (var name in await ContainersAsync($"network={Network}", $"label=com.docker.compose.project={Project}"))
        {
            await Shell.RunAsync("sh", ["-c", "docker logs --timestamps \"$1\" > \"$2\" 2>&1", "sh", name, $"{directory}/{name}.log"]);
        }
    }

    private static async Task<IEnumerable<string>> ContainersAsync(params string[] filters)
    {
        var names = new HashSet<string>();
        foreach (var filter in filters)
            names.UnionWith(Lines(await DockerAsync("ps", "-a", "--format", "{{.Names}}", "--filter", filter)));
        return names;
    }

    private static string Container(string service) => $"{Project}-{service}";

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static Task<string> DockerAsync(params string[] arguments) => Shell.RunAsync("docker", arguments);

    private Task ComposeAsync(params string[] arguments) => Shell.RunAsync("docker", ["compose", .. arguments], environment);

    private sealed class RemovedAtTheEnd(string[] containers) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await DockerAsync(["rm", "-f", "-v", .. containers]);
    }

    private static string FindCheckout()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "Reeve.slnx")))
            directory = directory.Parent ?? throw new InvalidOperationException("The failure suite runs from a checkout of the repository.");
        return directory.FullName;
    }
}
