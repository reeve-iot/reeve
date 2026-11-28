using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text;
using Extism.Sdk;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Observability;

namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed class ExtismWasmRuntime : IWasmRuntime, IDisposable
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ExtismWasmRuntime> _logger;
    private readonly IKnownSecretRegistry _knownSecrets;
    private readonly WasmSandboxLimits _limits;

    private readonly ConcurrentDictionary<string, ModuleHandle> _modules = new(StringComparer.Ordinal);
    private readonly object _loadGate = new();
    private readonly Meter _meter;
    private volatile bool _disposed;

    public const string MeterName = "Reeve.Wasm";

    public const string CachedModulesGauge = "reeve_wasm_cached_modules";

    public ExtismWasmRuntime(ILoggerFactory loggerFactory, IMeterFactory meterFactory, IKnownSecretRegistry knownSecrets)
        : this(loggerFactory, meterFactory, knownSecrets, WasmSandboxLimits.Default)
    {
    }

    internal ExtismWasmRuntime(
        ILoggerFactory loggerFactory, IMeterFactory meterFactory, IKnownSecretRegistry knownSecrets, WasmSandboxLimits limits)
    {
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        ArgumentNullException.ThrowIfNull(meterFactory);
        _logger = loggerFactory.CreateLogger<ExtismWasmRuntime>();
        _knownSecrets = knownSecrets;
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));

        _meter = meterFactory.Create(MeterName);
        _meter.CreateObservableGauge(
            CachedModulesGauge,
            () => CachedModuleCount,
            description: "Compiled WASM modules held in the runtime's path cache; native memory the GC does not report.");
    }

    internal int CachedModuleCount => _modules.Count;

    public IWasmModule LoadModule(string wasmFilePath, WasmModuleOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wasmFilePath);
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var fullPath = Path.GetFullPath(wasmFilePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"WASM module not found: {fullPath}", fullPath);
        }

        if (options.HostServices is not null)
        {
            return Compile(fullPath, options);
        }

        var key = $"{fullPath}|{File.GetLastWriteTimeUtc(fullPath).Ticks}";
        lock (_loadGate)
        {
            if (_modules.TryGetValue(key, out var existing) && existing.TryAcquire())
            {
                return existing;
            }

            var handle = Compile(fullPath, options);
            handle.CacheKey = key;
            _modules[key] = handle;
            return handle;
        }
    }

    public void Evict(IWasmModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (module is not ModuleHandle handle)
        {
            throw new ArgumentException(
                $"Module handle was not produced by {nameof(ExtismWasmRuntime)}.", nameof(module));
        }

        if (handle.ReleaseOwner() && handle.CacheKey is { } key)
        {
            _modules.TryRemove(new KeyValuePair<string, ModuleHandle>(key, handle));
        }
    }

    public async Task<string> CallAsync(IWasmModule module, string exportName, string inputJson, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentException.ThrowIfNullOrWhiteSpace(exportName);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (module is not ModuleHandle handle)
        {
            throw new ArgumentException(
                $"Module handle was not produced by {nameof(ExtismWasmRuntime)}.", nameof(module));
        }

        if (!handle.TryEnter())
        {
            throw new ObjectDisposedException(nameof(IWasmModule), "The WASM module was evicted.");
        }

        try
        {
            var lease = await handle.RentAsync(ct).ConfigureAwait(false);
            try
            {
                return InvokeGuarded(lease.Plugin, exportName, inputJson ?? string.Empty, ct);
            }
            finally
            {
                handle.Return(lease);
            }
        }
        finally
        {
            handle.Exit();
        }
    }

    public async Task<WasmPluginDescriptor> DescribeAsync(IWasmModule module, CancellationToken ct)
    {
        var json = await CallAsync(module, "describe", string.Empty, ct).ConfigureAwait(false);
        return WasmDescriptorJson.Parse(json);
    }

    private ModuleHandle Compile(string fullPath, WasmModuleOptions options)
    {
        var source = new PathWasmSource(fullPath, name: "main", hash: null!);
        var manifest = new Manifest(source)
        {
            Timeout = TimeSpan.FromMilliseconds(Math.Clamp(_limits.CallTimeout.TotalMilliseconds, 1, int.MaxValue)),
            MemoryOptions = new MemoryOptions { MaxPages = _limits.MaxMemoryPages },
        };

        var guestConfig = BuildGuestConfig(options.Config, options.SensitiveConfigKeys);
        if (guestConfig is { Count: > 0 })
        {
            manifest.Config = guestConfig;
        }

        var initOptions = new PluginIntializationOptions
        {
            WithWasi = true,
        };

        var capabilities = BuildCapabilities(fullPath, options);
        var hostFunctions = capabilities.Build();

        CompiledPlugin compiled;
        try
        {
            compiled = new CompiledPlugin(manifest, hostFunctions, initOptions);
        }
        catch (ExtismException ex)
        {
            DisposeAll(hostFunctions);
            capabilities.Dispose();
            throw new WasmInvocationException(
                $"Failed to compile WASM module '{fullPath}': {ex.Message}", ex);
        }

        return new ModuleHandle(fullPath, compiled, hostFunctions, capabilities, Math.Max(1, options.MaxPoolSize));
    }

    internal static Dictionary<string, string>? BuildGuestConfig(
        IReadOnlyDictionary<string, string>? config,
        IReadOnlyCollection<string>? sensitiveKeys)
    {
        if (config is not { Count: > 0 })
        {
            return null;
        }

        if (sensitiveKeys is not { Count: > 0 })
        {
            return new Dictionary<string, string>(config);
        }

        var excluded = new HashSet<string>(sensitiveKeys, StringComparer.OrdinalIgnoreCase);
        var guest = new Dictionary<string, string>(config.Count);
        foreach (var (key, value) in config)
        {
            if (!excluded.Contains(key))
            {
                guest[key] = value;
            }
        }

        return guest.Count > 0 ? guest : null;
    }

    private WasmCapabilityHostFunctions BuildCapabilities(string modulePath, WasmModuleOptions options)
    {
        var host = options.HostServices ?? DenyAllHostServices.Instance;
        var capLogger = _loggerFactory.CreateLogger($"WasmPlugin:{Path.GetFileName(modulePath)}");
        return new WasmCapabilityHostFunctions(
            host, capLogger, options.Config, options.InstanceId, _knownSecrets, _limits.CallTimeout);
    }

    private string InvokeGuarded(Plugin plugin, string exportName, string inputJson, CancellationToken ct)
    {
        if (!plugin.FunctionExists(exportName))
        {
            throw new WasmInvocationException($"WASM export '{exportName}' does not exist.")
            {
                ExportName = exportName,
            };
        }

        try
        {
            var inputBytes = Encoding.UTF8.GetBytes(inputJson);
            return WasmAbi.WithGuestCall(ct, () => Encoding.UTF8.GetString(plugin.Call(exportName, inputBytes, ct)));
        }
        catch (ExtismException ex)
        {
            throw CallFailure(exportName, ex, ct);
        }
    }

    internal static Exception CallFailure(string exportName, ExtismException ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return new OperationCanceledException($"WASM export '{exportName}' was cancelled.", ex, ct);
        }

        return new WasmInvocationException($"WASM export '{exportName}' failed: {ex.Message}", ex)
        {
            ExportName = exportName,
        };
    }

    private static void DisposeAll(IEnumerable<HostFunction> functions)
    {
        foreach (var fn in functions)
        {
            try { fn.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var module in _modules.Values)
        {
            module.RetireRuntime();
        }

        _modules.Clear();
        _meter.Dispose();
    }

    internal sealed class ModuleHandle : IWasmModule
    {
        private readonly CompiledPlugin _compiled;
        private readonly HostFunction[] _hostFunctions;
        private readonly WasmCapabilityHostFunctions _capabilities;
        private readonly SemaphoreSlim _slots;
        private readonly ConcurrentBag<Plugin> _idle = new();
        private readonly object _disposeGate = new();
        private volatile bool _disposed;
        private readonly object _callGate = new();
        private int _inFlight;
        private int _owners = 1;
        private bool _retired;

        public ModuleHandle(string sourcePath, CompiledPlugin compiled, HostFunction[] hostFunctions, WasmCapabilityHostFunctions capabilities, int maxPoolSize)
        {
            SourcePath = sourcePath;
            _compiled = compiled;
            _hostFunctions = hostFunctions;
            _capabilities = capabilities;
            _slots = new SemaphoreSlim(maxPoolSize, maxPoolSize);
        }

        public string SourcePath { get; }

        internal bool IsDisposed => _disposed;

        public string? CacheKey { get; set; }

        public bool TryEnter()
        {
            lock (_callGate)
            {
                if (_retired || _disposed)
                {
                    return false;
                }

                _inFlight++;
                return true;
            }
        }

        public void Exit()
        {
            bool release;
            lock (_callGate)
            {
                _inFlight--;
                release = _retired && _inFlight == 0;
            }

            if (release)
            {
                Release();
            }
        }

        public bool TryAcquire()
        {
            lock (_callGate)
            {
                if (_retired || _disposed)
                {
                    return false;
                }

                _owners++;
                return true;
            }
        }

        public bool ReleaseOwner()
        {
            bool dispose;
            lock (_callGate)
            {
                if (_retired || --_owners > 0)
                {
                    return false;
                }

                _retired = true;
                dispose = _inFlight == 0;
            }

            if (dispose)
            {
                Release();
            }

            return true;
        }

        public void RetireRuntime()
        {
            bool dispose;
            lock (_callGate)
            {
                _owners = 0;
                _retired = true;
                dispose = _inFlight == 0;
            }

            if (dispose)
            {
                Release();
            }
        }

        public async Task<PluginLease> RentAsync(CancellationToken ct)
        {
            await _slots.WaitAsync(ct).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_idle.TryTake(out var existing))
            {
                return new PluginLease(existing);
            }

            try
            {
                var fresh = _compiled.Instantiate();
                return new PluginLease(fresh);
            }
            catch
            {
                _slots.Release();
                throw;
            }
        }

        public void Return(PluginLease lease)
        {
            if (_disposed)
            {
                lease.Plugin.Dispose();
                return;
            }

            var reusable = false;
            try
            {
                reusable = lease.Plugin.Reset();
            }
            catch
            {
                reusable = false;
            }

            if (reusable && !_disposed)
            {
                _idle.Add(lease.Plugin);
                if (_disposed && _idle.TryTake(out var raced))
                {
                    try { raced.Dispose(); } catch { }
                }
            }
            else
            {
                lease.Plugin.Dispose();
            }

            try { _slots.Release(); } catch (ObjectDisposedException) { }
        }

        private void Release()
        {
            lock (_disposeGate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
            }

            while (_idle.TryTake(out var plugin))
            {
                try { plugin.Dispose(); } catch { }
            }

            try { _compiled.Dispose(); } catch { }

            try { _capabilities.Dispose(); } catch { }

            foreach (var fn in _hostFunctions)
            {
                try { fn.Dispose(); } catch { }
            }

            _slots.Dispose();
        }
    }

    internal readonly struct PluginLease
    {
        public PluginLease(Plugin plugin) => Plugin = plugin;

        public Plugin Plugin { get; }
    }
}
