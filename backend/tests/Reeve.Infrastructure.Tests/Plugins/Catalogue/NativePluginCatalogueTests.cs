using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using System.Text.Json.Nodes;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginPackaging.Loading;

namespace Reeve.Infrastructure.Tests.Plugins.Catalogue;

public sealed class NativePluginCatalogueTests : IDisposable
{
    private const string PoolType = "pool-fixture-json";
    private const string BlocksType = "blocks-only";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "catalogue-" + Guid.NewGuid().ToString("N"));
    private readonly string _installRoot = Path.Combine(Path.GetTempPath(), "catalogue-install-" + Guid.NewGuid().ToString("N"));
    private readonly LevelLog<InstalledPluginFiles> _log = new();

    public NativePluginCatalogueTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        if (Directory.Exists(_installRoot))
            Directory.Delete(_installRoot, recursive: true);
    }

    private NativePluginCatalogue Catalogue(
        PluginsOptions? options = null, IServiceScopeFactory? scopes = null, IHostRuntimeVersion? host = null)
    {
        options ??= new PluginsOptions { PluginsDirectory = _root };
        scopes ??= EmptyInstallRecords.Scopes();
        host ??= HostRuntimeVersion.Current;
        var loader = new InstalledPluginFiles(
            _log, scopes, Options.Create(options),
            host, new DatabaseTrustedKeysSource(scopes));
        return new NativePluginCatalogue(loader, _log, host, options);
    }

    private static string FloorAboveHost => $"{LoadedSdkVersion.Current.Major}.{LoadedSdkVersion.Current.Minor + 1}.0";

    private static int Runtime => HostRuntimeVersion.Current.Major;

    private static string InstallBuilds(string directory, string version, params (int Framework, string? Floor, bool Managed)[] builds)
    {
        Directory.CreateDirectory(directory);
        var source = PoolFixtureAssemblies.PathOf("PluginForPool");
        var manifest = DeclaredManifests.Of(source, PoolType, version);
        manifest.Remove("sha256");
        manifest.Remove("minSdkVersion");
        var declared = new JsonArray();
        foreach (var (framework, floor, managed) in builds)
        {
            var buildDirectory = Path.Combine(directory, $"net{framework}.0");
            Directory.CreateDirectory(buildDirectory);
            var path = Path.Combine(buildDirectory, "PluginForPool.dll");
            if (managed)
                File.Copy(source, path, overwrite: true);
            else
                File.WriteAllText(path, "not a managed assembly");
            var build = new JsonObject
            {
                ["targetFramework"] = $"net{framework}.0",
                ["sha256"] = new string('a', 64),
            };
            if (floor is not null)
                build["minSdkVersion"] = floor;
            declared.Add(build);
        }

        manifest["builds"] = declared;
        var manifestPath = Path.Combine(directory, InstalledPluginManifest.FileName);
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        return manifestPath;
    }

    private static readonly IReadOnlyDictionary<string, string?> PinnedAt1 = new Dictionary<string, string?> { [PoolType] = "1.0.0" };

    private static string InstallInto(string directory, string fixture, string pluginTypeId, string version = "1.0.0")
    {
        var source = PoolFixtureAssemblies.PathOf(fixture);
        Directory.CreateDirectory(directory);
        File.Copy(source, Path.Combine(directory, Path.GetFileName(source)), overwrite: true);
        return DeclaredManifests.Write(directory, source, pluginTypeId, version);
    }

    private static JsonObject Edit(string manifestPath, Action<JsonObject> change)
    {
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        change(manifest);
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        return manifest;
    }

    private static readonly IReadOnlyDictionary<string, string?> NoRecords = new Dictionary<string, string?>();

    [Fact]
    public void A_manifest_with_its_declaration_is_an_entry()
    {
        InstallInto(Path.Combine(_root, PoolType, "1.0.0"), "PluginForPool", PoolType);

        var scan = Catalogue().Scan(NoRecords);

        scan.Refusals.Should().BeEmpty();
        var entry = scan.Entries.Should().ContainSingle().Subject;
        entry.PluginTypeId.Should().Be(PoolType);
        entry.Version.Should().Be("1.0.0");
        Path.GetFileName(entry.AssemblyPath).Should().Be("PluginForPool.dll");
        var described = new PluginTypeDescriber().Describe(PoolFixtureAssemblies.PathOf("PluginForPool"), PoolType);
        PluginDeclarations.FirstDifference(PluginDeclarations.Of(described), entry.Declared).Should().BeNull();
    }

    [Fact]
    public void A_blocks_only_plugin_is_an_entry_without_a_factory()
    {
        InstallInto(Path.Combine(_root, BlocksType, "1.0.0"), "PluginWithBlocksOnly", BlocksType);

        var scan = Catalogue().Scan(NoRecords);

        scan.Refusals.Should().BeEmpty();
        var entry = scan.Entries.Should().ContainSingle().Subject;
        entry.Declared.Factory.Should().BeNull();
        entry.Declared.Parts.Blocks.Should().NotBeEmpty();
    }

    [Fact]
    public void A_manifest_without_a_declaration_is_refused_and_says_to_update()
    {
        var manifest = InstallInto(Path.Combine(_root, PoolType, "1.0.0"), "PluginForPool", PoolType);
        Edit(manifest, json => json.Remove(PluginDeclarationSchema.Member));

        var scan = Catalogue().Scan(NoRecords);

        scan.Entries.Should().BeEmpty();
        var refusal = scan.Refusals.Should().ContainSingle().Subject;
        refusal.Code.Should().Be(PluginManifestReasons.DeclarationMissing);
        refusal.PluginTypeId.Should().Be(PoolType);
        refusal.Problem.Should().Be(
            $"The plugin '{PoolType}' 1.0.0 was packed without its declaration. Update it to a release packed with Reeve.PluginDev 1.3.0 or later.");
    }

    [Fact]
    public void A_declaration_over_a_bound_is_refused()
    {
        var manifest = InstallInto(Path.Combine(_root, PoolType, "1.0.0"), "PluginForPool", PoolType);
        Edit(manifest, json => json[PluginDeclarationSchema.Member]!["factory"]!["displayName"] = new string('x', 2049));

        var scan = Catalogue().Scan(NoRecords);

        scan.Entries.Should().BeEmpty();
        var refusal = scan.Refusals.Should().ContainSingle().Subject;
        refusal.Code.Should().Be(PluginManifestReasons.InvalidDeclaration);
        refusal.PluginTypeId.Should().Be(PoolType);
        refusal.Problem.Should().Contain("declared.factory.displayName").And.NotContain(new string('x', 100));
    }

    [Fact]
    public async Task An_assembly_without_a_manifest_is_reported_and_not_an_entry()
    {
        var directory = Path.Combine(_root, "loose");
        Directory.CreateDirectory(directory);
        File.Copy(PoolFixtureAssemblies.PathOf("PluginForPool"), Path.Combine(directory, "Reeve.Plugins.Loose.dll"));

        var auditWriter = Substitute.For<IAuditWriter>();
        var scopes = new ServiceCollection()
            .AddSingleton(auditWriter)
            .AddDbContext<Reeve.Infrastructure.Persistence.ReeveDbContext>(
                options => Microsoft.EntityFrameworkCore.InMemoryDbContextOptionsExtensions.UseInMemoryDatabase(
                    options, "catalogue-audit-" + Guid.NewGuid().ToString("N")))
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

        var scan = Catalogue(scopes: scopes).Scan(NoRecords);

        scan.Entries.Should().BeEmpty();
        var refusal = scan.Refusals.Should().ContainSingle().Subject;
        refusal.Code.Should().Be(NativePluginRefusals.ManifestMissing);
        refusal.PluginTypeId.Should().BeNull();
        refusal.Problem.Should().Be(
            "The plugin assembly 'Reeve.Plugins.Loose.dll' has no reeve-plugin.json beside it and is not loaded. Pack the plugin with reeve-plugindev.");
        _log.Entries.Should().Contain(entry => entry.Level == LogLevel.Error && entry.Message.Contains("Reeve.Plugins.Loose.dll"));
        await Spin.UntilAsync(
            () => auditWriter.ReceivedCalls().Any(call => call.GetArguments()[0] is AuditEntry { Action: "plugin.load.rejected" }),
            because: "the rejection of the loose assembly is audited");
        var audited = auditWriter.ReceivedCalls()
            .Select(call => call.GetArguments()[0])
            .OfType<AuditEntry>()
            .Single(entry => entry.Action == "plugin.load.rejected");
        audited.EntityType.Should().Be("PluginType");
        System.Text.Json.JsonSerializer.Serialize(audited.Metadata).Should().Contain("Reeve.Plugins.Loose.dll");
    }

    [Fact]
    public void An_entry_assembly_removed_after_the_manifest_was_written_is_refused_by_name()
    {
        var directory = Path.Combine(_root, PoolType, "1.0.0");
        InstallInto(directory, "PluginForPool", PoolType);
        var manifest = InstalledPluginManifest.TryRead(directory)!;
        File.Delete(Path.Combine(directory, "PluginForPool.dll"));

        var reading = Catalogue().Read(manifest);

        var refused = reading.Should().BeOfType<NativeEntryReading.Refused>().Subject;
        refused.Refusal.Code.Should().Be(NativePluginRefusals.EntryDllMissing);
        refused.Refusal.Problem.Should().Be(
            $"The entry assembly 'PluginForPool.dll' of the plugin '{PoolType}' 1.0.0 is missing. Reinstall the plugin.");
    }

    [Fact]
    public void An_assembly_beside_an_unreadable_manifest_is_neither_loaded_nor_reported_as_missing_its_manifest()
    {
        var directory = Path.Combine(_root, "broken", "1.0.0");
        Directory.CreateDirectory(directory);
        File.Copy(PoolFixtureAssemblies.PathOf("PluginForPool"), Path.Combine(directory, "Reeve.Plugins.Broken.dll"));
        File.WriteAllText(Path.Combine(directory, InstalledPluginManifest.FileName), "{ not json");

        var scan = Catalogue().Scan(NoRecords);

        scan.Entries.Should().BeEmpty();
        scan.Refusals.Should().BeEmpty();
        _log.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains(InstalledPluginManifest.FileName));
    }

    [Fact]
    public void The_pinned_version_is_the_entry_when_two_versions_are_installed()
    {
        InstallInto(Path.Combine(_root, PoolType, "1.0.0"), "PluginForPool", PoolType, "1.0.0");
        InstallInto(Path.Combine(_root, PoolType, "2.0.0"), "PluginForPool", PoolType, "2.0.0");

        var scan = Catalogue().Scan(new Dictionary<string, string?> { [PoolType] = "1.0.0" });

        scan.Refusals.Should().BeEmpty();
        var entry = scan.Entries.Should().ContainSingle().Subject;
        entry.Version.Should().Be("1.0.0");
        entry.DirectoryPath.Should().EndWith("1.0.0");
    }

    [Fact]
    public void An_unrecorded_type_under_the_separate_install_root_is_refused_as_before()
    {
        var bundled = Path.Combine(_root, "bundled");
        Directory.CreateDirectory(bundled);
        var directory = Path.Combine(_installRoot, Guid.NewGuid().ToString("D"), "1.0.0");
        InstallInto(directory, "PluginForPool", PoolType);
        var options = new PluginsOptions { PluginsDirectory = bundled, CustomPluginsDirectory = _installRoot };

        var scan = Catalogue(options).Scan(NoRecords);

        scan.Entries.Should().BeEmpty();
        var refusal = scan.Refusals.Should().ContainSingle().Subject;
        refusal.Code.Should().Be(NativePluginRefusals.NoInstallRecord);
        refusal.PluginTypeId.Should().Be(PoolType);
        Directory.Exists(directory).Should().BeFalse();
    }

    [Fact]
    public void A_pinned_version_that_is_not_on_disk_is_refused_without_an_occurrence_version()
    {
        InstallInto(Path.Combine(_root, PoolType, "2.0.0"), "PluginForPool", PoolType, "2.0.0");

        var scan = Catalogue().Scan(new Dictionary<string, string?> { [PoolType] = "1.0.0" });

        var refusal = scan.Refusals.Should().ContainSingle().Subject;
        refusal.Code.Should().Be(NativePluginRefusals.PinnedVersionMissing);
        refusal.OccurrenceVersion.Should().BeNull();
    }

    [Fact]
    public void A_selected_entry_assembly_that_is_gone_is_refused_without_an_occurrence_version()
    {
        var directory = Path.Combine(_root, PoolType, "1.0.0");
        InstallInto(directory, "PluginForPool", PoolType);
        File.Delete(Path.Combine(directory, "PluginForPool.dll"));

        var scan = Catalogue().Scan(new Dictionary<string, string?> { [PoolType] = "1.0.0" });

        var refusal = scan.Refusals.Should().ContainSingle().Subject;
        refusal.Code.Should().Be(NativePluginRefusals.EntryDllMissing);
        refusal.OccurrenceVersion.Should().BeNull();
    }

    [Fact]
    public void An_entry_that_is_not_a_managed_assembly_is_refused_at_the_pinned_version()
    {
        var directory = Path.Combine(_root, PoolType, "1.0.0");
        InstallInto(directory, "PluginForPool", PoolType);
        File.WriteAllText(Path.Combine(directory, "PluginForPool.dll"), "not a managed assembly");

        var scan = Catalogue().Scan(new Dictionary<string, string?> { [PoolType] = "1.0.0" });

        var refusal = scan.Refusals.Should().ContainSingle().Subject;
        refusal.Code.Should().Be(NativePluginRefusals.NotManagedAssembly);
        refusal.OccurrenceVersion.Should().Be("1.0.0");
    }

    [Fact]
    public void A_signature_refused_for_missing_signing_information_carries_no_occurrence_version()
    {
        InstallInto(Path.Combine(_root, PoolType, "1.0.0"), "PluginForPool", PoolType);
        var options = new PluginsOptions { PluginsDirectory = _root, RequireSignature = true };

        var scan = Catalogue(options).Scan(new Dictionary<string, string?> { [PoolType] = "1.0.0" });

        scan.Entries.Should().BeEmpty();
        var refusal = scan.Refusals.Should().ContainSingle().Subject;
        refusal.Code.Should().Be(NativePluginRefusals.SignatureRejected);
        refusal.OccurrenceVersion.Should().BeNull("a missing signing record says nothing about the artifact");
    }

    [Fact]
    public void A_refusal_of_the_manifest_s_own_content_carries_its_version()
    {
        var manifest = InstallInto(Path.Combine(_root, PoolType, "1.0.0"), "PluginForPool", PoolType);
        Edit(manifest, json => json.Remove(PluginDeclarationSchema.Member));

        var scan = Catalogue().Scan(NoRecords);

        scan.Refusals.Should().ContainSingle().Which.OccurrenceVersion.Should().Be("1.0.0");
    }

    [Fact]
    public void The_build_the_runtime_selects_is_the_one_looked_at_and_never_the_one_it_cannot_run()
    {
        InstallBuilds(Path.Combine(_root, PoolType, "1.0.0"), "1.0.0", (Runtime, "1.0.0", false), (Runtime + 1, "1.0.0", true));

        var scan = Catalogue().Scan(PinnedAt1);

        scan.Entries.Should().BeEmpty();
        var refusal = scan.Refusals.Should().ContainSingle().Subject;
        refusal.Code.Should().Be(NativePluginRefusals.NotManagedAssembly);
        refusal.OccurrenceVersion.Should().Be("1.0.0");
    }

    [Theory]
    [InlineData(false, NativePluginRefusals.NotManagedAssembly)]
    [InlineData(true, null)]
    public void Hot_registration_looks_at_the_selected_build_and_never_at_the_one_beside_it(bool selectedIsManaged, string? refusedAs)
    {
        var directory = Path.Combine(_root, PoolType, "1.0.0");
        InstallBuilds(directory, "1.0.0", (Runtime, "1.0.0", selectedIsManaged), (Runtime + 1, "1.0.0", !selectedIsManaged));
        var catalogue = Catalogue();
        var manifest = InstalledPluginManifest.TryRead(directory)!;

        var entry = catalogue.Read(manifest).Should().BeOfType<NativeEntryReading.Found>().Subject.Entry;
        var refusal = catalogue.VerifyForRegistration(manifest, entry);

        entry.AssemblyPath.Should().Contain($"net{Runtime}.0");
        refusal?.Code.Should().Be(refusedAs);
        (refusal is null).Should().Be(refusedAs is null);
    }

    [Fact]
    public void A_build_beside_the_selected_one_is_never_opened()
    {
        InstallBuilds(Path.Combine(_root, PoolType, "1.0.0"), "1.0.0", (Runtime, "1.0.0", true), (Runtime + 1, "1.0.0", false));

        var scan = Catalogue().Scan(PinnedAt1);

        scan.Refusals.Should().BeEmpty();
        var entry = scan.Entries.Should().ContainSingle().Subject;
        entry.AssemblyPath.Should().Contain($"net{Runtime}.0");
    }

    [Fact]
    public void A_release_none_of_whose_builds_the_runtime_can_run_is_refused_and_names_the_runtime_it_needs()
    {
        var directory = Path.Combine(_root, PoolType, "1.0.0");
        InstallBuilds(directory, "1.0.0", (Runtime + 1, "1.0.0", true));

        var scan = Catalogue().Scan(PinnedAt1);
        var read = Catalogue().Read(InstalledPluginManifest.TryRead(directory)!);

        scan.Entries.Should().BeEmpty();
        var refusal = scan.Refusals.Should().ContainSingle().Subject;
        refusal.Code.Should().Be("target_framework_unsupported");
        refusal.OccurrenceVersion.Should().Be("1.0.0");
        refusal.Problem.Should().Contain($"requires .NET {Runtime + 1}");
        var refused = read.Should().BeOfType<NativeEntryReading.Refused>().Subject;
        refused.Refusal.Code.Should().Be("target_framework_unsupported");
        refused.Refusal.Problem.Should().Be(refusal.Problem);
    }

    [Fact]
    public void A_release_whose_floors_the_host_misses_is_refused_under_enforce()
    {
        var directory = Path.Combine(_root, PoolType, "1.0.0");
        InstallBuilds(directory, "1.0.0", (Runtime, FloorAboveHost, true));
        var host = new HostRuntimeVersion(Runtime);

        var scan = Catalogue(host: host).Scan(PinnedAt1);
        var read = Catalogue(host: host).Read(InstalledPluginManifest.TryRead(directory)!);

        scan.Entries.Should().BeEmpty();
        var refusal = scan.Refusals.Should().ContainSingle().Subject;
        refusal.Code.Should().Be("sdk_too_old");
        refusal.Problem.Should().StartWith("sdk_too_old:").And.Contain(FloorAboveHost);
        read.Should().BeOfType<NativeEntryReading.Refused>().Which.Refusal.Code.Should().Be("sdk_too_old");
    }

    private static void SignWithTheRetiredAlgorithm(string manifestPath, bool dropDeclaration, bool perBuild)
    {
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        var signature = Convert.ToBase64String(new byte[64]);
        if (perBuild)
            foreach (var build in manifest["builds"]!.AsArray())
                build!["signature"] = signature;
        else
            manifest["signature"] = signature;
        if (dropDeclaration)
            manifest.Remove("declared");
        File.WriteAllText(manifestPath, manifest.ToJsonString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_pre_split_install_is_refused_with_the_named_reason_and_never_loaded(bool dropDeclaration)
    {
        var directory = Path.Combine(_root, PoolType, "1.0.0");
        var manifestPath = InstallBuilds(directory, "1.0.0", (Runtime, "1.0.0", true));
        SignWithTheRetiredAlgorithm(manifestPath, dropDeclaration, perBuild: true);
        var host = new HostRuntimeVersion(Runtime, null, WarnOnFloor: true);

        var scan = Catalogue(host: host).Scan(PinnedAt1);
        var read = Catalogue(host: host).Read(InstalledPluginManifest.TryRead(directory)!);

        scan.Entries.Should().BeEmpty();
        var refusal = scan.Refusals.Should().ContainSingle().Subject;
        refusal.Code.Should().Be("signature_retired");
        refusal.Problem.Should().Contain("Update the plugin");
        refusal.UpgradeHostCures.Should().BeFalse();
        read.Should().BeOfType<NativeEntryReading.Refused>().Which.Refusal.Code.Should().Be("signature_retired");
    }

    [Fact]
    public void The_same_install_without_the_retired_signature_is_not_refused_for_it()
    {
        var directory = Path.Combine(_root, PoolType, "1.0.0");
        InstallBuilds(directory, "1.0.0", (Runtime, "1.0.0", true));

        var scan = Catalogue(host: new HostRuntimeVersion(Runtime)).Scan(PinnedAt1);

        scan.Refusals.Select(r => r.Code).Should().NotContain("signature_retired");
        scan.Entries.Should().ContainSingle();
    }

    public static TheoryData<string?, int, string, bool> RefusalsAndCurability()
    {
        var sdk = LoadedSdkVersion.Current;
        var runtime = HostRuntimeVersion.Current.Major;
        return new TheoryData<string?, int, string, bool>
        {
            { $"{sdk.Major}.{sdk.Minor + 1}.0", runtime, "sdk_too_old", true },
            { $"{sdk.Major + 1}.0.0", runtime, "sdk_major_mismatch", true },
            { $"{sdk.Major - 1}.9.0", runtime, "sdk_major_mismatch", false },
            { null, runtime, "sdk_floor_missing", false },
            { $"{sdk.Major}.0.0", runtime + 50, "target_framework_unsupported", true },
        };
    }

    [Theory]
    [MemberData(nameof(RefusalsAndCurability))]
    public void A_refusal_carries_whether_a_host_upgrade_cures_it_at_boot_and_at_hot_registration(
        string? floor, int framework, string code, bool upgradeCures)
    {
        var directory = Path.Combine(_root, PoolType, "1.0.0");
        InstallBuilds(directory, "1.0.0", (framework, floor, true));
        var host = new HostRuntimeVersion(Runtime);

        var scan = Catalogue(host: host).Scan(PinnedAt1);
        var read = Catalogue(host: host).Read(InstalledPluginManifest.TryRead(directory)!);

        var boot = scan.Refusals.Should().ContainSingle().Subject;
        var hot = read.Should().BeOfType<NativeEntryReading.Refused>().Which.Refusal;
        boot.Code.Should().Be(code);
        hot.Code.Should().Be(code);
        boot.UpgradeHostCures.Should().Be(upgradeCures);
        hot.UpgradeHostCures.Should().Be(upgradeCures);
    }

    [Fact]
    public void Under_warn_the_same_release_is_looked_at_instead_of_refused()
    {
        InstallBuilds(Path.Combine(_root, PoolType, "1.0.0"), "1.0.0", (Runtime, FloorAboveHost, false));
        var host = new HostRuntimeVersion(Runtime, WarnOnFloor: true);

        var scan = Catalogue(host: host).Scan(PinnedAt1);

        scan.Refusals.Should().ContainSingle().Which.Code.Should().Be(NativePluginRefusals.NotManagedAssembly);
    }

    [Fact]
    public void Under_warn_a_release_whose_floors_the_host_misses_is_an_entry()
    {
        InstallBuilds(Path.Combine(_root, PoolType, "1.0.0"), "1.0.0", (Runtime, FloorAboveHost, true));
        var host = new HostRuntimeVersion(Runtime, WarnOnFloor: true);

        var scan = Catalogue(host: host).Scan(PinnedAt1);

        scan.Refusals.Should().BeEmpty();
        scan.Entries.Should().ContainSingle();
    }

    [Fact]
    public void A_dev_drop_with_no_installation_record_is_not_refused_for_missing_signing_information()
    {
        InstallInto(Path.Combine(_root, PoolType, "1.0.0"), "PluginForPool", PoolType);
        var options = new PluginsOptions { PluginsDirectory = _root, RequireSignature = true };

        var scan = Catalogue(options).Scan(NoRecords);

        scan.Refusals.Should().BeEmpty();
        scan.Entries.Should().ContainSingle();
    }

    [Fact]
    public void Verification_without_RequireSignature_never_needs_the_installation_record()
    {
        var directory = Path.Combine(_root, PoolType, "1.0.0");
        InstallInto(directory, "PluginForPool", PoolType);
        var noDatabase = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var catalogue = Catalogue(scopes: noDatabase);
        var manifest = InstalledPluginManifest.TryRead(directory)!;
        var entry = catalogue.Read(manifest).Should().BeOfType<NativeEntryReading.Found>().Subject.Entry;

        catalogue.VerifyForRegistration(manifest, entry).Should().BeNull();
    }

    [Fact]
    public void The_highest_version_is_the_entry_when_no_version_is_pinned()
    {
        InstallInto(Path.Combine(_root, PoolType, "1.0.0"), "PluginForPool", PoolType, "1.0.0");
        InstallInto(Path.Combine(_root, PoolType, "2.0.0"), "PluginForPool", PoolType, "2.0.0");

        var scan = Catalogue().Scan(NoRecords);

        scan.Refusals.Should().BeEmpty();
        scan.Entries.Should().ContainSingle().Which.Version.Should().Be("2.0.0");
    }

    [Fact]
    public void An_entry_carries_its_assembly_its_declaration_and_the_hosts_its_manifest_requests()
    {
        var directory = Path.Combine(_root, PoolType, "1.0.0");
        var manifest = InstallInto(directory, "PluginForPool", PoolType);
        Edit(manifest, json => json["hosts"] = new JsonArray("example.org"));

        var scan = Catalogue().Scan(NoRecords);

        var entry = scan.Entries.Should().ContainSingle().Subject;
        entry.AssemblyPath.Should().Be(Path.GetFullPath(Path.Combine(directory, "PluginForPool.dll")));
        entry.PluginTypeId.Should().Be(PoolType);
        entry.RequestedFallback.Hosts.Should().Equal("example.org");
        entry.Declared.Parts.Blocks.Should().Contain(block => block.BlockTypeId == "pool-fixture.echo");
    }

    [Fact]
    public void A_recorded_type_under_the_separate_install_root_is_an_entry()
    {
        var bundled = Path.Combine(_root, "bundled");
        Directory.CreateDirectory(bundled);
        InstallInto(Path.Combine(_installRoot, Guid.NewGuid().ToString("D"), "1.0.0"), "PluginForPool", PoolType);
        var options = new PluginsOptions { PluginsDirectory = bundled, CustomPluginsDirectory = _installRoot };

        var scan = Catalogue(options).Scan(PinnedAt1);

        scan.Refusals.Should().BeEmpty();
        scan.Entries.Should().ContainSingle().Which.PluginTypeId.Should().Be(PoolType);
    }

    [Fact]
    public void A_root_named_twice_is_scanned_once()
    {
        InstallInto(Path.Combine(_root, PoolType, "1.0.0"), "PluginForPool", PoolType);
        var options = new PluginsOptions { PluginsDirectory = _root, CustomPluginsDirectory = _root };

        var scan = Catalogue(options).Scan(NoRecords);

        scan.Refusals.Should().BeEmpty();
        scan.Entries.Should().ContainSingle();
    }

    [Fact]
    public void A_recorded_type_is_untouched_while_an_unrecorded_one_beside_it_is_removed()
    {
        var bundled = Path.Combine(_root, "bundled");
        Directory.CreateDirectory(bundled);
        var repository = Guid.NewGuid().ToString("D");
        InstallInto(Path.Combine(_installRoot, repository, "1.0.0"), "PluginForPool", PoolType, "1.0.0");
        InstallInto(Path.Combine(_installRoot, repository, "2.0.0"), "PluginForPool", PoolType, "2.0.0");
        var unrecorded = Path.Combine(_installRoot, Guid.NewGuid().ToString("D"), "1.0.0");
        InstallInto(unrecorded, "PluginWithBlocksOnly", BlocksType);
        var options = new PluginsOptions { PluginsDirectory = bundled, CustomPluginsDirectory = _installRoot };

        var scan = Catalogue(options).Scan(PinnedAt1);

        Directory.Exists(Path.Combine(_installRoot, repository, "1.0.0")).Should().BeTrue();
        Directory.Exists(Path.Combine(_installRoot, repository, "2.0.0")).Should().BeTrue("retention prunes a recorded type after an update, the scan never does");
        Directory.Exists(unrecorded).Should().BeFalse();
        scan.Entries.Should().ContainSingle().Which.Version.Should().Be("1.0.0");
        scan.Refusals.Should().ContainSingle().Which.Code.Should().Be(NativePluginRefusals.NoInstallRecord);
    }

    [Fact]
    public void A_bundled_directory_is_never_judged_by_the_install_record()
    {
        var bundled = Path.Combine(_root, "bundled");
        var directory = Path.Combine(bundled, PoolType, "1.0.0");
        InstallInto(directory, "PluginForPool", PoolType);
        Directory.CreateDirectory(_installRoot);
        var options = new PluginsOptions { PluginsDirectory = bundled, CustomPluginsDirectory = _installRoot };

        var scan = Catalogue(options).Scan(NoRecords);

        Directory.Exists(directory).Should().BeTrue("bundled plugins ship in the image and have no installation record by design");
        scan.Refusals.Should().BeEmpty();
        scan.Entries.Should().ContainSingle();
    }

    [Fact]
    public void A_stray_manifest_above_the_version_level_removes_no_recorded_version()
    {
        var bundled = Path.Combine(_root, "bundled");
        Directory.CreateDirectory(bundled);
        var repository = Path.Combine(_installRoot, Guid.NewGuid().ToString("D"));
        var recorded = Path.Combine(repository, "1.0.0");
        InstallInto(recorded, "PluginForPool", PoolType);
        File.WriteAllText(
            Path.Combine(repository, InstalledPluginManifest.FileName),
            """{ "pluginTypeId": "stray", "version": "0.1.0", "displayName": "S", "dllAssetName": "Reeve.Plugins.S.dll" }""");
        var options = new PluginsOptions { PluginsDirectory = bundled, CustomPluginsDirectory = _installRoot };

        Catalogue(options).Scan(PinnedAt1);

        Directory.Exists(recorded).Should().BeTrue();
    }

    [Fact]
    public void A_wasm_install_is_neither_an_entry_nor_a_refusal()
    {
        var directory = Path.Combine(_root, "wasmy", "1.0.0");
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, InstalledPluginManifest.FileName),
            """{"pluginTypeId":"wasmy","version":"1.0.0","loader":"wasm","moduleAssetName":"wasmy.wasm","abiVersion":"1.0.0"}""");
        File.WriteAllBytes(Path.Combine(directory, "wasmy.wasm"), [0x00, 0x61, 0x73, 0x6D]);

        var scan = Catalogue().Scan(new Dictionary<string, string?> { ["wasmy"] = "1.0.0" });

        scan.Entries.Should().BeEmpty();
        scan.Refusals.Should().BeEmpty();
    }

    [Fact]
    public void An_assembly_below_a_manifest_install_is_not_reported_as_an_assembly_without_a_manifest()
    {
        var directory = Path.Combine(_root, "repo", "1.0.0");
        var manifest = InstallInto(directory, "PluginForPool", PoolType);
        Edit(manifest, json => json["dllAssetName"] = "Missing.dll");
        var nested = Path.Combine(directory, "dependencies");
        Directory.CreateDirectory(nested);
        File.Copy(PoolFixtureAssemblies.PathOf("PluginForPool"), Path.Combine(nested, "Reeve.Plugins.Dependency.dll"));

        var scan = Catalogue().Scan(PinnedAt1);

        scan.Entries.Should().BeEmpty();
        scan.Refusals.Should().ContainSingle().Which.Code.Should().Be(NativePluginRefusals.EntryDllMissing);
    }

    [Fact]
    public void A_version_that_is_kept_but_not_selected_logs_no_error_for_its_refused_deployment()
    {
        var refusedDeployment = JsonNode.Parse("""{ "schemaVersion": 1, "workloads": [ { "id": "" } ] }""")!;
        var kept = InstallInto(Path.Combine(_root, PoolType, "1.0.0"), "PluginForPool", PoolType, "1.0.0");
        Edit(kept, json => json["deployment"] = refusedDeployment.DeepClone());
        InstallInto(Path.Combine(_root, PoolType, "2.0.0"), "PluginForPool", PoolType, "2.0.0");

        Catalogue().Scan(new Dictionary<string, string?> { [PoolType] = "2.0.0" });

        _log.Entries.Where(entry => entry.Level >= LogLevel.Error).Should().BeEmpty();
    }

    [Fact]
    public void The_selected_version_logs_its_refused_deployment_at_error()
    {
        var refusedDeployment = JsonNode.Parse("""{ "schemaVersion": 1, "workloads": [ { "id": "" } ] }""")!;
        InstallInto(Path.Combine(_root, PoolType, "1.0.0"), "PluginForPool", PoolType, "1.0.0");
        var selected = InstallInto(Path.Combine(_root, PoolType, "2.0.0"), "PluginForPool", PoolType, "2.0.0");
        Edit(selected, json => json["deployment"] = refusedDeployment.DeepClone());

        Catalogue().Scan(new Dictionary<string, string?> { [PoolType] = "2.0.0" });

        _log.Entries.Where(entry => entry.Level >= LogLevel.Error).Should().ContainSingle()
            .Which.Message.Should().Contain("2.0.0").And.Contain("REFUSES");
    }
}
