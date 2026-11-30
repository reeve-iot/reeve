using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginHostServicesBaselineTests
{
    private static PluginHostServices Build(
        IReadOnlyCollection<string>? granted = null,
        PluginDeviceTypeScope? types = null,
        IReadOnlyDictionary<Type, object>? bag = null,
        IMemoryCache? cache = null,
        IPluginDataProtector? protector = null)
        => new PluginHostServices(
            auditSink: new StubAuditSink(),
            deviceEvents: new NoopDeviceEventSink(),
            cache: cache ?? new MemoryCache(new MemoryCacheOptions()),
            logger: NullLogger.Instance,
            issueRegistry: new NoopIssueRegistry(),
            dataProtector: protector ?? new IdentityProtector(),
            replicaId: "replica-1",
            grantedPermissions: granted ?? Array.Empty<string>(),
            grantedDeviceTypes: types ?? PluginDeviceTypeScope.AllTypes,
            bag: bag ?? new Dictionary<Type, object>(),
            ownedResources: Array.Empty<object>());

    [Fact]
    public void Baseline_members_are_always_present_even_with_zero_grants()
    {
        var sut = Build();
        sut.AuditSink.Should().NotBeNull();
        sut.DeviceEvents.Should().NotBeNull();
        sut.Cache.Should().NotBeNull();
        sut.Logger.Should().NotBeNull();
        sut.IssueRegistry.Should().NotBeNull();
        sut.DataProtector.Should().NotBeNull();
        sut.ReplicaId.Should().Be("replica-1");
        sut.GrantedPermissions.Should().BeEmpty();
    }

    [Fact]
    public void TryGet_returns_a_bagged_capability_and_null_otherwise()
    {
        var egress = new StubEgress();
        var sut = Build(
            granted: new[] { PluginPermissions.HttpOutbound },
            bag: new Dictionary<Type, object> { [typeof(IHttpEgress)] = egress });

        sut.TryGet<IHttpEgress>().Should().BeSameAs(egress);
        sut.TryGet<IPluginDistributedCache>().Should().BeNull("cache was not granted/wired");
        ((IPluginHostServices)sut).Has<IHttpEgress>().Should().BeTrue();
        ((IPluginHostServices)sut).Has<IPluginDistributedCache>().Should().BeFalse();
    }

    [Fact]
    public void GrantedPermissions_is_a_defensive_copy_isolated_from_its_source()
    {
        var source = new List<string> { PluginPermissions.DevicesRead };
        var sut = Build(granted: source);
        var snapshot = sut.GrantedPermissions;

        source.Add(PluginPermissions.ScenesControl);
        source.Clear();

        sut.GrantedPermissions.Should().ContainSingle().Which.Should().Be(PluginPermissions.DevicesRead);
        snapshot.Should().ContainSingle().Which.Should().Be(PluginPermissions.DevicesRead);
    }

    private sealed class StubEgress : IHttpEgress
    {
        public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) => new();
    }
    private sealed class IdentityProtector : IPluginDataProtector
    {
        public byte[] Protect(byte[] p) => p;
        public byte[] Unprotect(byte[] p) => p;
    }
    private sealed class StubAuditSink : IPluginAuditSink
    {
        public Task WriteAsync(string action, string entityType, Guid? entityId = null, Guid? actorUserId = null,
            object? metadata = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoopDeviceEventSink : IDeviceEventSink
    {
        public Task DeviceDiscoveredAsync(Reeve.PluginAbstractions.TypedDiscoveredDevice device, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NoopIssueRegistry : Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry
    {
        public Task RaiseIssueAsync(string code, Reeve.PluginAbstractions.Repairs.IssueSeverity severity, string message,
            string? fixHint = null, string? repairFlowId = null,
            IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RaiseIssueAsync(Reeve.PluginAbstractions.Repairs.IssueReport report, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ClearIssueAsync(string code, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClearIssueAsync(string code, string? subject, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
