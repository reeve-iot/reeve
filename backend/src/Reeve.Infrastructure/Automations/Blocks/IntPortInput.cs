namespace Reeve.Infrastructure.Automations.Blocks;

internal static class IntPortInput
{
    public static int Read(object raw, string key) => raw switch
    {
        long v when v > int.MaxValue => throw new ArgumentException($"'{key}' must be at most {int.MaxValue}."),
        long v => (int)Math.Max(v, int.MinValue),
        _ => throw new ArgumentException($"'{key}' must be an Int, not {raw.GetType().Name}."),
    };
}
