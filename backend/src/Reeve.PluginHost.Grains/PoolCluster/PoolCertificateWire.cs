namespace Reeve.PluginHost.Grains.PoolCluster;

public sealed record PoolCertificateWire(string PoolId, byte[] Pkcs12, byte[] CaCertificate);
