namespace Reeve.Discovery.Contracts;

/// <summary>Provider types whose candidates flow through the MQTT discovery topics. mdns is absent
/// because its provider runs in-process and never uses the MQTT proxy path.</summary>
public enum DiscoveryType
{
    Ssdp,
    Usb,
    Ble,
    Dhcp
}
