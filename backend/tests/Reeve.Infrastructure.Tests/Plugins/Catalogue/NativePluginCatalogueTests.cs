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
using Reeve.PluginHost.Protocol.Plugins.Declarations;
using System.Text.Json.Nodes;

namespace Reeve.Infrastructure.Tests.Plugins.Catalogue;

public sealed class NativePluginCatalogueTests : IDisposable
{
    private const string PoolType = "pool-fixture-json";
    private const string BlocksType = "blocks-only";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "catalogue-" + Guid.NewGuid().ToString("N"));
    private readonly string _installRoot = Path.Combine(Path.GetTempPath(), "catalogue-install-" + Guid.NewGuid().ToString("N"));
    private readonly LevelLog<PluginLoader> _log = new();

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

    private NativePluginCatalogue Catalogue(PluginsOptions? options = null, IServiceScopeFactory? scopes = null)
    {
        options ??= new PluginsOptions { PluginsDirectory = _root };
        scopes ??= EmptyInstallRecords.Scopes();
        var loader = new PluginLoader(
            _log, scopes, Options.Create(options), Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
            HostRuntimeVersion.Current, new DatabaseTrustedKeysSource(scopes));
        return new NativePluginCatalogue(loader, _log, HostRuntimeVersion.Current, options);
    }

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
        var described = new PluginTypeDescriber().Describe(
            new DescribeTypeRequest(PoolFixtureAssemblies.PathOf("PluginForPool"), PoolType));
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
        refusal.Code.Should().Be(NativePluginRefusals.DeclarationMissing);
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
        refusal.Code.Should().Be(NativePluginRefusals.InvalidDeclaration);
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
}
