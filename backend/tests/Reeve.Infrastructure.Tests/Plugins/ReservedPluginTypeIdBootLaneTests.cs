using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ReservedPluginTypeIdBootLaneTests : IDisposable
{
    private const string ReservedId = "instances";
    private const string Reason = "reserved_plugin_type_id";

    private readonly List<string> tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in tempDirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task Native_registration_from_a_directory_refuses_a_reserved_plugin_type_id()
    {
        var dir = NewTempDir();
        WriteNativeManifest(dir, ReservedId);
        var registry = EmptyPluginRegistry();
        var logger = new RecordingLogger<NativeRegistrar>();

        var outcome = await Registrar(registry, logger).RegisterFromDirectoryAsync(dir, null, CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        outcome.DeclineReason.Should().Be(Reason);
        registry.IsLoaded(ReservedId).Should().BeFalse();
    }

    [Fact]
    public async Task Native_registration_names_the_refused_directory_and_the_reason()
    {
        var dir = NewTempDir();
        WriteNativeManifest(dir, ReservedId);
        var logger = new RecordingLogger<NativeRegistrar>();

        await Registrar(EmptyPluginRegistry(), logger).RegisterFromDirectoryAsync(dir, null, CancellationToken.None);

        logger.Errors.Should().Contain(e =>
            e.Contains(dir, StringComparison.Ordinal)
            && e.Contains(ReservedId, StringComparison.Ordinal)
            && e.Contains("api/plugins", StringComparison.Ordinal));
    }

    private string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "reeve-reserved-id-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        tempDirs.Add(dir);
        return dir;
    }

    private static PluginRegistry EmptyPluginRegistry() =>
        new(new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
            new DiscoveryMatcherIndex([]));

    private static void WriteNativeManifest(string directory, string pluginTypeId, string dllAssetName = "Reeve.Plugins.Dropped.dll") =>
        File.WriteAllText(Path.Combine(directory, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "1.0.0",
              "displayName": "{{pluginTypeId}}",
              "dllAssetName": "{{dllAssetName}}"
            }
            """);

    private static NativeRegistrar Registrar(PluginRegistry registry, ILogger<NativeRegistrar> logger)
    {
        var records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
        var ledger = new Reeve.Infrastructure.Plugins.Runtime.NativeBootLedger();
        var blocks = new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true);
        var slots = new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots();
        return new NativeRegistrar(
            Pools.Pooled.NativeCatalogues.Over(new PluginsOptions()), Pools.Pooled.NativeCatalogues.InertFactories(), registry, logger,
            new Reeve.Tests.Shared.Fakes.FakeTargetableTypes(), records, ledger, blocks, slots,
            Pools.Pooled.PooledPartsRig.RegistrarOver(new Pools.Pooled.FakeAssemblyPaths(), blocks, ledger, records, slots),
            Reeve.Tests.Shared.InertTypeVerification.Instance);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Text)> entries = [];

        public IReadOnlyList<string> Errors
        {
            get { lock (entries) return entries.Where(e => e.Level >= LogLevel.Error).Select(e => e.Text).ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (entries) entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
