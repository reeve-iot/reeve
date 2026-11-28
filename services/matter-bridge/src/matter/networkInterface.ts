import { networkInterfaces, type NetworkInterfaceInfo } from "node:os";

export interface NetworkInterfaceResolution {
  readonly ok: boolean;
  readonly netInterface?: string;
  readonly message: string;
}

function names(interfaces: NodeJS.Dict<NetworkInterfaceInfo[]>): string[] {
  return Object.keys(interfaces);
}

function interfaceOwningAddress(
  address: string,
  interfaces: NodeJS.Dict<NetworkInterfaceInfo[]>,
): string | undefined {
  const wanted = address.toLowerCase();
  for (const [name, addrs] of Object.entries(interfaces)) {
    for (const addr of addrs ?? []) {
      if (addr.address.toLowerCase() === wanted) {
        return name;
      }
    }
  }
  return undefined;
}

export function resolveMdnsInterface(
  configured: string | undefined,
  interfaces: NodeJS.Dict<NetworkInterfaceInfo[]> = networkInterfaces(),
): NetworkInterfaceResolution {
  const value = configured?.trim() ?? "";
  if (value === "") {
    return {
      ok: true,
      message:
        "network interface not pinned (MATTER_BRIDGE_NETWORK_INTERFACE unset) — matter.js auto-selects. " +
        "Set it on multi-NIC hosts so mDNS is announced on the LAN segment the controllers are on.",
    };
  }

  const available = names(interfaces);

  if (available.includes(value)) {
    return {
      ok: true,
      netInterface: value,
      message: `network interface pinned to "${value}" — mDNS announce/discovery limited to that NIC.`,
    };
  }

  const zoneSplit = value.indexOf("%");
  const bare = zoneSplit === -1 ? value : value.slice(0, zoneSplit);
  const zone = zoneSplit === -1 ? "" : value.slice(zoneSplit + 1);
  if (zone !== "" && available.includes(zone)) {
    return {
      ok: true,
      netInterface: zone,
      message:
        `network interface pinned to "${zone}" (from the zone id of address "${value}") — ` +
        "mDNS announce/discovery limited to that NIC.",
    };
  }
  const owner = interfaceOwningAddress(bare, interfaces);
  if (owner !== undefined) {
    return {
      ok: true,
      netInterface: owner,
      message:
        `network interface pinned to "${owner}" (resolved from address "${value}") — ` +
        "mDNS announce/discovery limited to that NIC.",
    };
  }

  return {
    ok: false,
    message:
      `MATTER_BRIDGE_NETWORK_INTERFACE="${value}" matches no host interface name or address. ` +
      `Available interfaces: [${available.join(", ")}]. Set it to one of those names (or to an ` +
      "address the host holds), or unset it to let matter.js auto-select.",
  };
}

export class NetworkInterfaceError extends Error {
  readonly exitCode = 78;
  constructor(message: string) {
    super(message);
    this.name = "NetworkInterfaceError";
  }
}
