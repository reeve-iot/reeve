using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.DependencyInjection;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowExpressionNamespaceTests
{
    [Fact]
    public void The_real_infrastructure_composition_registers_trigger_for_compilation()
    {
        using var provider = InfrastructureServices().BuildServiceProvider();

        var registration = Assert.Single(provider.GetRequiredService<CompilationOptions>().NamespaceRegistrations);

        Assert.Equal("trigger", registration.Namespace);
        Assert.Equal(1, registration.KeySegments);
        Assert.Equal(1, registration.AnswerVersion);
        Assert.Equal(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "String?"), registration.StaticCheck.CheckWithKeyType(["id"]));
        Assert.Equal(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "DateTime?"), registration.StaticCheck.CheckWithKeyType(["firedAt"]));
        Assert.Equal(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Json?"), registration.StaticCheck.CheckWithKeyType(["payloadField"]));
    }

    private static ServiceCollection InfrastructureServices()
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
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        return services;
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public string EnvironmentName { get; set; } = Environments.Production;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
    }
}
