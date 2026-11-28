import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Endpoint, EndpointType, Environment, ServerNode, VendorId } from "@matter/main";
import { AggregatorEndpoint } from "@matter/main/endpoints/aggregator";
import { afterEach, describe, expect, it } from "vitest";

import { loadConfig } from "../src/config.js";
import { MatterServer } from "../src/matter/MatterServer.js";

const storageDirs: string[] = [];

function freshEnvironment(): Environment {
  const dir = mkdtempSync(join(tmpdir(), "mb-adv-"));
  storageDirs.push(dir);
  const env = new Environment("commissionable-advertisement", Environment.default);
  env.vars.set("storage.path", dir);
  return env;
}

afterEach(() => {
  while (storageDirs.length > 0) {
    rmSync(storageDirs.pop()!, { recursive: true, force: true });
  }
});

describe("commissionable advertisement on an empty bridge", () => {
  it("CONTROL: matter.js infers no device type for a childless Aggregator", async () => {
    const env = freshEnvironment();
    const node = await ServerNode.create({
      id: "control-bridge",
      environment: env,
      network: { port: 0 },
      basicInformation: { vendorId: VendorId(0xfff1), productId: 0x8000 },
    });
    try {
      await node.add(new Endpoint(AggregatorEndpoint, { id: "aggregator" }));

      expect(node.state.productDescription.deviceType).toBe(EndpointType.UNKNOWN_DEVICE_TYPE);
    } finally {
      await node.close();
    }
  });

  it("declares the Aggregator device type so a childless bridge still advertises", async () => {
    const env = freshEnvironment();
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
      REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-adv",
    });
    const server = await MatterServer.create({ config, environment: env });
    try {
      expect(server.aggregator.parts.size).toBe(0);

      expect(server.server.state.productDescription.deviceType).not.toBe(
        EndpointType.UNKNOWN_DEVICE_TYPE,
      );
      expect(server.server.state.productDescription.deviceType).toBe(AggregatorEndpoint.deviceType);
    } finally {
      await server.close();
    }
  });

  it("keeps the Aggregator device type after bridged endpoints are added", async () => {
    const env = freshEnvironment();
    const config = loadConfig({
      REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
      REEVE_WORKLOAD_TOKEN: "rwt_test",
      MATTER_BRIDGE_PORT: "0",
      MATTER_BRIDGE_UNIQUE_ID: "reeve-bridge-adv-2",
    });
    const server = await MatterServer.create({ config, environment: env });
    try {
      await server.aggregator.add(new Endpoint(AggregatorEndpoint, { id: "late-child" }));

      expect(server.server.state.productDescription.deviceType).toBe(AggregatorEndpoint.deviceType);
    } finally {
      await server.close();
    }
  });
});
