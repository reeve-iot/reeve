using System.Runtime.InteropServices;

namespace Reeve.PluginHost.Native;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ReevePlugin
{
    public uint StructSize;
    public byte* PluginTypeId;
    public byte** Operations;
    public byte* FactsJson;
    public void* User;
    public delegate* unmanaged[Cdecl]<void*, nint, byte*, void**, int> Create;
    public delegate* unmanaged[Cdecl]<void*, nint, void> Start;
    public delegate* unmanaged[Cdecl]<void*, nint, void> Stop;
    public delegate* unmanaged[Cdecl]<void*, void> Destroy;
    public delegate* unmanaged[Cdecl]<void*, void*, nint, byte*, byte*, nint, void> Call;
}
