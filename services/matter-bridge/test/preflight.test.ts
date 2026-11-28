import type { NetworkInterfaceInfo } from "node:os";

import { describe, expect, it } from "vitest";

import { checkIpv6, Ipv6PreflightError } from "../src/main.js";

type Ifaces = Record<string, NetworkInterfaceInfo[]>;

const ipv6 = (address: string, internal: boolean): NetworkInterfaceInfo =>
  ({
    address,
    family: "IPv6",
    internal,
    netmask: "ffff:ffff:ffff:ffff::",
    mac: "00:00:00:00:00:00",
    scopeid: 0,
    cidr: null,
  }) as NetworkInterfaceInfo;

const ipv4 = (address: string): NetworkInterfaceInfo =>
  ({
    address,
    family: "IPv4",
    internal: false,
    netmask: "255.255.255.0",
    mac: "00:00:00:00:00:00",
    cidr: null,
  }) as NetworkInterfaceInfo;

describe("IPv6 pre-flight — fail fast", () => {
  it("FAILS when there is no non-loopback IPv6 (only loopback + IPv4)", () => {
    const ifaces: Ifaces = { lo: [ipv6("::1", true)], eth0: [ipv4("192.168.1.10")] };
    const result = checkIpv6(ifaces);
    expect(result.ok).toBe(false);
    expect(result.addresses).toHaveLength(0);
    expect(result.message).toMatch(/no usable non-loopback IPv6/);
  });

  it("FAILS when there are no interfaces at all", () => {
    expect(checkIpv6({}).ok).toBe(false);
  });

  it("PASSES on a global IPv6 address", () => {
    const ifaces: Ifaces = { eth0: [ipv6("2001:db8::1", false)] };
    const result = checkIpv6(ifaces);
    expect(result.ok).toBe(true);
    expect(result.addresses).toContain("2001:db8::1%eth0");
  });

  it("PASSES on a non-internal link-local IPv6 (mDNS works over link-local)", () => {
    const ifaces: Ifaces = { eth0: [ipv6("fe80::1", false)] };
    expect(checkIpv6(ifaces).ok).toBe(true);
  });

  it("Ipv6PreflightError carries a non-zero EX_CONFIG exit code", () => {
    expect(new Ipv6PreflightError("x").exitCode).toBe(78);
  });
});

describe("IPv6 pre-flight scoped to the pinned interface", () => {
  const multiHomed: Ifaces = {
    eth0: [ipv4("192.168.1.10")],
    eth1: [ipv6("2001:db8::1", false)],
  };

  it("FAILS when the pinned NIC has no usable IPv6, even though another NIC does", () => {
    const result = checkIpv6(multiHomed, "eth0");
    expect(result.ok).toBe(false);
    expect(result.message).toContain("eth0");
    expect(result.message).toContain("MATTER_BRIDGE_NETWORK_INTERFACE");
    expect(checkIpv6(multiHomed).ok).toBe(true);
  });

  it("PASSES when the pinned NIC itself has usable IPv6, reporting only that NIC's addresses", () => {
    const result = checkIpv6(multiHomed, "eth1");
    expect(result.ok).toBe(true);
    expect(result.addresses).toEqual(["2001:db8::1%eth1"]);
  });

  it("is unscoped when no interface is pinned", () => {
    expect(checkIpv6(multiHomed).addresses).toEqual(["2001:db8::1%eth1"]);
  });
});
