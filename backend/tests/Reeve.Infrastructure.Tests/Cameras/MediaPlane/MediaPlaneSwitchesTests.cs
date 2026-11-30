using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public sealed class MediaPlaneSwitchesTests
{
    [Fact]
    public async Task Declared_switches_come_from_the_generation_view()
    {
        var expected = new StoredMediaPlaneSwitches(false, true, false);
        var view = Substitute.For<IFeatureConfig<StoredMediaPlaneSwitches>>();
        view.TryGet().Returns(expected);
        var switches = Create(view, new CameraMediaPlaneOptions());
        (await switches.DeclaredAsync(CancellationToken.None)).Should().BeSameAs(expected);
    }

    [Fact]
    public async Task No_generation_throws_replica_not_serving()
    {
        var switches = Create(Substitute.For<IFeatureConfig<StoredMediaPlaneSwitches>>(), new CameraMediaPlaneOptions());
        var act = () => switches.DeclaredAsync(CancellationToken.None);
        await act.Should().ThrowAsync<ReplicaNotServingException>();
    }

    [Fact]
    public async Task An_unconfigured_plane_answers_all_off_without_reading()
    {
        var view = Substitute.For<IFeatureConfig<StoredMediaPlaneSwitches>>();
        var switches = Create(view, new CameraMediaPlaneOptions());
        (await switches.CurrentAsync(CancellationToken.None)).Should().Be(new MediaPlaneEffectiveSwitches(false, false, false, false));
        view.DidNotReceive().TryGet();
    }

    [Fact]
    public async Task Saving_the_switches_stores_them_and_appends_the_media_plane_entry()
    {
        var store = Substitute.For<IIntegrationSettingsStore>();
        var writer = Substitute.For<IConfigChangeWriter>();
        var stored = false;
        writer.WriteAsync(Arg.Any<IReadOnlyCollection<ChangeEntry>>(), Arg.Any<Func<Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                call.ArgAt<IReadOnlyCollection<ChangeEntry>>(0).Select(entry => entry.AggregateType).Should().Equal("media_plane");
                await call.ArgAt<Func<Task>>(1)();
                stored = true;
            });
        var switches = Create(Substitute.For<IFeatureConfig<StoredMediaPlaneSwitches>>(), new CameraMediaPlaneOptions(), ScopeFactory(store, writer));

        await switches.SaveAsync(new UpdateMediaPlaneSwitchesRequest(false, true, true), CancellationToken.None);

        stored.Should().BeTrue();
        await store.Received(1).SaveValueAsync(
            MediaPlaneSwitches.SettingsKey, MediaPlaneSwitches.SettingName,
            new StoredMediaPlaneSwitches(false, true, true), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Saving_managed_switches_is_refused_and_stores_nothing()
    {
        var store = Substitute.For<IIntegrationSettingsStore>();
        var writer = Substitute.For<IConfigChangeWriter>();
        var feature = Substitute.For<IFeatureConfig<StoredMediaPlaneSwitches>>();
        feature.When(f => f.EnsureWritable()).Do(_ => throw new FeatureManagedException(FeatureKeys.MediaPlane));
        var switches = Create(feature, new CameraMediaPlaneOptions(), ScopeFactory(store, writer));

        var save = () => switches.SaveAsync(new UpdateMediaPlaneSwitchesRequest(false, true, true), CancellationToken.None);

        (await save.Should().ThrowAsync<FeatureManagedException>()).Which.Feature.Should().Be(FeatureKeys.MediaPlane);
        await writer.DidNotReceiveWithAnyArgs().WriteAsync(default!, default!, default);
    }

    private static MediaPlaneSwitches Create(
        IFeatureConfig<StoredMediaPlaneSwitches> view, CameraMediaPlaneOptions options, IServiceScopeFactory? scopeFactory = null) =>
        new(scopeFactory ?? Substitute.For<IServiceScopeFactory>(), Options.Create(options), Substitute.For<ISystemClock>(), view);

    private static IServiceScopeFactory ScopeFactory(IIntegrationSettingsStore store, IConfigChangeWriter writer)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(IIntegrationSettingsStore)).Returns(store);
        provider.GetService(typeof(IConfigChangeWriter)).Returns(writer);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        return scopeFactory;
    }

    internal static MediaPlaneSwitches Over(CameraMediaPlaneOptions options, StoredMediaPlaneSwitches stored)
    {
        var view = Substitute.For<IFeatureConfig<StoredMediaPlaneSwitches>>();
        view.TryGet().Returns(stored);
        return Create(view, options, ScopeFactory(Substitute.For<IIntegrationSettingsStore>(), new Reeve.Infrastructure.Tests.Fakes.PassThroughConfigChangeWriter()));
    }

    internal static CameraMediaPlaneOptions ADeployedPlane(bool remux = true) => new()
    {
        Enabled = true,
        ControlAddress = new Uri("http://media.invalid/control"),
        SignallingAddress = new Uri("http://media.invalid/signalling"),
        Username = "backend",
        RemuxAddress = remux ? new Uri("http://remux.invalid") : null,
        RtspAddress = remux ? new Uri("rtsp://media.invalid") : null,
    };
}
