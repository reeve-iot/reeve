using AwesomeAssertions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class CameraTests(NativeBuild build) : BehaviourTests(build)
{
    [Theory]
    [InlineData("door", "camera.example")]
    [InlineData("garden", "\"origin\":null")]
    public async Task The_place_of_a_cameras_pictures_is_passed_on(string camera, string expected) =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.CallAsync(
                CameraTargets.MediaOrigin,
                new CameraSourceRequest(Side.InstanceId, camera),
                PoolPluginJson.Default.CameraSourceRequest,
                PoolPluginJson.Default.MediaOriginAnswer);
        })).Should().Contain(line => line.StartsWith("answer") && line.Contains(expected));
}
