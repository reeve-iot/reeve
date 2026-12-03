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
        while (!File.Exists(probe + ".go"))
        {
            Thread.Sleep(10);
        }
    }

    public object? GetFormat(Type? formatType) => null;
}
