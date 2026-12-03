namespace PluginForPool;

public sealed class PoolTypeParkingRegistration : IFormatProvider
{
    public PoolTypeParkingRegistration()
    {
        var probe = Environment.GetEnvironmentVariable("POOL_TYPE_PARKING_PROBE");
        if (probe is null)
        {
            return;
        }

        File.AppendAllText(probe, "constructing\n");
        FixtureGates.WaitForFile(probe + ".go");
    }

    public object? GetFormat(Type? formatType) => null;
}
