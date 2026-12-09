using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Secrets;
using Reeve.Tests.Shared;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Configuration;

public sealed class ConfigurationBindingTests
{
    private const string Password = "initial-password-from-the-source";

    private static readonly Dictionary<string, string?> Baseline = new()
    {
        ["BootstrapAdmin:InitialPassword"] = "baseline-password-just-long-enough",
        ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
        ["REPLICA_ID"] = "test-replica",
        ["Authentication:Jwt:SigningKey"] = new string('j', 64),
        ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
        ["Redis:ConnectionString"] = "127.0.0.1:1,connectTimeout=100",
    };

    private sealed record Case(IReadOnlyDictionary<string, string> Settings, Func<IServiceProvider, object?> Read, object? Expected);

    private static Case Setting<T>(string key, string value, Func<T, object?> read, object? expected)
        where T : class =>
        new(new Dictionary<string, string> { [key] = value }, sp => read(sp.GetRequiredService<IOptions<T>>().Value), expected);

    private static readonly Case[] Cases =
    [
        Setting<CoordinationOptions>("Coordination:Clustered", "false", o => o.Clustered, false),
        Setting<RedisOptions>("Redis:SessionLifetimeDays", "7", o => o.SessionLifetimeDays, 7),
        Setting<RedisOptions>("Redis:ConnectionString", "127.0.0.1:2,connectTimeout=100", o => o.ConnectionString, "127.0.0.1:2,connectTimeout=100"),
        Setting<RateLimitingStorageOptions>("RateLimiting:KeyPrefix", "rl-test", o => o.KeyPrefix, "rl-test"),
        Setting<TriggerRunOptions>("Automations:TriggerRuns:MaxConcurrent", "7", o => o.MaxConcurrent, 7),
        Setting<PostgresOptions>("Database:CommandTimeoutSeconds", "45", o => o.CommandTimeoutSeconds, 45),
        Setting<JwtOptions>("Authentication:Jwt:Issuer", "issuer-test", o => o.Issuer, "issuer-test"),
        Setting<BootstrapAdminOptions>("BootstrapAdmin:InitialPassword", Password, o => o.InitialPassword, Password),
        Setting<BootstrapAdminOptions>("BootstrapAdmin:UserName", "root-test", o => o.UserName, "root-test"),
        Setting<DemoModeOptions>("Bootstrap:DemoMode:Enabled", "true", o => o.Enabled, true),
        Setting<MatterBridgeWorkloadTokenOptions>("MatterBridge:WorkloadToken", "token-test", o => o.WorkloadToken, "token-test"),
        Setting<AuditOptions>("Audit:RetentionDays", "30", o => o.RetentionDays, 30),
        Setting<EgressLogOptions>("EgressLog:RetentionDays", "30", o => o.RetentionDays, 30),
        Setting<AnalyticsOptions>("Analytics:RawRetentionDays", "30", o => o.RawRetentionDays, 30),
        Setting<TelemetryIngestOptions>("TelemetryIngest:SourceTimeWindow", "00:03:00", o => o.SourceTimeWindow, TimeSpan.FromMinutes(3)),
        Setting<DeviceIngestOptions>("DeviceIngest:BatchWindow", "00:00:00.100", o => o.BatchWindow, TimeSpan.FromMilliseconds(100)),
        Setting<LoginLockoutOptions>("Auth:Lockout:MaxAttempts", "9", o => o.MaxAttempts, 9),
        Setting<ClientFeaturesOptions>("Features:MatterBridge", "true", o => o.MatterBridge, true),
        Setting<DatabaseStartupOptions>("Database:Startup:RunMigrationsOnStartup", "false", o => o.RunMigrationsOnStartup, false),
        Setting<BootstrapOptions>("Bootstrap:MaxStartupSeconds", "90", o => o.MaxStartupSeconds, 90),
        Setting<OidcOptions>("Authentication:Oidc:CallbackBaseUrl", "https://reeve.example.test", o => o.CallbackBaseUrl, "https://reeve.example.test"),
        Setting<WorkflowOptions>("Workflow:MaxPayloadValueBytes", "1234", o => o.MaxPayloadValueBytes, 1234),
        Setting<WorkflowOptions>("Workflow:Retention:MaxVersionsPerWorkflow", "7", o => o.Retention.MaxVersionsPerWorkflow, 7),
        Setting<WorkflowOptions>("Workflow:ExecutionHistory:RetentionDays", "30", o => o.ExecutionHistory.RetentionDays, 30),
        Setting<WorkflowOptions>("Workflow:ExecutionHistory:MaxSweepSeconds", "120", o => o.ExecutionHistory.MaxSweepSeconds, 120),
        Setting<WorkflowOptions>("Workflow:Engine:ResumeIntervalSeconds", "45", o => o.Engine.ResumeIntervalSeconds, 45),
        Setting<WorkflowOptions>("Workflow:Engine:ContainerTimeoutSeconds", "600", o => o.Engine.ContainerTimeoutSeconds, 600),
        Setting<AutomationFreshnessOptions>("Automations:Freshness:StaleTtlSeconds", "77", o => o.StaleTtl, TimeSpan.FromSeconds(77)),
        Setting<CameraMotionOptions>("CameraMotion:PtzQuietSeconds", "33", o => o.PtzQuietSeconds, 33),
        Setting<Reeve.Infrastructure.Workloads.Gateway.WorkloadGatewayOptions>("Workloads:Gateway:HelloTimeoutSeconds", "11", o => o.HelloTimeout, TimeSpan.FromSeconds(11)),
        Setting<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>(
            "Workloads:ObservationReplication:PerStreamBudgetBytes", "16777216", o => o.PerStreamBudgetBytes, 16L * 1024 * 1024),
        Setting<Reeve.Infrastructure.Plugins.Workloads.WorkloadOrphanSweepOptions>("Workloads:OrphanSweep:MaxOrphansPerPass", "9", o => o.MaxOrphansPerPass, 9),
        Setting<CameraMediaOptions>("Cameras:Media:MaxViewersPerCamera", "6", o => o.MaxViewers, 6),
        Setting<CameraMediaPlaneOptions>("Cameras:MediaPlane:IngestCapacity", "9", o => o.IngestCapacity, 9),
        Setting<CameraMediaPlaneOptions>("Cameras:MediaPlane:WhepWait", "00:00:09", o => o.WhepWait, TimeSpan.FromSeconds(9)),
        Setting<HostingOptions>("Hosting:StartupTimeoutSeconds", "120", o => o.StartupTimeoutSeconds, 120),
        Setting<DebugOptions>("Debug:SnapshotRetentionDays", "14", o => o.SnapshotRetentionDays, 14),
        Setting<ApplicationOptions>("Application:BaseUrl", "https://reeve.example.test", o => o.BaseUrl, "https://reeve.example.test"),
        Setting<BlueprintMarketplaceOptions>("Blueprints:Marketplace:KeepLastVersions", "9", o => o.KeepLastVersions, 9),
        Setting<WidgetGalleryOptions>("Widgets:GalleryPageSize", "12", o => o.GalleryPageSize, 12),
        Setting<HelpersOptions>("Helpers:MaxHelpers", "77", o => o.MaxHelpers, 77),
        Setting<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollOptions>("Workloads:PluginRoll:TurnBudgetSeconds", "400", o => o.TurnBudget, TimeSpan.FromSeconds(400)),
        Setting<AuthorizationCacheOptions>("Authorization:Cache:AccessContextTtl", "00:00:30", o => o.AccessContextTtl, TimeSpan.FromSeconds(30)),
        Setting<BabyMonitorOptions>("BabyMonitor:SessionTtlSeconds", "120", o => o.SessionTtlSeconds, 120),
        Setting<WebAuthnOptions>("Authentication:WebAuthn:RpName", "Reeve Test", o => o.RpName, "Reeve Test"),
        Setting<Reeve.Infrastructure.Workloads.HostBootstrap.GatewayEndpointOptions>("Workloads:GatewayEndpoint:BackendPort", "9090", o => o.BackendPort, 9090),
        Setting<SecretReferenceOptions>("SecretReferences:RefreshIntervalSeconds", "123", o => o.RefreshIntervalSeconds, 123),
        new(
            new Dictionary<string, string>
            {
                ["SecretProviders:0:Id"] = "vault-test",
                ["SecretProviders:0:Type"] = "vault",
                ["SecretProviders:0:Parameters:Address"] = "https://vault.example.test",
                ["SecretProviders:0:Parameters:KvMount"] = "kv-test",
                ["SecretProviders:0:Parameters:AllowedPrefixes:0"] = "reeve/",
                ["SecretProviders:0:Parameters:Auth:Method"] = "token",
                ["SecretProviders:0:Parameters:Auth:Token:File"] = "/run/secrets/vault-token",
            },
            sp =>
            {
                var provider = sp.GetRequiredService<IReadOnlyDictionary<string, VaultProviderOptions>>().Single().Value;
                return string.Join('|', provider.Address, provider.KvMount, string.Join(',', provider.AllowedPrefixes), provider.Auth.Method, provider.Auth.Token.File);
            },
            "https://vault.example.test|kv-test|reeve/|token|/run/secrets/vault-token"),
    ];

