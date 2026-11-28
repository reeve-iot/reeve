import { mkdtempSync, rmSync } from "node:fs";
import { networkInterfaces, tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Environment } from "@matter/main";
import { MdnsService } from "@matter/protocol";
import { afterAll, beforeAll, describe, expect, it } from "vitest";

import { loadConfig } from "../src/config.js";
import { MatterServer } from "../src/matter/MatterServer.js";
import { NetworkInterfaceError } from "../src/matter/networkInterface.js";

function pinnableInterface(): string {
  const all = Object.entries(networkInterfaces());
  const loopback = all.find(([, addrs]) => (addrs ?? []).some((a) => a.internal));
  const chosen = loopback?.[0] ?? all[0]?.[0];
  if (chosen === undefined) {
    throw new Error("host reports no network interfaces");
  }
  return chosen;
}

const PINNED = pinnableInterface();

describe("MATTER_BRIDGE_NETWORK_INTERFACE pins the mDNS announce interface", () => {
  let env: Environment;
  let storageDir: string;
  let server: MatterServer;

  beforeAll(async () => {
    env = new Environment("mdns-interface-test", Environment.default);
    storageDir = mkdtempSync(join(tmpdir(), "mb-mdns-if-"));
    env.vars.set("storage.path", storageDir);
    server = await MatterServer.create({
      config: loadConfig({
        REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
        REEVE_WORKLOAD_TOKEN: "rwt_test",
        MATTER_BRIDGE_PORT: "0",
        MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-mdns-if",
        MATTER_BRIDGE_NETWORK_INTERFACE: PINNED,
      }),
      environment: env,
    });
  });

  afterAll(async () => {
    await server?.close();
    await Environment.default.get(MdnsService).close();
    if (storageDir) {
      rmSync(storageDir, { recursive: true, force: true });
    }
  });

  it("sets the matter.js Environment variable the MdnsService reads", () => {
    expect(env.vars.get("mdns.networkInterface")).toBe(PINNED);
  });

  it("limits the live matter.js MdnsService to that interface", () => {
    expect(Environment.default.get(MdnsService).limitedToNetInterface).toBe(PINNED);
  });

  it("refuses to boot when the pinned interface does not exist (no silent auto-select)", async () => {
    await expect(
      MatterServer.create({
        config: loadConfig({
          REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
          REEVE_WORKLOAD_TOKEN: "rwt_test",
          MATTER_BRIDGE_PORT: "0",
          MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-mdns-bogus",
          MATTER_BRIDGE_NETWORK_INTERFACE: "reeve-no-such-nic0",
        }),
        environment: env,
      }),
    ).rejects.toThrow(NetworkInterfaceError);
  });
});
