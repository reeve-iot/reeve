import type { NetworkInterfaceInfo } from "node:os";
import { describe, expect, it } from "vitest";

import { resolveMdnsInterface } from "../src/matter/networkInterface.js";

const HOST: NodeJS.Dict<NetworkInterfaceInfo[]> = {
  lo: [
    {
      address: "127.0.0.1", netmask: "255.0.0.0", family: "IPv4",
      mac: "00:00:00:00:00:00", internal: true, cidr: "127.0.0.1/8",
    } as NetworkInterfaceInfo,
  ],
  eth0: [
    {
      address: "192.168.1.10", netmask: "255.255.255.0", family: "IPv4",
      mac: "aa:bb:cc:dd:ee:ff", internal: false, cidr: "192.168.1.10/24",
    } as NetworkInterfaceInfo,
    {
      address: "fd00::5", netmask: "ffff:ffff:ffff:ffff::", family: "IPv6",
      mac: "aa:bb:cc:dd:ee:ff", internal: false, cidr: "fd00::5/64", scopeid: 0,
    } as NetworkInterfaceInfo,
    {
      address: "fe80::1", netmask: "ffff:ffff:ffff:ffff::", family: "IPv6",
      mac: "aa:bb:cc:dd:ee:ff", internal: false, cidr: "fe80::1/64", scopeid: 2,
    } as NetworkInterfaceInfo,
  ],
};

describe("resolveMdnsInterface", () => {
  it("returns no pin when unset — matter.js auto-selects", () => {
    const r = resolveMdnsInterface(undefined, HOST);
    expect(r.ok).toBe(true);
    expect(r.netInterface).toBeUndefined();
    expect(r.message).toContain("not pinned");
  });

  it("treats blank/whitespace as unset rather than as a bogus interface name", () => {
    for (const blank of ["", "   ", "\t"]) {
      const r = resolveMdnsInterface(blank, HOST);
      expect(r.ok).toBe(true);
      expect(r.netInterface).toBeUndefined();
    }
  });

  it("accepts an interface NAME verbatim", () => {
    const r = resolveMdnsInterface("eth0", HOST);
    expect(r.ok).toBe(true);
    expect(r.netInterface).toBe("eth0");
  });

  it("trims surrounding whitespace around a name", () => {
    expect(resolveMdnsInterface("  eth0  ", HOST).netInterface).toBe("eth0");
  });

  it("resolves an IPv4 address the host holds to its owning NIC", () => {
    const r = resolveMdnsInterface("192.168.1.10", HOST);
    expect(r.ok).toBe(true);
    expect(r.netInterface).toBe("eth0");
  });

  it("resolves an IPv6 address the host holds to its owning NIC", () => {
    const r = resolveMdnsInterface("fd00::5", HOST);
    expect(r.ok).toBe(true);
    expect(r.netInterface).toBe("eth0");
  });

  it("resolves an IPv6 address case-insensitively", () => {
    expect(resolveMdnsInterface("FD00::5", HOST).netInterface).toBe("eth0");
  });

  it("resolves a zone-suffixed link-local address via its zone id", () => {
    const r = resolveMdnsInterface("fe80::1%eth0", HOST);
    expect(r.ok).toBe(true);
    expect(r.netInterface).toBe("eth0");
  });

  it("resolves a zone-suffixed address whose zone is not a known name via the bare address", () => {
    const r = resolveMdnsInterface("fe80::1%2", HOST);
    expect(r.ok).toBe(true);
    expect(r.netInterface).toBe("eth0");
  });

  it("prefers the loopback NIC when the loopback address is named", () => {
    expect(resolveMdnsInterface("127.0.0.1", HOST).netInterface).toBe("lo");
  });

  it("fails CLOSED on a name the host does not have, naming the available interfaces", () => {
    const r = resolveMdnsInterface("eth9", HOST);
    expect(r.ok).toBe(false);
    expect(r.netInterface).toBeUndefined();
    expect(r.message).toContain("eth9");
    expect(r.message).toContain("lo");
    expect(r.message).toContain("eth0");
  });

  it("fails CLOSED on an address the host does not hold", () => {
    const r = resolveMdnsInterface("10.9.9.9", HOST);
    expect(r.ok).toBe(false);
  });
});
