using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Reeve.Infrastructure.IntegrationTests.Frontend;

public sealed class FrontendProxyFixture : IAsyncLifetime
{
    private const string Image = "nginx:1.31.11-alpine-slim";
    private const int ProxyPort = 8080;
    private const string BackendAddress = "127.0.0.1:8081";

    private const string BackendEchoingTheScheme =
        "server {\n" +
        "    listen " + BackendAddress + ";\n" +
        "    location / {\n" +
        "        return 200 $http_x_forwarded_proto;\n" +
        "    }\n" +
        "}\n";

    private readonly IContainer container = new ContainerBuilder(Image)
        .WithResourceMapping(
            File.ReadAllBytes(Path.Combine(FindRepositoryRoot(), "frontend", "nginx.conf")),
            FilePath.Of("/etc/nginx/templates/default.conf.template"))
        .WithResourceMapping(Encoding.UTF8.GetBytes(BackendEchoingTheScheme), FilePath.Of("/etc/nginx/conf.d/backend.conf"))
        .WithEnvironment("NGINX_ENTRYPOINT_LOCAL_RESOLVERS", "1")
        .WithEnvironment("NGINX_ENVSUBST_FILTER", "^(NGINX_LOCAL_RESOLVERS|REEVE_BACKEND_UPSTREAM)$")
        .WithEnvironment("REEVE_BACKEND_UPSTREAM", BackendAddress)
        .WithPortBinding(ProxyPort, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request => request.ForPort(ProxyPort).ForPath("/healthz")))
        .Build();

    public Uri Address => new($"http://{container.Hostname}:{container.GetMappedPublicPort(ProxyPort)}/");

    public async ValueTask InitializeAsync() => await container.StartAsync();

    public async ValueTask DisposeAsync() => await container.DisposeAsync();

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Reeve.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException($"No Reeve.slnx above {AppContext.BaseDirectory}.");
    }
}
