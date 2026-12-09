using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Reeve.Api.Configuration;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Persistence;
using NSubstitute;
using Xunit;

namespace Reeve.Api.Tests.Configuration;

[Collection("secret environment")]
public sealed class SecretFileConfigurationTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData("Authentication__Jwt__SigningKey")]
    [InlineData("Authentication__Oidc__StateSigningKey")]
    [InlineData("BootstrapAdmin__InitialPassword")]
    [InlineData("Metrics__BearerToken")]
    [InlineData("Plugins__GitHubToken")]
    [InlineData("Database__Password")]
    [InlineData("Redis__Password")]
    [InlineData("MatterBridge__WorkloadToken")]
    [InlineData("Cameras__MediaPlane__Password")]
    [InlineData("Cameras__MediaPlane__IngestSecret")]
    [InlineData("DataProtection__Kek")]
    [InlineData("Cluster__Redis__AskAuthenticationKey")]
    [InlineData("Cluster__Redis__AskAuthenticationPreviousKey")]
    public void File_source_wins_over_appsettings_defaults(string envKey)
    {
        using var env = new SecretEnvironment(envKey + "_FILE");
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "file-secret\r\n");
            Environment.SetEnvironmentVariable(envKey + "_FILE", path);
            var apiRoot = Path.Combine(FindRoot(), "backend/src/Reeve.Api");
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ContentRootPath = apiRoot,
                EnvironmentName = "Production",
                Args = []
            });
            builder.Configuration.AddSecretFiles();
            using var app = builder.Build();
            var config = app.Configuration;
            config[envKey.Replace("__", ":", StringComparison.Ordinal)].Should().Be("file-secret");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void File_source_drops_one_final_line_break_only()
    {
        using var env = new SecretEnvironment("Authentication__Jwt__SigningKey_FILE");
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "top-secret\n\n");
            Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey_FILE", path);
            using var config = new ConfigurationManager();
            config.AddSecretFiles();
            config["Authentication:Jwt:SigningKey"].Should().Be("top-secret\n");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Data_protection_previous_file_source_exposes_only_resolved_content()
    {
        using var env = new SecretEnvironment("DataProtection__KekPrevious_FILE");
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "previous-key-material\n");
            Environment.SetEnvironmentVariable("DataProtection__KekPrevious_FILE", path);
            using var config = new ConfigurationManager();
            config.AddSecretFiles();
            config["DataProtection:KekPrevious"].Should().Be("previous-key-material");
            config["DataProtection:KekPreviousSource"].Should().Be("file");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Data_protection_previous_reference_is_resolved_as_a_reference_form()
    {
        using var env = new SecretEnvironment("DataProtection__KekPrevious_REF");
        Environment.SetEnvironmentVariable("DataProtection__KekPrevious_REF", "vault:path#key");
        using var config = new ConfigurationManager();
        config.AddSecretFiles();
        config["DataProtection:KekPrevious"].Should().Be("vault:path#key");
        config["DataProtection:KekPreviousSource"].Should().Be("reference");
    }

    [Fact]
    public void Unknown_reference_environment_variable_warns_without_exposing_its_value()
    {
        var warnings = new List<string>();

        SecretFileConfiguration.WarnForUnknownSecretForms(
            [("Unrelated__ApiToken_REF", "never-log-this-value")], warnings.Add);

        warnings.Should().ContainSingle(warning => warning.Contains("Unrelated__ApiToken_REF", StringComparison.Ordinal))
            .Which.Should().NotContain("never-log-this-value");
    }

    [Fact]
    public void Unknown_file_environment_variable_warns_without_exposing_its_value()
    {
        var warnings = new List<string>();

        SecretFileConfiguration.WarnForUnknownSecretForms(
            [("Unrelated__ApiToken_FILE", "never-log-this-value")], warnings.Add);

        warnings.Should().ContainSingle(warning => warning.Contains("Unrelated__ApiToken_FILE", StringComparison.Ordinal))
            .Which.Should().NotContain("never-log-this-value");
    }

    [Fact]
    public void Chart_and_compose_backend_secret_environment_names_do_not_warn()
    {
        var emittedNames = new[]
        {
            "Database__Password_REF", "Database__Password_FILE",
            "Authentication__Jwt__SigningKey_REF", "Authentication__Jwt__SigningKey_FILE",
            "Authentication__Oidc__StateSigningKey_REF", "Authentication__Oidc__StateSigningKey_FILE",
            "BootstrapAdmin__InitialPassword_REF", "BootstrapAdmin__InitialPassword_FILE",
            "Redis__Password_FILE", "Metrics__BearerToken_FILE", "MatterBridge__WorkloadToken_FILE",
            "Cameras__MediaPlane__Password_FILE", "Cameras__MediaPlane__IngestSecret_FILE",
            "DataProtection__Kek_REF", "DataProtection__Kek_FILE",
            "DataProtection__KekPrevious_REF", "DataProtection__KekPrevious_FILE",
            "Cluster__Redis__AskAuthenticationKey_FILE", "Cluster__Redis__AskAuthenticationPreviousKey_FILE",
            "SecretProviders__0__Parameters__Auth__AppRole__RoleId__File",
            "SecretProviders__0__Parameters__Auth__AppRole__SecretId__File",
            "SecretProviders__0__Parameters__Auth__Token__File",
            "SecretProviders__0__Parameters__Auth__Kubernetes__ServiceAccountTokenFile",
            "SecretProviders__0__Parameters__CustomCredential_REF"
        };
        var warnings = new List<string>();

        SecretFileConfiguration.WarnForUnknownSecretForms(
            emittedNames.Select(name => (name, "configured-value")).ToArray(), warnings.Add);

        warnings.Should().BeEmpty();
    }

    [Fact]
    public void Known_reference_environment_variable_does_not_warn()
    {
        using var env = new SecretEnvironment("Plugins__GitHubToken_REF");
        Environment.SetEnvironmentVariable("Plugins__GitHubToken_REF", "home:plugins/github#token");
        using var config = new ConfigurationManager();
        var warnings = new List<string>();

        config.AddSecretFiles((_, references) => new Dictionary<string, string>
        {
            ["Plugins:GitHubToken"] = references["Plugins:GitHubToken"]
        }, warnings.Add);

        warnings.Should().NotContain(warning => warning.Contains("Plugins__GitHubToken_REF", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Current_and_previous_file_keys_reach_the_context_through_secret_file_configuration()
    {
        using var env = new SecretEnvironment("DataProtection__Kek_FILE", "DataProtection__KekPrevious_FILE");
        var currentPath = Path.GetTempFileName();
        var previousPath = Path.GetTempFileName();
        try
        {
            var currentValue = Convert.ToBase64String(Enumerable.Repeat((byte)71, 32).ToArray());
            var previousValue = Convert.ToBase64String(Enumerable.Repeat((byte)72, 32).ToArray());
            File.WriteAllText(currentPath, currentValue + "\n");
            File.WriteAllText(previousPath, previousValue + "\n");
            Environment.SetEnvironmentVariable("DataProtection__Kek_FILE", currentPath);
            Environment.SetEnvironmentVariable("DataProtection__KekPrevious_FILE", previousPath);
            using var configuration = new ConfigurationManager();
            configuration.AddEnvironmentVariables();
            configuration.AddSecretFiles();
            var context = new DataProtectionKekContext(configuration, Substitute.For<ISecretResolver>(), new KnownSecretRegistry());

            await context.InitializeAsync();

            context.Current!.Key.Should().Equal(Enumerable.Repeat((byte)71, 32));
            var previousVersion = "file:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(previousValue)));
            context.Find(previousVersion)!.Key.Should().Equal(Enumerable.Repeat((byte)72, 32));
        }
        finally
        {
            File.Delete(currentPath);
            File.Delete(previousPath);
        }
    }

    [Fact]
    public void Data_protection_value_and_file_sources_are_rejected_together()
    {
        using var env = new SecretEnvironment("DataProtection__Kek", "DataProtection__Kek_FILE");
        Environment.SetEnvironmentVariable("DataProtection__Kek", "literal");
        Environment.SetEnvironmentVariable("DataProtection__Kek_FILE", "/tmp/secret");
        using var config = new ConfigurationManager();
        var act = () => config.AddSecretFiles();
        act.Should().Throw<InvalidOperationException>().WithMessage("*DataProtection:Kek*multiple sources*");
    }

    [Fact]
    public void Direct_value_and_file_source_are_rejected_together()
    {
        using var env = new SecretEnvironment("Authentication__Jwt__SigningKey_FILE", "Authentication__Jwt__SigningKey");
        var path = Path.GetTempFileName();
        try
        {
            Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey_FILE", path);
            Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey", "literal");
            var config = new ConfigurationManager();
            var act = () => config.AddSecretFiles();
            act.Should().Throw<InvalidOperationException>().WithMessage("*Authentication:Jwt:SigningKey*multiple sources*");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Reference_in_json_and_file_source_are_rejected_together()
    {
        using var env = new SecretEnvironment("Database__Password_FILE");
        Environment.SetEnvironmentVariable("Database__Password_FILE", "/unused/password");
        using var config = new ConfigurationManager();
        config.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes("{\"Database\":{\"Password_REF\":\"home:db#password\"}}")));

        var act = () => config.AddSecretFiles();

        act.Should().Throw<InvalidOperationException>().WithMessage("*Database:Password*multiple sources*");
    }

    [Fact]
    public void Same_key_from_several_layers_is_ordinary_layering_and_the_highest_layer_wins()
    {
        using var env = new SecretEnvironment("Authentication__Jwt__SigningKey", "Authentication__Jwt__SigningKey_FILE");
        Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey_FILE", null);
        Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey", "from-environment");
        using var config = new ConfigurationManager();
        config.AddCommandLine(["--Authentication:Jwt:SigningKey=first"]);
        config.AddCommandLine(["--Authentication:Jwt:SigningKey=second"]);
        config.AddSecretFiles();
        config["Authentication:Jwt:SigningKey"].Should().Be("second");
    }

    [Fact]
    public void Environment_outranks_user_secrets_even_with_a_prefixed_environment_provider_below_them()
    {
        using var env = new SecretEnvironment("Authentication__Jwt__SigningKey", "Authentication__Jwt__SigningKey_FILE");
        Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey_FILE", null);
        Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey", "from-environment");
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var secrets = Path.Combine(directory.FullName, "secrets.json");
            File.WriteAllText(secrets, "{\"Authentication\":{\"Jwt\":{\"SigningKey\":\"from-user-secrets\"}}}");
            using var config = new ConfigurationManager();
            config.AddEnvironmentVariables("REEVE_TEST_HOST_PREFIX_");
            config.AddJsonFile(secrets, optional: false);
            config.AddEnvironmentVariables();
            config.AddSecretFiles();
            config["Authentication:Jwt:SigningKey"].Should().Be("from-environment");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Value_and_file_in_different_layers_are_rejected_together()
    {
        using var env = new SecretEnvironment("Authentication__Jwt__SigningKey", "Authentication__Jwt__SigningKey_FILE");
        Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey", null);
        var path = Path.GetTempFileName();
        try
        {
            Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey_FILE", path);
            using var config = new ConfigurationManager();
            config.AddCommandLine(["--Authentication:Jwt:SigningKey=literal"]);
            var act = () => config.AddSecretFiles();
            act.Should().Throw<InvalidOperationException>().WithMessage("*Authentication:Jwt:SigningKey*multiple sources*");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void File_source_given_on_the_command_line_is_read()
    {
        using var env = new SecretEnvironment("Authentication__Jwt__SigningKey", "Authentication__Jwt__SigningKey_FILE");
        Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey", null);
        Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey_FILE", null);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "from-file\n");
            using var config = new ConfigurationManager();
            config.AddCommandLine([$"--Authentication:Jwt:SigningKey_FILE={path}"]);
            config.AddSecretFiles();
            config["Authentication:Jwt:SigningKey"].Should().Be("from-file");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Select_collapses_one_form_across_layers_and_refuses_two_forms()
    {
        const string key = "Authentication:Jwt:SigningKey";
        SecretFileConfiguration.Select(key, [(key, "low", 1), (key, "high", 3), (key, "mid", 2)])
            .Should().Be((key, "high"));
        SecretFileConfiguration.Select(key, [(key + "_FILE", "/run/secret", 0)])
            .Should().Be((key + "_FILE", "/run/secret"));
        SecretFileConfiguration.Select(key, []).Should().BeNull();
        var act = () => SecretFileConfiguration.Select(key, [(key, "literal", 1), (key + "_FILE", "/run/secret", 2)]);
        act.Should().Throw<InvalidOperationException>().WithMessage("*multiple sources*");
    }

    [Fact]
    public void Direct_value_and_reference_are_rejected_together()
    {
        using var env = new SecretEnvironment("Authentication__Jwt__SigningKey", "Authentication__Jwt__SigningKey_REF");
        Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey", "literal");
        Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey_REF", "vault:reeve/jwt#key");
        var config = new ConfigurationManager();
        var act = () => config.AddSecretFiles();
        act.Should().Throw<InvalidOperationException>().WithMessage("*Authentication:Jwt:SigningKey*multiple sources*");
    }

    [Fact]
    public void Data_protection_reference_form_survives_startup_configuration_selection()
    {
        using var env = new SecretEnvironment("DataProtection__Kek_REF");
        const string reference = "home-bao:reeve/dataprotection#kek";
        Environment.SetEnvironmentVariable("DataProtection__Kek_REF", reference);
        using var config = new ConfigurationManager();
        config.AddEnvironmentVariables();
        config.AddSecretFiles();

        config["DataProtection:Kek"].Should().Be(reference);
        config["DataProtection:KekSource"].Should().Be("reference");
    }

    [Fact]
    public void Selected_references_are_resolved_and_merged_into_configuration_and_database_connection_string()
    {
        using var env = new SecretEnvironment("Database__Password_REF", "ConnectionStrings__PrimaryDatabase");
        Environment.SetEnvironmentVariable("Database__Password_REF", "home:db#password");
        Environment.SetEnvironmentVariable("ConnectionStrings__PrimaryDatabase", "Host=db;Database=reeve;Username=reeve");
        using var config = new ConfigurationManager();
        config.AddEnvironmentVariables();
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        config.AddSecretFiles((_, references) =>
        {
            references.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string>("Database:Password", "home:db#password"));
            resolved["Database:Password"] = "from-provider";
            return resolved;
        });

        config["Database:Password"].Should().Be("from-provider");
        new Npgsql.NpgsqlConnectionStringBuilder(config["ConnectionStrings:PrimaryDatabase"]).Password.Should().Be("from-provider");
    }

    [Fact]
    public async Task File_changes_reload_the_configuration_value()
    {
        using var env = new SecretEnvironment("Authentication__Jwt__SigningKey_FILE");
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "first");
            Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey_FILE", path);
            var time = new FakeTimeProvider();
            using var config = new ConfigurationManager();
            config.AddSecretFiles(time);
            var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = ((IConfigurationRoot)config).GetReloadToken().RegisterChangeCallback(_ => reloaded.TrySetResult(), null);
            File.WriteAllText(path, "second\n");
            time.Advance(TimeSpan.FromSeconds(1));
            await reloaded.Task.WaitAsync(Patience);
            config["Authentication:Jwt:SigningKey"].Should().Be("second");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Empty_file_fails_after_the_shared_wait_timeout()
    {
        using var env = new SecretEnvironment("Authentication__Jwt__SigningKey_FILE", "REEVE_SECRET_FILE_TIMEOUT_SECONDS");
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "\n");
            Environment.SetEnvironmentVariable("Authentication__Jwt__SigningKey_FILE", path);
            Environment.SetEnvironmentVariable("REEVE_SECRET_FILE_TIMEOUT_SECONDS", "1");
            var time = new PollClock();
            var started = time.GetUtcNow();
            var config = new ConfigurationManager();

            var loading = Task.Run(() => config.AddSecretFiles(time));
            while (true)
            {
                var parked = time.Parked.WaitAsync(Patience);
                if (await Task.WhenAny(loading, parked) == loading) break;
                (await parked).Should().BeTrue("the loader either waits for the file or gives up");
                time.Advance(SecretFileConfiguration.SecretFilePoll);
            }

            await FluentActions.Awaiting(() => loading.WaitAsync(Patience)).Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*Authentication:Jwt:SigningKey*empty or did not become readable*");
            (time.GetUtcNow() - started).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1), "the file gets the whole wait");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Database_and_redis_passwords_work_from_value_or_file_sources()
    {
        using var env = new SecretEnvironment("Database__Password", "Redis__Password", "ConnectionStrings__PrimaryDatabase", "Redis__ConnectionString");
        Environment.SetEnvironmentVariable("Database__Password", "db-literal");
        Environment.SetEnvironmentVariable("Redis__Password", "redis-literal");
        Environment.SetEnvironmentVariable("ConnectionStrings__PrimaryDatabase", "Host=localhost;Database=reeve;Username=reeve;Password=");
        Environment.SetEnvironmentVariable("Redis__ConnectionString", "localhost:6379");
        using var config = new ConfigurationManager();
        config.AddEnvironmentVariables();
        config.AddSecretFiles();
        config["ConnectionStrings:PrimaryDatabase"].Should().Contain("Password=db-literal");
        config["Redis:ConnectionString"].Should().Contain("password=redis-literal");
    }

    [Fact]
    public void Redis_password_merge_keeps_the_chart_abort_connect_setting()
    {
        using var env = new SecretEnvironment("Redis__Password", "Redis__ConnectionString");
        Environment.SetEnvironmentVariable("Redis__Password", "redis-literal");
        Environment.SetEnvironmentVariable("Redis__ConnectionString", "redis:6379,abortConnect=false");
        using var config = new ConfigurationManager();
        config.AddEnvironmentVariables();
        config.AddSecretFiles();
        var merged = ReeveRedisConfiguration.Parse(config["Redis:ConnectionString"]!);
        merged.Password.Should().Be("redis-literal");
        merged.AbortOnConnectFail.Should().BeFalse();
    }

    private static string FindRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "Reeve.slnx"))) current = current.Parent;
        return current?.FullName ?? throw new DirectoryNotFoundException("Could not find Reeve.slnx.");
    }

    private sealed class PollClock : FakeTimeProvider
    {
        public SemaphoreSlim Parked { get; } = new(0);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == SecretFileConfiguration.SecretFilePoll)
            {
                Parked.Release();
            }

            return timer;
        }
    }

    [Fact]
    public void A_plain_secret_in_a_managed_directory_file_is_read()
    {
        using var directory = ManagedDirectoryFixture.With("""{ "Database": { "Password": "from-directory" } }""");
        using var config = directory.Configuration();

        config.AddSecretFiles();

        config["Database:Password"].Should().Be("from-directory");
    }

    [Fact]
    public void A_plain_secret_in_a_managed_directory_file_follows_a_later_edit_of_the_file()
    {
        using var directory = ManagedDirectoryFixture.With("""{ "Database": { "Password": "first" } }""");
        using var config = directory.Configuration();
        config.AddSecretFiles();

        directory.Rewrite("""{ "Database": { "Password": "second" } }""");
        directory.Time.Advance(ManagedDirectoryConfiguration.PollInterval);

        config["Database:Password"].Should().Be("second");
    }

    [Fact]
    public void A_plain_password_in_a_managed_directory_file_reaches_the_connection_strings()
    {
        using var env = new SecretEnvironment("ConnectionStrings__PrimaryDatabase", "ConnectionStrings__ReplicaDatabase", "Redis__ConnectionString");
        Environment.SetEnvironmentVariable("ConnectionStrings__PrimaryDatabase", "Host=db;Database=reeve;Username=reeve;Password=stale");
        Environment.SetEnvironmentVariable("ConnectionStrings__ReplicaDatabase", "Host=replica;Database=reeve;Username=reeve");
        Environment.SetEnvironmentVariable("Redis__ConnectionString", "cache:6379");
        using var directory = ManagedDirectoryFixture.With(
            """{ "Database": { "Password": "from-directory" }, "Redis": { "Password": "redis-directory" } }""");
        using var config = directory.Configuration();
        config.AddEnvironmentVariables();

        config.AddSecretFiles();

        new Npgsql.NpgsqlConnectionStringBuilder(config["ConnectionStrings:PrimaryDatabase"]).Password.Should().Be("from-directory");
        new Npgsql.NpgsqlConnectionStringBuilder(config["ConnectionStrings:ReplicaDatabase"]).Password.Should().Be("from-directory");
        Reeve.Infrastructure.Configuration.ReeveRedisConfiguration.Parse(config["Redis:ConnectionString"]!).Password.Should().Be("redis-directory");
    }

    [Fact]
    public void A_secret_first_seen_on_a_reload_of_the_managed_directory_is_redacted()
    {
        using var directory = ManagedDirectoryFixture.With("""{ "Widget": { "Limit": 3 } }""");
        using var config = directory.Configuration();
        var registry = new Reeve.Infrastructure.Observability.KnownSecretRegistry(new Reeve.Infrastructure.Observability.KnownSecretRegistryOptions());
        using var tracking = ConfiguredSecretRegistration.Track(config, registry);
        registry.Mask("value reload-added-secret-4711").Should().Contain("reload-added-secret-4711");

        directory.Rewrite("""{ "Widget": { "Limit": 3, "ApiToken": "reload-added-secret-4711" } }""");
        directory.Time.Advance(ManagedDirectoryConfiguration.PollInterval);

        registry.Mask("value reload-added-secret-4711").Should().NotContain("reload-added-secret-4711");
    }

    [Fact]
    public void A_file_form_secret_in_a_managed_directory_file_is_resolved_from_its_file()
    {
        using var env = new SecretEnvironment("Database__Password_FILE");
        var secret = Path.GetTempFileName();
        try
        {
            File.WriteAllText(secret, "file-secret\n");
            using var directory = ManagedDirectoryFixture.With(
                System.Text.Json.JsonSerializer.Serialize(new { Database = new { Password_FILE = secret } }));
            using var config = directory.Configuration();

            config.AddSecretFiles();

            config["Database:Password"].Should().Be("file-secret");
        }
        finally { File.Delete(secret); }
    }

    [Fact]
    public void A_reference_form_secret_in_a_managed_directory_file_is_resolved_through_the_reference_resolver()
    {
        using var directory = ManagedDirectoryFixture.With("""{ "Database": { "Password_REF": "home:db#password" } }""");
        using var config = directory.Configuration();

        config.AddSecretFiles((_, references) =>
        {
            references.Should().ContainKey("Database:Password").WhoseValue.Should().Be("home:db#password");
            return new Dictionary<string, string> { ["Database:Password"] = "resolved-from-reference" };
        });

        config["Database:Password"].Should().Be("resolved-from-reference");
    }

    [Fact]
    public void Two_forms_of_one_secret_in_a_managed_directory_file_are_refused()
    {
        using var directory = ManagedDirectoryFixture.With(
            """{ "Database": { "Password": "plain", "Password_REF": "home:db#password" } }""");
        using var config = directory.Configuration();

        var act = () => config.AddSecretFiles();

        act.Should().Throw<InvalidOperationException>().WithMessage("*Database:Password*multiple sources*");
    }

    [Fact]
    public void A_token_file_of_a_listed_managed_index_is_resolved_and_the_declaration_stays_readable()
    {
        var secret = Path.GetTempFileName();
        try
        {
            File.WriteAllText(secret, "glpat-from-file\n");
            using var directory = ManagedDirectoryFixture.With(System.Text.Json.JsonSerializer.Serialize(new
            {
                Managed = new { Indexes = new { Indexes = new[] { new { Key = "acme", Token_FILE = secret } } } },
            }));
            using var config = directory.Configuration();

            var bindings = config.AddSecretFiles();

            config["Managed:Indexes:Indexes:0:Token"].Should().BeNull();
            config["Managed:Indexes:Indexes:0:Key"].Should().Be("acme");
            bindings.Resolve("indexes", "acme", "Token", config.GetSection("Managed:Indexes:Indexes:0")).Value.Should().Be("glpat-from-file");
            bindings.Values.Should().Contain("glpat-from-file");
        }
        finally { File.Delete(secret); }
    }

    [Fact]
    public void A_token_file_of_a_declared_pool_belongs_to_the_pool_id_and_not_to_its_position()
    {
        var tokenOfGarage = "rpt_" + new string('G', 43);
        var tokenOfAttic = "rpt_" + new string('H', 43);
        var fileOfGarage = Path.GetTempFileName();
        var fileOfAttic = Path.GetTempFileName();
        try
        {
            File.WriteAllText(fileOfGarage, tokenOfGarage + "\n");
            File.WriteAllText(fileOfAttic, tokenOfAttic);
            using var directory = ManagedDirectoryFixture.With(System.Text.Json.JsonSerializer.Serialize(new
            {
                Managed = new
                {
                    Pools = new
                    {
                        Pools = new[] { new { Id = "garage", Token_FILE = fileOfGarage }, new { Id = "attic", Token_FILE = fileOfAttic } },
                    },
                },
            }));
            using var config = directory.Configuration();

            var bindings = config.AddSecretFiles();

            config["Managed:Pools:Pools:0:Token"].Should().BeNull();
            config["Managed:Pools:Pools:1:Token"].Should().BeNull();
            (bindings.Resolve("plugin-pools", "garage", "Token", config.GetSection("Managed:Pools:Pools:0")).Value == tokenOfGarage)
                .Should().BeTrue();
            (bindings.Resolve("plugin-pools", "attic", "Token", config.GetSection("Managed:Pools:Pools:1")).Value == tokenOfAttic)
                .Should().BeTrue();
        }
        finally
        {
            File.Delete(fileOfGarage);
            File.Delete(fileOfAttic);
        }
    }

    [Fact]
    public void A_client_secret_file_of_a_listed_oidc_provider_belongs_to_the_provider_id_and_not_to_its_position()
    {
        const string first = "11111111-1111-1111-1111-111111111111";
        const string second = "22222222-2222-2222-2222-222222222222";
        var secretOfFirst = Path.GetTempFileName();
        var secretOfSecond = Path.GetTempFileName();
        try
        {
            File.WriteAllText(secretOfFirst, "secret-of-first\n");
            File.WriteAllText(secretOfSecond, "secret-of-second\n");
            using var directory = ManagedDirectoryFixture.With(System.Text.Json.JsonSerializer.Serialize(new
            {
                Managed = new
                {
                    Oidc = new
                    {
                        Providers = new object[]
                        {
                            new { Id = first, ClientSecret_FILE = secretOfFirst },
                            new { Id = second, ClientSecret_FILE = secretOfSecond },
                        },
                    },
                },
            }));
            using var config = directory.Configuration();

            var bindings = config.AddSecretFiles();

            config["Managed:Oidc:Providers:0:ClientSecret"].Should().BeNull();
            config.AsEnumerable().Select(pair => pair.Value).Should().NotContain("secret-of-first").And.NotContain("secret-of-second");
            bindings.Resolve("oidc", first, "ClientSecret", config.GetSection("Managed:Oidc:Providers:1")).Value
                .Should().BeNull("the entry at that position declares another file");
            bindings.Resolve("oidc", second, "ClientSecret", config.GetSection("Managed:Oidc:Providers:1")).Value.Should().Be("secret-of-second");
            bindings.Resolve("oidc", first, "ClientSecret", config.GetSection("Managed:Oidc:Providers:0")).Value.Should().Be("secret-of-first");
            bindings.Values.Should().Contain("secret-of-first").And.Contain("secret-of-second");
        }
        finally
        {
            File.Delete(secretOfFirst);
            File.Delete(secretOfSecond);
        }
    }

    [Fact]
    public void A_reference_token_of_a_listed_managed_index_goes_to_the_reference_resolver_under_its_list_key()
    {
        using var directory = ManagedDirectoryFixture.With(
            """{ "Managed": { "Indexes": { "Indexes": [ { "Key": "a", "Token_REF": "home:idx#a" }, { "Key": "b", "Token_REF": "home:idx#b" } ] } } }""");
        using var config = directory.Configuration();

        var bindings = config.AddSecretFiles((_, references) =>
        {
            references.Should().Contain("Managed:Indexes:Indexes:0:Token", "home:idx#a").And.Contain("Managed:Indexes:Indexes:1:Token", "home:idx#b");
            return references.ToDictionary(pair => pair.Key, pair => "resolved-" + pair.Value[^1]);
        });

        config["Managed:Indexes:Indexes:0:Token"].Should().BeNull();
        config["Managed:Indexes:Indexes:1:Token"].Should().BeNull();
        bindings.Resolve("indexes", "a", "Token", config.GetSection("Managed:Indexes:Indexes:0")).Value.Should().Be("resolved-a");
        bindings.Resolve("indexes", "b", "Token", config.GetSection("Managed:Indexes:Indexes:1")).Value.Should().Be("resolved-b");
    }

    [Fact]
    public void An_unresolvable_reference_token_of_a_listed_managed_index_fails_the_boot()
    {
        using var directory = ManagedDirectoryFixture.With(
            """{ "Managed": { "Indexes": { "Indexes": [ { "Key": "a", "Token_REF": "home:idx#missing" } ] } } }""");
        using var config = directory.Configuration();

        var act = () => config.AddSecretFiles((_, _) => throw new InvalidOperationException("Secret reference could not be resolved."));

        act.Should().Throw<InvalidOperationException>().WithMessage("*could not be resolved*");
    }

    [Fact]
    public void A_listed_token_file_written_with_other_key_casing_is_resolved_for_its_entry_and_leaves_nothing_in_the_tree()
    {
        var secret = Path.GetTempFileName();
        try
        {
            File.WriteAllText(secret, "glpat-from-lower-case-key");
            using var directory = ManagedDirectoryFixture.With(System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["Managed"] = new { indexes = new { indexes = new[] { new Dictionary<string, string> { ["KEY"] = "Acme", ["token_file"] = secret } } } },
            }));
            using var config = directory.Configuration();

            var bindings = config.AddSecretFiles();

            config.AsEnumerable().Select(pair => pair.Value).Should().NotContain("glpat-from-lower-case-key");
            bindings.Resolve("indexes", "acme", "Token", config.GetSection("Managed:Indexes:Indexes:0")).Value.Should().Be("glpat-from-lower-case-key");
        }
        finally { File.Delete(secret); }
    }

    [Fact]
    public void Two_forms_of_one_listed_token_are_refused_and_a_plain_token_stays_live_from_the_directory()
    {
        using (var both = ManagedDirectoryFixture.With(
            """{ "Managed": { "Indexes": { "Indexes": [ { "Key": "a", "Token": "plain", "Token_REF": "home:idx#a" } ] } } }"""))
        using (var config = both.Configuration())
        {
            var act = () => config.AddSecretFiles();
            act.Should().Throw<InvalidOperationException>().WithMessage("*Managed:Indexes:Indexes:0:Token*multiple sources*");
        }

        using var plain = ManagedDirectoryFixture.With(
            """{ "Managed": { "Indexes": { "Indexes": [ { "Key": "a", "Token": "first-token-value" } ] } } }""");
        using var live = plain.Configuration();
        live.AddSecretFiles();
        live["Managed:Indexes:Indexes:0:Token"].Should().Be("first-token-value");

        plain.Rewrite("""{ "Managed": { "Indexes": { "Indexes": [ { "Key": "a", "Token": "second-token-value" } ] } } }""");
        plain.Time.Advance(Reeve.Infrastructure.Configuration.Managed.ManagedDirectoryConfiguration.PollInterval);

        live["Managed:Indexes:Indexes:0:Token"].Should().Be("second-token-value");
    }

    private const string ProviderSecret = "Managed:ObjectStorage:Providers:1:SecretKey";

    private static string ProvidersDocument(string secretMember) =>
        "{ \"Managed\": { \"ObjectStorage\": { \"Providers\": [ { \"Name\": \"a\" }, { \"Name\": \"cold\", " + secretMember + " } ] } } }";

    private static Reeve.Infrastructure.Configuration.Managed.ManagedSecret ColdSecret(
        Reeve.Infrastructure.Configuration.Managed.ManagedSecretBindings bindings, IConfiguration config) =>
        bindings.Resolve(Reeve.Application.Configuration.FeatureKeys.ObjectStorage, "cold", "SecretKey", config.GetSection("Managed:ObjectStorage:Providers:1"));

    [Fact]
    public void A_secret_key_file_of_a_listed_object_storage_provider_is_resolved_for_its_name_and_leaves_nothing_in_the_tree()
    {
        var secret = Path.GetTempFileName();
        try
        {
            File.WriteAllText(secret, "s3-file-secret\n");
            using var directory = ManagedDirectoryFixture.With(
                ProvidersDocument(System.Text.Json.JsonSerializer.Serialize(new { SecretKey_FILE = secret })[1..^1]));
            using var config = directory.Configuration();

            var bindings = config.AddSecretFiles();

            config[ProviderSecret].Should().BeNull();
            config["Managed:ObjectStorage:Providers:1:Name"].Should().Be("cold");
            ColdSecret(bindings, config).Value.Should().Be("s3-file-secret");
            bindings.Values.Should().Contain("s3-file-secret");
        }
        finally { File.Delete(secret); }
    }

    [Fact]
    public void A_secret_key_reference_of_a_listed_object_storage_provider_goes_to_the_reference_resolver_under_its_list_key()
    {
        using var directory = ManagedDirectoryFixture.With(ProvidersDocument("\"SecretKey_REF\": \"home:s3#key\""));
        using var config = directory.Configuration();

        var bindings = config.AddSecretFiles((_, references) =>
        {
            references.Should().ContainKey(ProviderSecret).WhoseValue.Should().Be("home:s3#key");
            return new Dictionary<string, string> { [ProviderSecret] = "resolved-from-reference" };
        });

        config[ProviderSecret].Should().BeNull();
        ColdSecret(bindings, config).Value.Should().Be("resolved-from-reference");
        bindings.Values.Should().Contain("resolved-from-reference");
    }

    [Fact]
    public void A_secret_key_file_from_the_environment_is_resolved_for_the_provider_the_environment_names()
    {
        using var env = new SecretEnvironment(
            "Managed__ObjectStorage__Providers__1__SecretKey_FILE", "Managed__ObjectStorage__Providers__1__Name");
        var secret = Path.GetTempFileName();
        try
        {
            File.WriteAllText(secret, "env-file-secret");
            Environment.SetEnvironmentVariable("Managed__ObjectStorage__Providers__1__SecretKey_FILE", secret);
            Environment.SetEnvironmentVariable("Managed__ObjectStorage__Providers__1__Name", "cold");
            using var config = new ConfigurationManager();
            config.AddEnvironmentVariables();

            var bindings = config.AddSecretFiles();

            config[ProviderSecret].Should().BeNull();
            ColdSecret(bindings, config).Value.Should().Be("env-file-secret");
        }
        finally { File.Delete(secret); }
    }

    [Fact]
    public void An_unresolvable_secret_key_reference_of_a_listed_object_storage_provider_fails_the_boot()
    {
        using var directory = ManagedDirectoryFixture.With(ProvidersDocument("\"SecretKey_REF\": \"home:s3#missing\""));
        using var config = directory.Configuration();

        var act = () => config.AddSecretFiles((_, _) => throw new InvalidOperationException("Secret reference could not be resolved."));

        act.Should().Throw<InvalidOperationException>().WithMessage("*could not be resolved*");
    }

    [Fact]
    public void Two_forms_of_one_listed_secret_key_are_refused_and_a_plain_secret_key_stays_live_from_the_directory()
    {
        using (var both = ManagedDirectoryFixture.With(ProvidersDocument("\"SecretKey\": \"plain\", \"SecretKey_REF\": \"home:s3#key\"")))
        using (var config = both.Configuration())
        {
            var act = () => config.AddSecretFiles();
            act.Should().Throw<InvalidOperationException>().WithMessage("*Providers:1:SecretKey*multiple sources*");
        }

        using var plain = ManagedDirectoryFixture.With(ProvidersDocument("\"SecretKey\": \"first\""));
        using var live = plain.Configuration();
        live.AddSecretFiles();
        live[ProviderSecret].Should().Be("first");

        plain.Rewrite(ProvidersDocument("\"SecretKey\": \"second\""));
        plain.Time.Advance(ManagedDirectoryConfiguration.PollInterval);

        live[ProviderSecret].Should().Be("second");
    }

    [Fact]
    public void A_plain_secret_key_added_to_a_listed_provider_on_a_reload_is_redacted()
    {
        using var directory = ManagedDirectoryFixture.With("""{ "Managed": { "ObjectStorage": { "Providers": [] } } }""");
        using var config = directory.Configuration();
        var registry = new Reeve.Infrastructure.Observability.KnownSecretRegistry(new Reeve.Infrastructure.Observability.KnownSecretRegistryOptions());
        using var tracking = ConfiguredSecretRegistration.Track(config, registry);

        directory.Rewrite(ProvidersDocument("\"SecretKey\": \"s3-reload-secret-9081\""));
        directory.Time.Advance(ManagedDirectoryConfiguration.PollInterval);

        registry.Mask("value s3-reload-secret-9081").Should().NotContain("s3-reload-secret-9081");
    }

    private sealed class ManagedDirectoryFixture : IDisposable
    {
        private readonly string path = Directory.CreateTempSubdirectory("reeve-managed-secret-").FullName;

        public static ManagedDirectoryFixture With(string json)
        {
            var fixture = new ManagedDirectoryFixture();
            File.WriteAllText(Path.Combine(fixture.path, "secrets.json"), json);
            return fixture;
        }

        public FakeTimeProvider Time { get; } = new();

        public void Rewrite(string json) => File.WriteAllText(Path.Combine(path, "secrets.json"), json);

        public ConfigurationManager Configuration()
        {
            var config = new ConfigurationManager();
            config["Managed:Directory"] = path;
            config.AddManagedDirectory(Time);
            return config;
        }

        public void Dispose() => Directory.Delete(path, recursive: true);
    }

    private sealed class SecretEnvironment(params string[] names) : IDisposable
    {
        private readonly Dictionary<string, string?> previous = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        public void Dispose()
        {
            foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value);
        }
    }
}

[CollectionDefinition("secret environment", DisableParallelization = true)]
public sealed class SecretEnvironmentCollection { }
