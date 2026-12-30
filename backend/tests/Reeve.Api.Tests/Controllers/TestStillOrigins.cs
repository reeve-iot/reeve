using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Api.Tests.Controllers;

internal static class TestStillOrigins
{
    public static MediaPlaneStillOrigins WithoutAPlane()
    {
        var plane = Substitute.For<IMediaPlaneSettings>();
        plane.Current.Returns(new MediaPlaneSettings());
        return new MediaPlaneStillOrigins(
            Substitute.For<IPluginInstanceManager>(),
            plane,
            new MediaPlaneSwitches(
                Substitute.For<IServiceScopeFactory>(), plane, Substitute.For<ISystemClock>(),
                Substitute.For<IFeatureConfig<StoredMediaPlaneSwitches>>()),
            TimeProvider.System);
    }
}
