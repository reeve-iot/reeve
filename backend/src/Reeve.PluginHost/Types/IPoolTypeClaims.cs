namespace Reeve.PluginHost.Types;

internal interface IPoolTypeClaims
{
    void Claim(PoolTypeContext context);

    void Release(PoolTypeContext context);
}
