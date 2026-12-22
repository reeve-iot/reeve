using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using OtpNet;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Clock;

public sealed class ClockRepresentativesTotpTests
{
    private static readonly byte[] TestSecretBytes = System.Text.Encoding.ASCII.GetBytes("12345678901234567890");

    private static readonly DateTimeOffset FixedInstant = new(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public void VerifyTotp_accepts_the_code_valid_at_the_injected_instant()
    {
        var stepAtInstant = FixedInstant.ToUnixTimeSeconds() / 30;
        var totp = new Totp(TestSecretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6);
        var codeAtInstant = totp.ComputeTotp(DateTimeOffset.FromUnixTimeSeconds(stepAtInstant * 30).UtcDateTime);

        var (valid, usedStep) = TotpService.VerifyTotp(
            TestSecretBytes, codeAtInstant, lastUsedStep: null, now: FixedInstant);

        valid.Should().BeTrue(
            "the verification window must be centred on the INJECTED instant — a code computed for that " +
            "instant's step must verify regardless of the real wall clock");
        usedStep.Should().Be(stepAtInstant, "the matched step must be the one derived from the injected instant");
    }

    [Fact]
    public void VerifyTotp_rejects_a_code_two_steps_from_the_injected_instant()
    {
        var stepAtInstant = FixedInstant.ToUnixTimeSeconds() / 30;
        var farStep = stepAtInstant + 2;
        var totp = new Totp(TestSecretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6);
        var farCode = totp.ComputeTotp(DateTimeOffset.FromUnixTimeSeconds(farStep * 30).UtcDateTime);

        var (valid, _) = TotpService.VerifyTotp(
            TestSecretBytes, farCode, lastUsedStep: null, now: FixedInstant);

        valid.Should().BeFalse(
            "a code two steps beyond the injected instant is outside the +/-1 window — the window is anchored " +
            "on the injected instant, deterministically");
    }

    [Fact]
    public void VerifyTotp_boundary_is_deterministic_across_two_distant_instants()
    {
        var totp = new Totp(TestSecretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6);

        var anchorA = FixedInstant;
        var stepA = anchorA.ToUnixTimeSeconds() / 30;
        var codeForA = totp.ComputeTotp(DateTimeOffset.FromUnixTimeSeconds(stepA * 30).UtcDateTime);

        var (validAtA, _) = TotpService.VerifyTotp(TestSecretBytes, codeForA, lastUsedStep: null, now: anchorA);
        validAtA.Should().BeTrue("the code is valid when the clock is at instant A");

        var anchorB = FixedInstant.AddDays(365);
        var (validAtB, _) = TotpService.VerifyTotp(TestSecretBytes, codeForA, lastUsedStep: null, now: anchorB);
        validAtB.Should().BeFalse(
            "the identical code must be rejected a year later — the verification depends on the injected " +
            "clock, not ambient UtcNow");
    }

    [Fact]
    public async Task SetAsync_stamps_the_exposure_write_with_the_injected_clock_instant()
    {
        var instanceId = Guid.NewGuid();
        var store = new RecordingStore();
        var (provider, clock) = BuildProvider(FixedInstant, store);
        await SeedPluginInstanceAsync(provider, instanceId);
        var deviceId = Guid.NewGuid();
        var owned = new FakeDeviceView();
        var ownership = owned.Index;
        owned.Own("device-1", new OwnedDevice(instanceId, deviceId, "light"));
        var metadata = new InfrastructurePluginDeviceMetadata(
            instanceId, Reeve.PluginAbstractions.PluginDeviceTypeScope.NoTypes, ownership,
            provider.GetRequiredService<IServiceScopeFactory>(), hostView: false);

        using var doc = JsonDocument.Parse("{\"exposed\":true}");
        await metadata.SetAsync(deviceId, doc, CancellationToken.None);

        store.WrittenAt.Should().Equal([FixedInstant],
            "the exposure-row timestamp must come from the injected ISystemClock, not ambient UtcNow");

        clock.UtcNow = FixedInstant.AddDays(3);
        await metadata.SetAsync(deviceId, doc, CancellationToken.None);
        store.WrittenAt.Should().Equal([FixedInstant, FixedInstant.AddDays(3)]);
    }

    private static async Task SeedPluginInstanceAsync(ServiceProvider provider, Guid instanceId)
    {
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginInstances.Add(new PluginInstance(instanceId, "test.plugin", "Test Plugin", isEnabled: true, createdAtUtc: FixedInstant.AddDays(-10)));
        await db.SaveChangesAsync();
    }

    private static (ServiceProvider Provider, TestClock Clock) BuildProvider(DateTimeOffset instant, IDeviceExposureMetadataStore store)
    {
        var services = new ServiceCollection();
        var databaseName = Guid.NewGuid().ToString();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(databaseName));
        var clock = new TestClock(instant);
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(store);
        return (services.BuildServiceProvider(), clock);
    }

    private sealed class RecordingStore : IDeviceExposureMetadataStore
    {
        public List<DateTimeOffset> WrittenAt { get; } = [];

        public Task<JsonDocument> SetKeyAsync(Guid logicalDeviceId, Guid owningPluginInstanceId, string key, string? valueJson, DateTimeOffset now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ReplacePluginKeysAsync(Guid logicalDeviceId, Guid pluginInstanceId, string? pluginMetadataJson, DateTimeOffset now, CancellationToken ct)
        {
            WrittenAt.Add(now);
            return Task.CompletedTask;
        }

        public Task<bool> ClearPluginKeysAsync(Guid logicalDeviceId, DateTimeOffset now, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
