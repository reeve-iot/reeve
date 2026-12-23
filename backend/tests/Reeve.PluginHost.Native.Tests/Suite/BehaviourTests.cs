using AwesomeAssertions;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Native.Tests.Suite;

public abstract class BehaviourTests(NativeBuild build)
{
    private protected async Task<IReadOnlyList<string>> SameAsync(Func<Side, Task> scenario, bool inAnyOrder = false)
    {
        var twin = PlayAsync(new TwinSide(), scenario);
        var native = PlayAsync(await NativeSide.StartAsync(build), scenario);
        Text(await native).Should().Be(Text(await twin));
        return await native;

        string Text(IReadOnlyList<string> lines) => string.Join("\n", inAnyOrder ? lines.Order(StringComparer.Ordinal) : lines);
    }

    private protected Task<NativeSide> StartNativeAsync(PluginTypeDescriptor? declared = null, string[]? omittedOperations = null) =>
        NativeSide.StartAsync(build, declared, omittedOperations);

    private static async Task<IReadOnlyList<string>> PlayAsync(Side side, Func<Side, Task> scenario)
    {
        await using (side)
        {
            await scenario(side);
            return side.Lines;
        }
    }
}
