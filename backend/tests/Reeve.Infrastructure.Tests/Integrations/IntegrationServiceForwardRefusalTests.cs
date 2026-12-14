using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations;

public sealed class IntegrationServiceForwardRefusalTests : IDisposable
{
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly IPluginInstanceManager instances = Substitute.For<IPluginInstanceManager>();
    private readonly IOutputPlugin output = Substitute.For<IOutputPlugin, INotificationSink>();
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    public IntegrationServiceForwardRefusalTests()
    {
        db.PluginInstances.Add(new PluginInstance(instanceId, "plugin.test", "Notifier", true, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
        instances.GetOutputPlugin(instanceId).Returns(output);
    }

    public void Dispose() => db.Dispose();

    public static TheoryData<string> NothingRan => new()
    {
        "gone", "not-host", "host_fenced", "not-admitted", "build_mismatch", "forward_not_taken", "forward_too_large",
    };

    [Theory]
    [MemberData(nameof(NothingRan))]
    public async Task A_test_notification_the_host_did_not_run_is_refused_with_the_forward_code(string code)
    {
        Sink.TestNotificationAsync(default!, default!, default!, default, default).ThrowsForAnyArgs(new PooledPluginCallException(code, "nothing ran"));

        var thrown = await FluentActions
            .Awaiting(() => CreateService().TestNotificationAsync(Guid.NewGuid(), instanceId, Request(), CancellationToken.None))
            .Should().ThrowAsync<PluginInstanceForwardRefusedException>();

        (thrown.Which.ErrorCode, thrown.Which.Message).Should().Be((code, "nothing ran"));
    }

    [Fact]
    public async Task A_test_notification_whose_forward_failed_keeps_the_failure_a_local_pool_call_failure_would_be()
    {
        Sink.TestNotificationAsync(default!, default!, default!, default, default).ThrowsForAnyArgs(new PooledPluginCallException("forward_failed", "the relay failed"));

        await FluentActions
            .Awaiting(() => CreateService().TestNotificationAsync(Guid.NewGuid(), instanceId, Request(), CancellationToken.None))
            .Should().ThrowAsync<PooledPluginCallException>();
    }

    private INotificationSink Sink => (INotificationSink)output;

    private static TestNotificationRequest Request() => new("Title", "Message", "info");

    private IntegrationService CreateService() =>
        new(
            db,
            IntegrationSettingsStoreTestFactory.Create(
                db, DataProtectionProvider.Create(nameof(IntegrationServiceForwardRefusalTests)), NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<IFeatureConfig<OidcConfig>>(),
            Substitute.For<IAuthorizationService>(),
            Substitute.For<ISystemClock>(),
            instances,
            FixedPoolHostRefusals.Never());
}
