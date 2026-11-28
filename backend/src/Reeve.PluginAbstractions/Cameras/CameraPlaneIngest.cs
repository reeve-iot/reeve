namespace Reeve.PluginAbstractions.Cameras;

/// <summary>How the plane gets one camera's picture: an address it dials itself, or a negotiation the host
/// holds on its behalf for a camera that has no address to dial.</summary>
public enum CameraPlaneIngestKind
{
    Pull,
    HostNegotiated,
}

/// <summary>Where the shared media plane may get one camera from. The plugin declares it, the host makes
/// the call.</summary>
public sealed record CameraPlaneIngest
{
    private CameraPlaneIngest(CameraPlaneIngestKind kind, Uri? address, string? username, string? password)
    {
        Kind = kind;
        Address = address;
        Username = username;
        Password = password;
    }

    /// <summary>A camera the plane reaches by itself. The credential is the camera's own, and it travels
    /// to the plane and no further.</summary>
    public static CameraPlaneIngest Pull(Uri address, string? username = null, string? password = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        return new CameraPlaneIngest(CameraPlaneIngestKind.Pull, address, username, password);
    }

    /// <summary>A camera with no address at all: the plane pulls from the host, which negotiates with the
    /// device the way a viewer would. The host supplies its own address and its own credential.</summary>
    public static CameraPlaneIngest HostNegotiated { get; } =
        new(CameraPlaneIngestKind.HostNegotiated, null, null, null);

    public CameraPlaneIngestKind Kind { get; }

    /// <summary>Where to dial, and null for a camera the host negotiates with instead.</summary>
    public Uri? Address { get; }

    public string? Username { get; }

    public string? Password { get; }

    /// <summary>Overridden because the compiler's version prints every member, and one of them is the
    /// camera's password — one careless log argument from the log file.</summary>
    public override string ToString() =>
        Address is null
            ? $"CameraPlaneIngest {{ Kind = {Kind} }}"
            : $"CameraPlaneIngest {{ Kind = {Kind}, Address = {Address.Scheme}://{Address.Authority} }}";
}

/// <summary>Optional interface for a plugin whose cameras a shared media server can carry, so the viewer's
/// peer is that server rather than a workload with no address a browser can reach.</summary>
public interface ICameraPlaneIngestSource
{
    /// <summary>How the plane may get this device, or null if it may not. Called when a viewer opens a
    /// negotiation, so it must be cheap and must allocate nothing on the device.</summary>
    ValueTask<CameraPlaneIngest?> GetPlaneIngestAsync(
        string deviceSourceId,
        CancellationToken cancellationToken = default);
}
