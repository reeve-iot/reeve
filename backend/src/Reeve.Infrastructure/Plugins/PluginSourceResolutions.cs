using System.Collections.Concurrent;
using Reeve.Application.Devices;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginSourceResolutions(Guid instanceId, DeviceIngestViewCache ingestViewCache)
{
    private readonly ConcurrentDictionary<string, PluginDeviceRuntimeResolution> _knownLogicalSources = new();
    private readonly object _aliasGate = new();
    private readonly Dictionary<string, string> _aliasBySourceId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sourceIdByAlias = new(StringComparer.Ordinal);

    internal int KnownLogicalSourceCount => _knownLogicalSources.Count;

    internal int KnownAliasCount { get { lock (_aliasGate) return _aliasBySourceId.Count; } }

    internal async Task<PluginDeviceRuntimeResolution?> ResolveLogicalSourceAsync(
        IPluginDeviceRuntimeService runtimeService,
        string sourceIdentifier,
        CancellationToken cancellationToken)
    {
        if (_knownLogicalSources.TryGetValue(sourceIdentifier, out var cached))
        {
            return cached;
        }

        var sourceId = sourceIdentifier;
        string? aliasAtLookup = null;
        lock (_aliasGate)
        {
            if (_sourceIdByAlias.TryGetValue(sourceIdentifier.Trim(), out var ownerSourceId))
            {
                sourceId = ownerSourceId;
                if (_knownLogicalSources.TryGetValue(ownerSourceId, out var ownerCached))
                {
                    return ownerCached;
                }
            }

            _aliasBySourceId.TryGetValue(sourceId, out aliasAtLookup);
        }

        if (ingestViewCache.IsUnknownSource(instanceId, sourceId))
        {
            return null;
        }

        var lookupToken = ingestViewCache.LookupToken;
        var resolved = await runtimeService.FindByExternalIdAsync(instanceId, sourceId, cancellationToken);
        if (resolved != null)
        {
            lock (_aliasGate)
            {
                _knownLogicalSources[sourceId] = resolved;
                if (_aliasBySourceId.TryGetValue(sourceId, out var currentAlias))
                {
                    _knownLogicalSources[currentAlias] = resolved;
                }
            }
        }
        else
        {
            ingestViewCache.RememberUnknownSource(instanceId, sourceId, lookupToken);
            if (aliasAtLookup is not null)
            {
                lock (_aliasGate)
                {
                    if (_aliasBySourceId.TryGetValue(sourceId, out var currentAlias) && currentAlias == aliasAtLookup)
                    {
                        DropAliasOf(sourceId);
                    }
                }
            }
        }

        return resolved;
    }

    internal async Task<PluginDeviceRuntimeResolution?> ResolveOwnedSourceAsync(
        IPluginDeviceRuntimeService runtimeService,
        string sourceIdentifier,
        CancellationToken cancellationToken)
    {
        var resolution = await ResolveLogicalSourceAsync(runtimeService, sourceIdentifier, cancellationToken);
        if (resolution is null)
        {
            return null;
        }

        var view = await ingestViewCache.GetAsync(resolution.LogicalDeviceId, cancellationToken);
        if (view is not null && view.Sources.Any(source => source.Id == resolution.DeviceSourceId))
        {
            return resolution;
        }

        InvalidateLogicalSourceOwner(sourceIdentifier);
        return await ResolveLogicalSourceAsync(runtimeService, sourceIdentifier, cancellationToken);
    }

    internal void CacheLogicalSource(string sourceId, PluginDeviceRuntimeResolution resolution, string? alias = null)
    {
        lock (_aliasGate)
        {
            if (_sourceIdByAlias.Remove(sourceId, out var owner))
            {
                _aliasBySourceId.Remove(owner);
            }

            _knownLogicalSources[sourceId] = resolution;
            if (alias is null)
            {
                return;
            }

            var hasOldAlias = _aliasBySourceId.TryGetValue(sourceId, out var oldAlias);
            if (hasOldAlias && oldAlias == alias)
            {
                _knownLogicalSources[alias] = resolution;
                return;
            }

            if (alias == sourceId || (_knownLogicalSources.ContainsKey(alias) && !_sourceIdByAlias.ContainsKey(alias)))
            {
                DropAliasOf(sourceId);
                return;
            }

            if (_sourceIdByAlias.TryGetValue(alias, out var previousOwner))
            {
                _aliasBySourceId.Remove(previousOwner);
            }

            _aliasBySourceId[sourceId] = alias;
            _sourceIdByAlias[alias] = sourceId;
            _knownLogicalSources[alias] = resolution;
            if (hasOldAlias)
            {
                _sourceIdByAlias.Remove(oldAlias!);
                _knownLogicalSources.TryRemove(oldAlias!, out _);
            }
        }
    }

    internal void CacheRehomedSource(PluginDeviceRuntimeResolution resolution)
    {
        string? alias;
        lock (_aliasGate)
        {
            _aliasBySourceId.TryGetValue(resolution.ExternalId, out alias);
        }

        CacheLogicalSource(resolution.ExternalId, resolution, alias);
    }

    internal void ForgetLogicalSource(string key)
    {
        lock (_aliasGate)
        {
            if (_sourceIdByAlias.Remove(key, out var owner))
            {
                _aliasBySourceId.Remove(owner);
                _knownLogicalSources.TryRemove(owner, out _);
            }

            DropAliasOf(key);
            _knownLogicalSources.TryRemove(key, out _);
        }
    }

    internal string CanonicalSourceKey(string sourceIdentifier)
    {
        var key = sourceIdentifier.Trim();
        lock (_aliasGate)
        {
            return _sourceIdByAlias.TryGetValue(key, out var owner) ? owner.Trim() : key;
        }
    }

    internal void InvalidateLogicalSourceOwner(string key)
    {
        lock (_aliasGate)
        {
            _knownLogicalSources.TryRemove(key, out _);
            if (_sourceIdByAlias.TryGetValue(key, out var sourceId))
            {
                _knownLogicalSources.TryRemove(sourceId, out _);
                return;
            }

            if (_aliasBySourceId.TryGetValue(key, out var alias))
            {
                _knownLogicalSources.TryRemove(alias, out _);
            }
        }
    }

    private void DropAliasOf(string sourceId)
    {
        if (_aliasBySourceId.Remove(sourceId, out var alias))
        {
            _sourceIdByAlias.Remove(alias);
            _knownLogicalSources.TryRemove(alias, out _);
        }
    }
}
