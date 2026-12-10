using Reeve.PluginAbstractions.Reload;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin : IPluginDrainable
{
    public Task<byte[]?> CaptureStateAsync(CancellationToken ct) => CaptureFixtureStateAsync();

    public Task RestoreStateAsync(byte[] state, CancellationToken ct) => RestoreFixtureStateAsync(state);

    private Task<byte[]?> CaptureFixtureStateAsync()
    {
        Probe("drain-capture");
        switch (Setting("drain", ""))
        {
            case ThrowSetting:
                throw new InvalidOperationException("drain capture refused");
            case "wait":
                WaitForFile(_config["drain-gate"]);
                break;
            case "state":
                return Task.FromResult<byte[]?>([1, 2, 3]);
            case "huge":
                return Task.FromResult<byte[]?>(new byte[HugeStateLength]);
        }

        return Task.FromResult<byte[]?>(null);
    }

    private Task RestoreFixtureStateAsync(byte[] state)
    {
        Probe($"drain-restore:{state.Length}:{Convert.ToHexString(state)}");
        switch (Setting("drain-restore", ""))
        {
            case ThrowSetting:
                throw new InvalidOperationException("drain restore refused");
            case "wait":
                WaitForFile(_config["drain-gate"]);
                break;
        }

        return Task.CompletedTask;
    }
}
