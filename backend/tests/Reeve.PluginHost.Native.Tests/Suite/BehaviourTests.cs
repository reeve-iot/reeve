using AwesomeAssertions;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Native.Tests.Suite;

public abstract class BehaviourTests(NativeBuild build)
{
    private protected async Task<IReadOnlyList<string>> SameAsync(Func<Side, Task> scenario)
    {
        var twin = PlayAsync(new TwinSide(), scenario);
        var native = PlayAsync(await NativeSide.StartAsync(build), scenario);
        string.Join("\n", await native).Should().Be(string.Join("\n", await twin));
        return await native;
    }

    private protected Task<NativeSide> StartNativeAsync(PluginTypeDescriptor? declared = null) =>
        NativeSide.StartAsync(build, declared);

    private static async Task<IReadOnlyList<string>> PlayAsync(Side side, Func<Side, Task> scenario)
    {
        await using (side)
        {
            await scenario(side);
            return side.Lines;
        }
    }
}
