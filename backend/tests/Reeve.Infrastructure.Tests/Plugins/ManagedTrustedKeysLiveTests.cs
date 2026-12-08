using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Tests.Configuration.Managed;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ManagedTrustedKeysLiveTests : IDisposable
{
    private const string Framework = "net11.0";
    private static readonly string OtherKey = Convert.ToBase64String(new byte[1952]);

    private readonly ManagedHarness harness = new();
    private readonly string dir = Path.Combine(Path.GetTempPath(), "reeve-managed-keys-" + Guid.NewGuid().ToString("N"));
    private readonly MlDsaTestKey key = new();

    public void Dispose()
    {
        harness.Dispose();
        key.Dispose();
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    private string PublicKey => key.PublicKeyBase64;

    private static string Document(string trusted, string revoked) =>
        "{ \"Managed\": { \"TrustedKeys\": { \"Trusted\": [" + trusted + "], \"Revoked\": [" + revoked + "] } } }";

    private static string Entry(string key, string? signer = null) =>
        "{ \"Key\": \"" + key + "\"" + (signer is null ? "" : ", \"Signer\": \"" + signer + "\"") + " }";

    private async Task BootAsync(string trusted, string revoked)
    {
        harness.Write("trusted-keys.json", Document(trusted, revoked));
        harness.BootTrustedKeys();
        await harness.ValidateAsync();
    }

    private async Task<(bool Verifies, string? Rejected)> VerifiesAsync(bool throughRepository = false)
    {
        Directory.CreateDirectory(dir);
        var dll = Path.Combine(dir, "Reeve.Plugins.Acme.dll");
        File.WriteAllText(dll, "dll-content");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(dll))).ToLowerInvariant();
        var unsigned = $$"""{"pluginTypeId":"acme","version":"1.0.0","dllAssetName":"Reeve.Plugins.Acme.dll","builds":[{"targetFramework":"{{Framework}}","sha256":"{{hash}}","minSdkVersion":"1.0.0"}]}""";
        var root = JsonNode.Parse(unsigned)!.AsObject();
        root["builds"]![0]!["signature"] = key.SignBuild(unsigned, Framework, dir, "Reeve.Plugins.Acme.dll");
        var manifest = root.ToJsonString();
        var installation = new PluginInstallation(Guid.NewGuid(), "acme", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        installation.SetSignature(throughRepository ? SignatureStatus.Unsigned : SignatureStatus.Verified, throughRepository ? null : PublicKey);
        installation.SetArtifactSnapshot(new string('a', 64), manifest);
        var repository = throughRepository
            ? new PluginRepository(Guid.NewGuid(), "acme/plugins", "Acme", null, true, PluginRepositoryProvider.GitHub, Guid.NewGuid(), DateTimeOffset.UnixEpoch)
            : null;

        var trusted = await harness.TrustedKeys.ReadAsync();
        var info = InstalledPluginFiles.SigningInfoOf(
            installation, manifest, repository, trusted,
            new PluginEntry.Resolved(dll) { Build = Reeve.PluginPackaging.PluginBuildsReader.Read(manifest).Builds.Single() });
        var loader = new InstalledPluginFiles(
            NullLogger<InstalledPluginFiles>.Instance, Substitute.For<IServiceScopeFactory>(),
            Options.Create(new PluginsOptions { RequireSignature = true }), HostRuntimeVersion.Current, trustedKeysSource: harness.TrustedKeys);
        var map = new Dictionary<string, InstalledPluginFiles.DllSigningInfo> { [Path.GetFullPath(dll)] = info! };
        return (loader.VerifyAssemblySignature(dll, map, "acme", out var rejected), rejected);
    }

    [Fact]
    public async Task The_declared_lists_answer_the_reader_seam_from_the_snapshot()
    {
        await BootAsync(Entry(PublicKey, "reeve"), Entry(OtherKey));

        var config = await harness.TrustedKeys.ReadAsync();

        config.Trusted.Should().ContainSingle().Which.Should().Be(new TrustedKeyEntry(PublicKey, "reeve", null));
        config.Revoked.Should().Equal(OtherKey);
    }

    [Fact]
    public async Task A_key_added_to_Revoked_stops_a_stored_installation_key_verifying_on_the_next_read_without_a_restart()
    {
        await BootAsync(Entry(OtherKey), "");
        (await VerifiesAsync()).Verifies.Should().BeTrue("the stored installation key is not revoked");

        harness.Write("trusted-keys.json", Document(Entry(OtherKey), Entry(PublicKey)));
        harness.Poll();

        (await VerifiesAsync()).Verifies.Should().BeFalse("the declared revocation is read on the next call");
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_declared_key_verifies_a_release_of_a_repository_without_a_pinned_key_and_stops_after_its_removal()
    {
        await BootAsync(Entry(PublicKey, "reeve"), "");
        (await VerifiesAsync(throughRepository: true)).Verifies.Should().BeTrue("the declared key signed the release");

        harness.Write("trusted-keys.json", Document(Entry(OtherKey), ""));
        harness.Poll();

        (await VerifiesAsync(throughRepository: true)).Verifies.Should().BeFalse("the key is no longer declared");
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_revocation_in_the_same_change_as_an_unrelated_error_is_not_applied_and_the_alert_is_raised_until_the_file_is_fixed()
    {
        await BootAsync(Entry(OtherKey), "");
        (await VerifiesAsync()).Verifies.Should().BeTrue();

        harness.Write("trusted-keys.json", Document(Entry(OtherKey) + "," + Entry("not-a-key-at-all"), Entry(PublicKey)));
        harness.Poll();

        (await VerifiesAsync()).Verifies.Should().BeTrue("no part of an invalid change is applied, the revocation included");
        (await harness.TrustedKeys.ReadAsync()).Revoked.Should().BeEmpty();
        harness.Error!.Feature.Should().Be(FeatureKeys.TrustedKeys);
        harness.Error.Reason.Should().Contain("Trusted:1:Key").And.NotContain("not-a-key-at-all");

        harness.Write("trusted-keys.json", Document(Entry(OtherKey), Entry(PublicKey)));
        harness.Poll();

        (await VerifiesAsync()).Verifies.Should().BeFalse("the corrected file applies the revocation");
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_reload_signals_the_key_change_only_after_the_new_lists_are_in_force()
    {
        await BootAsync(Entry(PublicKey), "");
        var seen = new List<IReadOnlyList<string>>();
        using var subscription = harness.Provider!.GetRequiredService<ITrustedKeysRevalidationSignal>()
            .ListenForKeyChanges(() => seen.Add(harness.TrustedKeys.ReadAsync().GetAwaiter().GetResult().Revoked.ToArray()));

        harness.Write("trusted-keys.json", Document(Entry(OtherKey), Entry(PublicKey)));
        harness.Poll();

        seen.Should().ContainSingle().Which.Should().Equal(PublicKey);
    }

    [Fact]
    public async Task A_key_spelled_with_bits_beyond_the_key_is_refused_so_it_cannot_slip_past_a_revocation()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        var spelled = PublicKey[..^2] + alphabet[alphabet.IndexOf(PublicKey[^2]) | 1] + "=";
        spelled.Should().NotBe(PublicKey);
        harness.Write("trusted-keys.json", Document(Entry(OtherKey), Entry(spelled)));
        harness.BootTrustedKeys();

        var boot = () => harness.ValidateAsync();

        (await boot.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("Revoked:0:Key").And.NotContain(spelled);
    }

    [Fact]
    public async Task The_file_disappearing_while_running_keeps_the_last_lists_and_raises_the_alert()
    {
        await BootAsync(Entry(PublicKey, "reeve"), Entry(OtherKey));

        harness.Delete("trusted-keys.json");
        harness.Poll();

        var config = await harness.TrustedKeys.ReadAsync();
        config.Trusted.Should().ContainSingle().Which.PublicKeyMlDsa65.Should().Be(PublicKey);
        config.Revoked.Should().Equal(OtherKey);
        harness.Error!.Feature.Should().Be(FeatureKeys.TrustedKeys);
    }

    [Fact]
    public async Task Reading_before_the_lists_are_started_fails_with_its_own_exception_and_not_an_invalid_operation()
    {
        harness.Write("trusted-keys.json", Document(Entry(PublicKey), ""));
        harness.BootTrustedKeys();

        var read = () => harness.TrustedKeys.ReadAsync();

        await read.Should().ThrowExactlyAsync<TrustedKeysNotReadException>();
    }

    [Fact]
    public async Task A_key_removed_from_Trusted_without_being_revoked_blocks_nothing_that_was_already_installed()
    {
        await BootAsync(Entry(PublicKey), "");
        harness.Write("trusted-keys.json", Document(Entry(OtherKey), ""));
        harness.Poll();

        (await harness.TrustedKeys.ReadAsync()).Trusted.Select(t => t.PublicKeyMlDsa65).Should().Equal(OtherKey);
        (await VerifiesAsync()).Verifies.Should().BeTrue("a key that is merely no longer trusted is not on the blocklist");
    }

    [Fact]
    public async Task An_invalid_change_keeps_the_last_valid_lists_and_reports_without_the_value()
    {
        await BootAsync(Entry(OtherKey), "");

        harness.Write("trusted-keys.json", Document(Entry(OtherKey), Entry("not-a-key-at-all")));
        harness.Poll();

        (await harness.TrustedKeys.ReadAsync()).Revoked.Should().BeEmpty();
        harness.Error!.Feature.Should().Be(FeatureKeys.TrustedKeys);
        harness.Error.Reason.Should().Contain("Revoked:0:Key").And.NotContain("not-a-key-at-all");
    }

    [Fact]
    public async Task A_malformed_key_at_boot_stops_the_host_naming_the_entry_and_not_the_value()
    {
        harness.Write("trusted-keys.json", Document(Entry("not-a-key-at-all"), ""));
        harness.BootTrustedKeys();

        var boot = () => harness.ValidateAsync();

        (await boot.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("Trusted:0:Key").And.NotContain("not-a-key-at-all");
    }

    [Fact]
    public async Task A_misspelled_setting_is_refused_by_name()
    {
        harness.Write("trusted-keys.json", """{ "Managed": { "TrustedKeys": { "Trustd": [ { "Key": "x" } ] } } }""");
        harness.BootTrustedKeys();

        var boot = () => harness.ValidateAsync();

        (await boot.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("Trustd");
    }

    [Fact]
    public async Task The_managed_feature_is_not_writable_and_is_reported_as_managed()
    {
        await BootAsync(Entry(PublicKey), "");

        var feature = harness.Provider!.GetRequiredService<IFeatureConfig<TrustedKeysConfig>>();

        feature.IsManaged.Should().BeTrue();
        feature.Invoking(f => f.EnsureWritable()).Should().Throw<FeatureManagedException>().Which.Feature.Should().Be(FeatureKeys.TrustedKeys);
        harness.Provider!.GetRequiredService<IManagedFeatures>().Keys.Should().Equal(FeatureKeys.TrustedKeys);
    }
}
