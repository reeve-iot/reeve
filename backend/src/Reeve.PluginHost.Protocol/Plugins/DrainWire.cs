using System.Globalization;
using System.Text;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class DrainTargets
{
    public const string Capture = "plugin.drain.capture";
    public const string Restore = "plugin.drain.restore";
}

public sealed record DrainState(byte[]? State)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("StateLength = ").Append(State is null ? "none" : State.Length.ToString(CultureInfo.InvariantCulture));
        return true;
    }
}

public sealed record DrainRestoreRequest(Guid InstanceId, byte[] State)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("InstanceId = ").Append(InstanceId)
            .Append(", StateLength = ").Append(State.Length.ToString(CultureInfo.InvariantCulture));
        return true;
    }
}
