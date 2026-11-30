using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmCacheCapabilityTests
{
    private static WasmCapabilityHostFunctions Sut(IPluginHostServices host)
        => new(host, NullLogger.Instance, config: null, Guid.NewGuid(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());

    private static (bool Ok, string? Error, string? Code, JsonElement Value) ParseEnvelope(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var ok = root.GetProperty("ok").GetBoolean();
        var error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        var code = root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        var value = root.TryGetProperty("value", out var v) ? v.Clone() : default;
        return (ok, error, code, value);
    }

    [Fact]
    public void Cache_get_denied_when_capability_not_granted()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginDistributedCache>().Returns((IPluginDistributedCache?)null);

        var env = ParseEnvelope(Sut(host).InvokeCapability("cache_get", JsonSerializer.Serialize(new { key = "k" })));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("permission_denied");
        env.Code.Should().Be(PluginPermissions.Cache);
    }

    [Fact]
    public void Cache_set_and_remove_denied_when_capability_not_granted()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginDistributedCache>().Returns((IPluginDistributedCache?)null);

        var setEnv = ParseEnvelope(Sut(host).InvokeCapability(
            "cache_set", JsonSerializer.Serialize(new { key = "k", value = "v" })));
        setEnv.Code.Should().Be(PluginPermissions.Cache);

        var removeEnv = ParseEnvelope(Sut(host).InvokeCapability(
            "cache_remove", JsonSerializer.Serialize(new { key = "k" })));
        removeEnv.Code.Should().Be(PluginPermissions.Cache);

        var getDeleteEnv = ParseEnvelope(Sut(host).InvokeCapability(
            "cache_get_delete", JsonSerializer.Serialize(new { key = "k" })));
        getDeleteEnv.Code.Should().Be(PluginPermissions.Cache);
    }

    [Fact]
    public void Cache_set_then_get_round_trips_when_granted()
    {
        var host = Substitute.For<IPluginHostServices>();
        var cache = new FakeDistributedCache();
        host.TryGet<IPluginDistributedCache>().Returns(cache);
        var sut = Sut(host);

        var set = ParseEnvelope(sut.InvokeCapability("cache_set", JsonSerializer.Serialize(new { key = "k", value = "v" })));
        set.Ok.Should().BeTrue();
        set.Value.GetProperty("value").GetBoolean().Should().BeTrue();

        var get = ParseEnvelope(sut.InvokeCapability("cache_get", JsonSerializer.Serialize(new { key = "k" })));
        get.Ok.Should().BeTrue();
        get.Value.GetProperty("value").GetString().Should().Be("v");
    }

    [Fact]
    public void Cache_set_passes_ttl_seconds_through_to_the_facade()
    {
        var host = Substitute.For<IPluginHostServices>();
        var cache = new FakeDistributedCache();
        host.TryGet<IPluginDistributedCache>().Returns(cache);

        ParseEnvelope(Sut(host).InvokeCapability(
            "cache_set", JsonSerializer.Serialize(new { key = "k", value = "v", ttlSeconds = 90 })));

        cache.LastSetTtl.Should().Be(TimeSpan.FromSeconds(90));
    }

    [Fact]
    public void Cache_set_with_a_ttl_too_large_for_a_timespan_stores_the_entry_for_the_maximum()
    {
        var host = Substitute.For<IPluginHostServices>();
        var cache = new FakeDistributedCache();
        host.TryGet<IPluginDistributedCache>().Returns(cache);

        var set = ParseEnvelope(Sut(host).InvokeCapability(
            "cache_set", JsonSerializer.Serialize(new { key = "k", value = "v", ttlSeconds = ulong.MaxValue })));

        set.Ok.Should().BeTrue();
        cache.LastSetTtl.Should().Be(TimeSpan.FromDays(30));
    }

    [Fact]
    public void Cache_get_returns_null_value_for_an_absent_key_when_granted()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginDistributedCache>().Returns(new FakeDistributedCache());

        var env = ParseEnvelope(Sut(host).InvokeCapability("cache_get", JsonSerializer.Serialize(new { key = "missing" })));

        env.Ok.Should().BeTrue();
        env.Value.TryGetProperty("value", out _).Should().BeFalse("an absent key yields a null value, omitted from the envelope");
    }

    [Fact]
    public void Cache_get_delete_removes_and_returns_the_value_when_granted()
    {
        var host = Substitute.For<IPluginHostServices>();
        var cache = new FakeDistributedCache();
        host.TryGet<IPluginDistributedCache>().Returns(cache);
        var sut = Sut(host);

        sut.InvokeCapability("cache_set", JsonSerializer.Serialize(new { key = "k", value = "v" }));

        var getDelete = ParseEnvelope(sut.InvokeCapability("cache_get_delete", JsonSerializer.Serialize(new { key = "k" })));
        getDelete.Ok.Should().BeTrue();
        getDelete.Value.GetProperty("value").GetString().Should().Be("v");

        var get = ParseEnvelope(sut.InvokeCapability("cache_get", JsonSerializer.Serialize(new { key = "k" })));
        get.Value.TryGetProperty("value", out _).Should().BeFalse("get-delete removed the key");
    }

    [Fact]
    public void Cache_get_with_missing_key_returns_invalid_request()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginDistributedCache>().Returns(new FakeDistributedCache());

        var env = ParseEnvelope(Sut(host).InvokeCapability("cache_get", "{}"));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("invalid_request");
    }

    private sealed class FakeDistributedCache : IPluginDistributedCache
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);
        public TimeSpan? LastSetTtl { get; private set; }

        public Task<string?> GetAsync(string key, CancellationToken ct)
            => Task.FromResult(_store.TryGetValue(key, out var v) ? v : null);

        public Task SetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct)
        {
            LastSetTtl = ttl;
            _store[key] = value;
            return Task.CompletedTask;
        }

        public Task<bool> TrySetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct)
        {
            if (!_store.TryAdd(key, value))
            {
                return Task.FromResult(false);
            }

            LastSetTtl = ttl;
            return Task.FromResult(true);
        }

        public Task<string?> GetDeleteAsync(string key, CancellationToken ct)
        {
            _store.Remove(key, out var v);
            return Task.FromResult(v);
        }

        public Task RemoveAsync(string key, CancellationToken ct)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }
    }
}