    public static TheoryData<string> CaseNames => [.. Cases.Select(NameOf)];

    private static string NameOf(Case binding) => binding.Settings.Keys.First();

    public enum Source
    {
        Json,
        Environment,
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void A_value_in_a_JSON_section_reaches_its_options_type(string name)
    {
        var binding = Cases.Single(candidate => NameOf(candidate) == name);
        using var provider = Provider(binding.Settings, Source.Json);

        binding.Read(provider).Should().Be(binding.Expected);
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void A_value_in_an_environment_variable_reaches_its_options_type(string name)
    {
        var binding = Cases.Single(candidate => NameOf(candidate) == name);
        var prefix = $"REEVETEST{Guid.NewGuid():N}_";
        var names = binding.Settings.Keys.Select(key => prefix + key.Replace(":", "__")).ToArray();
        foreach (var (key, value) in binding.Settings)
            Environment.SetEnvironmentVariable(prefix + key.Replace(":", "__"), value);
        try
        {
            using var provider = Provider(binding.Settings, Source.Environment, prefix);

            binding.Read(provider).Should().Be(binding.Expected);
        }
        finally
        {
            foreach (var variable in names)
                Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData("Audit:RetentionDays")]
    [InlineData("EgressLog:RetentionDays")]
    public async Task A_refused_value_names_its_section(string key)
    {
        using var provider = Provider(new Dictionary<string, string> { [key] = "0" }, Source.Json);

        var start = () => StartupOptionsValidation.ValidateAsync(provider);

        var failure = (await start.Should().ThrowAsync<Exception>()).Which;
        failure.ToString().Should().Contain($"{key}: The field RetentionDays must be between");
    }

    [Fact]
    public void A_workflow_engine_value_out_of_range_is_refused_naming_the_section()
    {
        var compose = () => Provider(new Dictionary<string, string> { ["Workflow:Engine:ResumeIntervalSeconds"] = "0" }, Source.Json);

        compose.Should().Throw<InvalidOperationException>()
            .WithMessage("The 'Workflow' configuration section cannot be used: Workflow:Engine:ResumeIntervalSeconds must be between 1 and 3600.*");
    }

    [Theory]
    [InlineData("Redis:SessionLifetimeDays", "999", "The field SessionLifetimeDays must be between 1 and 365.")]
    [InlineData("Redis:StartupWaitSeconds", "601", "The field StartupWaitSeconds must be between 0 and 600.")]
    [InlineData("Authentication:Oidc:StateSigningKey", "too-short", "The field StateSigningKey must be a string or array type with a minimum length of '32'.")]
    [InlineData("BootstrapAdmin:Email", "not-an-address", "The Email field is not a valid e-mail address.")]
    [InlineData("Workflow:MaxPayloadValueBytes", "0", "MaxPayloadValueBytes must be greater than 0")]
    [InlineData("Workflow:ExecutionHistory:RetentionDays", "0", "The field ExecutionHistory.RetentionDays must be between 1 and 3650.")]
    public async Task An_invalid_value_is_refused_naming_the_setting(string key, string value, string message)
    {
        using var provider = Provider(new Dictionary<string, string> { [key] = value }, Source.Json);

        var start = () => StartupOptionsValidation.ValidateAsync(provider);

        var failure = (await start.Should().ThrowAsync<Exception>()).Which;
        failure.ToString().Should().Contain(message);
    }

    [Fact]
    public void A_missing_bootstrap_password_is_refused_naming_the_setting()
    {
        var baseline = new Dictionary<string, string?>(Baseline);
        baseline.Remove("BootstrapAdmin:InitialPassword");

        var compose = () => Provider(new Dictionary<string, string>(), Source.Json, baseline: baseline);

        compose.Should().Throw<InvalidOperationException>().WithMessage("BootstrapAdmin:InitialPassword must be configured.");
    }

    [Fact]
    public void A_malformed_value_is_refused_instead_of_replaced_by_the_default()
    {
        using var provider = Provider(new Dictionary<string, string> { ["Redis:SessionLifetimeDays"] = "a-week" }, Source.Json);

        var read = () => provider.GetRequiredService<IOptions<RedisOptions>>().Value;

        read.Should().Throw<InvalidOperationException>().WithMessage("*SessionLifetimeDays*");
    }

    private static ServiceProvider Provider(
        IReadOnlyDictionary<string, string> settings,
        Source source,
        string? prefix = null,
        Dictionary<string, string?>? baseline = null)
    {
        var builder = new ConfigurationBuilder().AddInMemoryCollection(baseline ?? Baseline);
        if (source == Source.Json)
            builder.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(Nested(settings).ToJsonString())));
        else
            builder.AddEnvironmentVariables(prefix);
        var configuration = builder.Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        return services.BuildServiceProvider();
    }

    private static JsonObject Nested(IReadOnlyDictionary<string, string> settings)
    {
        var root = new JsonObject();
        foreach (var (key, value) in settings)
        {
            var segments = key.Split(':');
            JsonNode node = root;
            for (var index = 0; index < segments.Length - 1; index++)
            {
                JsonNode next = int.TryParse(segments[index + 1], out _) ? new JsonArray() : new JsonObject();
                node = Step(node, segments[index], next);
            }

            Put(node, segments[^1], JsonValue.Create(value));
        }

        return root;
    }

    private static JsonNode Step(JsonNode node, string segment, JsonNode create)
    {
        if (node is JsonArray array)
        {
            var position = int.Parse(segment);
            while (array.Count <= position) array.Add(null);
            return array[position] ??= create;
        }

        var obj = (JsonObject)node;
        return obj[segment] ??= create;
    }

    private static void Put(JsonNode node, string segment, JsonNode? value)
    {
        if (node is JsonArray array)
        {
            var position = int.Parse(segment);
            while (array.Count <= position) array.Add(null);
            array[position] = value;
        }
        else
        {
            ((JsonObject)node)[segment] = value;
        }
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Directory.GetCurrentDirectory();
    }
}
