namespace Reeve.PluginHost.Types;

internal interface IPoolTypeClaims
{
    bool TryClaim(PoolTypeContext context);

    void Release(PoolTypeContext context);
}
