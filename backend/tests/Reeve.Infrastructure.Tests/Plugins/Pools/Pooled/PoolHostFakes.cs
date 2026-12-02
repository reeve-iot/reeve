using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed record PoolHostFakes(
    IPluginHostServices Host,
    RecordingLogger Logger,
    IDeviceEventSink Events,
    IPluginAuditSink Audit,
    IPluginIssueRegistry Issues,
    IPluginDataProtector Protector)
{
    public static PoolHostFakes Create(bool disposable = false)
    {
        var logger = new RecordingLogger();
        var events = Substitute.For<IDeviceEventSink>();
        var audit = Substitute.For<IPluginAuditSink>();
        var issues = Substitute.For<IPluginIssueRegistry>();
        var protector = Substitute.For<IPluginDataProtector>();
        var host = disposable ? Substitute.For<IPluginHostServices, IAsyncDisposable>() : Substitute.For<IPluginHostServices>();
        host.Logger.Returns(logger);
        host.DeviceEvents.Returns(events);
        host.AuditSink.Returns(audit);
        host.IssueRegistry.Returns(issues);
        host.DataProtector.Returns(protector);
        host.ReplicaId.Returns("backend-replica");
        host.GrantedPermissions.Returns(["devices.read"]);
        host.GrantedDeviceTypes.Returns(PluginDeviceTypeScope.AllTypes);
        return new PoolHostFakes(host, logger, events, audit, issues, protector);
    }
}
