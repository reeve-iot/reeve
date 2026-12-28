using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin
{
    public string? DescribeInstanceRemoval() =>
        Setting("instance-notice", "") switch
        {
            "" => null,
            ThrowSetting => throw new InvalidOperationException("instance notice refused"),
            var text => text,
        };

    public async Task OnInstanceRemovingAsync(CancellationToken cancellationToken)
    {
        Probe("instance-removing");
        switch (Setting("instance-removing", ""))
        {
            case ThrowSetting:
                throw new InvalidOperationException("instance removal refused");
            case "wait":
                await Task.Delay(Timeout.Infinite, cancellationToken);
                break;
            case "gate":
                await Task.Run(() => WaitForFile(Setting("removal-gate", "")), CancellationToken.None);
                break;
            case "release":
                await ReleaseOutsideAsync(cancellationToken);
                break;
        }

        Probe("instance-released");
    }

    private async Task ReleaseOutsideAsync(CancellationToken cancellationToken)
    {
        var stored = await _host.TryGet<ISettingsStoreAccess>()!.WithSettingsStoreAsync(
            (store, token) => store.GetInstanceConfigAsync(Guid.Parse(Setting("removal-instance", "")), token),
            cancellationToken);
        Probe($"stored-mode:{stored["mode"]}");
        Probe($"stored-token:{stored["token"]}");
        await Fetch(cancellationToken);
    }
}
