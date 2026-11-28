using Extism.Sdk;

namespace Reeve.Infrastructure.Plugins.Wasm;

internal interface IGuestMemory
{
    string ReadString(long offset);

    long AllocateBlock(long length);

    long BlockLength(long offset);

    void WriteBytes(long offset, byte[] bytes);
}

internal sealed class CurrentPluginMemory(CurrentPlugin plugin) : IGuestMemory
{
    public string ReadString(long offset) => plugin.ReadString(offset);

    public long AllocateBlock(long length) => plugin.AllocateBlock(length);

    public long BlockLength(long offset) => plugin.BlockLength(offset);

    public void WriteBytes(long offset, byte[] bytes) => plugin.WriteBytes(offset, bytes);
}
