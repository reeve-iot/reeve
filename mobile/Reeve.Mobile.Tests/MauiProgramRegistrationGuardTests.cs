using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class MauiProgramRegistrationGuardTests
{
    [Fact]
    public void SessionSurfaceCoordinator_every_surface_seam_except_the_session_service_baby_monitor_and_camera_stills_is_optional()
    {
        var ctor = typeof(SessionSurfaceCoordinator).GetConstructors(
            BindingFlags.Public | BindingFlags.Instance).Should().ContainSingle().Subject;

        var parameters = ctor.GetParameters();
        parameters.Should().NotBeEmpty();

        parameters[0].HasDefaultValue.Should().BeFalse(
            "the session service is the one collaborator the coordinator cannot function without.");

        var notOptional = parameters
            .Skip(1)
            .Where(p => p.ParameterType != typeof(IBabyMonitorSessions) && p.ParameterType != typeof(ICameraStills))
            .Where(p => !p.HasDefaultValue || p.DefaultValue is not null)
            .Select(p => p.Name)
            .ToList();

        notOptional.Should().BeEmpty(
            "every surface seam besides the session service must be optional and default to null so that eager " +
            "construction in CreateMauiApp() cannot throw while the surface implementations " +
            "(widget updaters/scheduler, the Quick Settings tile refresher) are not registered. " +
            $"Non-optional parameters found: {string.Join(", ", notOptional)}");
    }

    [Theory]
    [InlineData(typeof(SessionSurfaceCoordinator), typeof(IWidgetUpdater))]
    [InlineData(typeof(SessionSurfaceCoordinator), typeof(IWidgetRefreshScheduler))]
    [InlineData(typeof(SessionSurfaceCoordinator), typeof(IQuickSettingsTileRefresher))]
    [InlineData(typeof(SessionSurfaceCoordinator), typeof(QuickSettingsSceneSlots))]
    [InlineData(typeof(SessionSurfaceCoordinator), typeof(ISystemClipboard))]
    [InlineData(typeof(WidgetRefreshPump), typeof(IWidgetUpdater))]
    [InlineData(typeof(SettingsViewModel), typeof(IQuickSettingsTileInstaller))]
    public void Every_registered_seam_is_consumed_by_a_constructor_the_app_actually_builds(
        Type consumer, Type seam)
    {
        var enumerableOfSeam = typeof(IEnumerable<>).MakeGenericType(seam);

        var consumes = consumer
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .SelectMany(c => c.GetParameters())
            .Any(p => p.ParameterType == seam || p.ParameterType == enumerableOfSeam);

        consumes.Should().BeTrue(
            $"{consumer.Name} must take {seam.Name} (or IEnumerable<{seam.Name}>) as a constructor parameter — " +
            "otherwise the registration of that seam is inert: the implementation sits in the container, " +
            "nothing ever resolves it, and the surface it drives silently never runs while every gate and the " +
            "coverage table read green. That is exactly the defect this guard exists to catch.");
    }
}
