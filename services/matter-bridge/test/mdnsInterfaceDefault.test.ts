import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Environment } from "@matter/main";
import { MdnsService } from "@matter/protocol";
import { afterAll, beforeAll, describe, expect, it } from "vitest";

import { loadConfig } from "../src/config.js";
import { MatterServer } from "../src/matter/MatterServer.js";

describe("no MATTER_BRIDGE_NETWORK_INTERFACE leaves matter.js auto-selecting", () => {
  let env: Environment;
  let storageDir: string;
  let server: MatterServer;

  beforeAll(async () => {
    env = new Environment("mdns-interface-default-test", Environment.default);
    storageDir = mkdtempSync(join(tmpdir(), "mb-mdns-def-"));
    env.vars.set("storage.path", storageDir);
    server = await MatterServer.create({
      config: loadConfig({
        REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
        REEVE_WORKLOAD_TOKEN: "rwt_test",
        MATTER_BRIDGE_PORT: "0",
        MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-mdns-def",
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

  it("leaves the Environment variable unset", () => {
    expect(env.vars.get("mdns.networkInterface")).toBeUndefined();
  });

  it("leaves the live matter.js MdnsService unlimited", () => {
    expect(Environment.default.get(MdnsService).limitedToNetInterface).toBeUndefined();
  });
});
