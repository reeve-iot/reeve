namespace Reeve.PluginHost;

public static class PoolHostExitCodes
{
    public const int Ok = 0;
    public const int Failed = 1;
    public const int BadArguments = 2;
    public const int HandshakeRefused = 3;
    public const int SessionLost = 4;
    public const int TokenRevoked = HandshakeRefused;
}
