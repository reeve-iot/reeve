using System.Text.Json.Serialization;

namespace Reeve.Discovery.Contracts;

/// <summary>On-wire discovery envelope, referenced by every publisher and the backend so the MQTT contract is
/// compile-time checked. With mask-client-MACs on, Identifier is already hashed — no raw MAC ever rides here.</summary>
public sealed record DiscoveryCandidateEnvelope(
    string Type,

    string Identifier,

    IReadOnlyDictionary<string, object?> Metadata,

    [property: JsonPropertyName("observedAtUtc")]
    DateTimeOffset ObservedAtUtc,

    [property: JsonPropertyName("schemaVersion")]
    string SchemaVersion = "1"
);

/// <summary>Known metadata keys per provider type (informational — not enforced at compile time).</summary>
public static class EnvelopeMetadataKeys
{
    public const string SsdpAddress = "address";
    public const string SsdpPort = "port";
    public const string SsdpServer = "server";
    public const string SsdpSt = "st";
    public const string SsdpUsn = "usn";
    public const string SsdpLocation = "location";

    public const string UsbVendor = "vendor";
    public const string UsbProduct = "product";
    public const string UsbSerial = "serial";
    public const string UsbManufacturer = "manufacturer";
    public const string UsbProductName = "productName";
    public const string UsbDevPath = "devPath";
    public const string UsbDeviceSymlink = "deviceSymlink";

    public const string BleAddress = "address";
    public const string BleRssi = "rssi";
    public const string BleManufacturerData = "manufacturerData";
    public const string BleServiceUuids = "serviceUUIDs";
    public const string BleName = "name";

    public const string DhcpVendorClassIdentifier = "vendorClassIdentifier";
    public const string DhcpHostname = "hostname";
    public const string DhcpParameterRequestList = "parameterRequestList";
    public const string DhcpMessageType = "messageType";
}
