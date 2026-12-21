using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.DependencyInjection;

namespace Reeve.Api.E2E.Tests;

public sealed class E2ESurfaceHostClockTests
{
    [Fact]
    public async Task The_hosts_time_provider_follows_the_test_clock()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1",
        }).Build();
        var environment = new E2EEnvironment();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddInfrastructure(configuration, environment);
        E2ESurface.AddWhenDeclared(services, environment, AppContext.BaseDirectory);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var instant = new DateTimeOffset(2031, 3, 4, 5, 6, 7, TimeSpan.Zero);

        var time = provider.GetRequiredService<TimeProvider>();
        scope.ServiceProvider.GetRequiredService<E2ETestClock>().SetNow(instant);

        time.GetUtcNow().Should().Be(instant);
        provider.GetRequiredService<ISystemClock>().UtcNow.Should().Be(instant);
    }

    private sealed class E2EEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public string EnvironmentName { get; set; } = E2ESurface.EnvironmentName;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
    }
}
