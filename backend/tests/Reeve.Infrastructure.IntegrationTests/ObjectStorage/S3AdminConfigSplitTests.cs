using System.Text.Json;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

[Collection("InfrastructureIntegration")]
public sealed class S3AdminConfigSplitTests
{
    [Fact]
    public async Task Admin_switch_S3_stores_secret_key_separately_from_public_config()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Admin_switch_S3_stores_secret_key_separately_from_public_config));

        var services = new ServiceCollection();
        var connectionString = db.Database.GetConnectionString()!;
        services.AddDbContext<ReeveDbContext>(o => o.UseNpgsql(connectionString).UseTimescaleDb());
        services.AddSingleton<IDataProtectionProvider>(TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton<KnownSecretRegistry>();
        services.AddSingleton<IKnownSecretRegistry>(sp => sp.GetRequiredService<KnownSecretRegistry>());
        services.AddSingleton<RuntimeSettingsEncryptor>();
        services.AddScoped<IRuntimeSettingsStore, RuntimeSettingsStore>();
        services.AddKnownSecretRegistry();
        services.AddLogging();

        var sp = services.BuildServiceProvider();

        using (sp)
        {
            var settings = sp.GetRequiredService<IRuntimeSettingsStore>();

            var publicConfig = new
            {
                endpoint = "https://s3.amazonaws.com",
                region = "us-west-2",
                bucket = "my-bucket",
                accessKey = "AKIAIOSFODNN7EXAMPLE",
                prefix = "reeve",
                forcePathStyle = false
            };

            var secretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";

            var publicConfigElement = JsonSerializer.SerializeToElement(publicConfig);
            await settings.SetAsync(
                "object_storage",
                "config",
                publicConfigElement,
                sensitive: false,
                CancellationToken.None);

            await settings.SetAsync(
                "object_storage",
                "s3_secret_key",
                secretKey,
                sensitive: true,
                CancellationToken.None);

            using var verify = await TestDbContextFactory.CreateAsync(
                nameof(Admin_switch_S3_stores_secret_key_separately_from_public_config),
                ensureFresh: false);

            var configRow = await verify.RuntimeSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Category == "object_storage" && r.Key == "config");

            configRow.Should().NotBeNull("config row should exist");
            configRow!.Sensitive.Should().BeFalse("public config should not be marked sensitive");

            using var configDoc = JsonDocument.Parse(configRow.Value);
            var publicJson = configDoc.RootElement;

            publicJson.TryGetProperty("secretKey", out _).Should().BeFalse(
                "Public config row MUST NOT contain plaintext secretKey — security violation!");
            publicJson.TryGetProperty("endpoint", out var endpoint).Should().BeTrue();
            endpoint.GetString().Should().Be("https://s3.amazonaws.com");

            publicJson.TryGetProperty("bucket", out var bucket).Should().BeTrue();
            bucket.GetString().Should().Be("my-bucket");

            var secretKeyRow = await verify.RuntimeSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Category == "object_storage" && r.Key == "s3_secret_key");

            secretKeyRow.Should().NotBeNull("s3_secret_key row should exist");
            secretKeyRow!.Sensitive.Should().BeTrue("secretKey row MUST be marked sensitive");

            var store = sp.GetRequiredService<IRuntimeSettingsStore>();
            var retrievedSecret = await store.GetAsync<string>(
                "object_storage",
                "s3_secret_key",
                CancellationToken.None);

            retrievedSecret.Should().Be(secretKey,
                "IRuntimeSettingsStore.GetAsync<T> should decrypt and return the plaintext secret key");
        }
    }
}
