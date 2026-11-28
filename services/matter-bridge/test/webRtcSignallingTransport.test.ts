import { createServer, connect, type AddressInfo } from "node:net";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import "@matter/nodejs";
import { Environment, ServerNode, VendorId } from "@matter/main";
import { afterAll, describe, expect, it } from "vitest";

import { loadConfig } from "../src/config.js";
import { MatterServer } from "../src/matter/MatterServer.js";

const storageDirs: string[] = [];

function freshEnvironment(): Environment {
  const directory = mkdtempSync(join(tmpdir(), "reeve-matter-tcp-"));
  storageDirs.push(directory);
  const environment = new Environment("webrtc-signalling-transport", Environment.default);
  environment.vars.set("storage.path", directory);
  return environment;
}

afterAll(() => {
  while (storageDirs.length > 0) {
    rmSync(storageDirs.pop()!, { recursive: true, force: true });
  }
});

async function freePort(): Promise<number> {
  const probe = createServer();
  await new Promise<void>((resolve) => probe.listen(0, "127.0.0.1", () => resolve()));
  const port = (probe.address() as AddressInfo).port;
  await new Promise<void>((resolve) => probe.close(() => resolve()));
  return port;
}

async function tcpAccepted(port: number, timeoutMs = 5_000): Promise<boolean> {
  return new Promise<boolean>((resolve) => {
    const socket = connect({ port, host: "127.0.0.1" });
    const settle = (accepted: boolean): void => {
      socket.destroy();
      resolve(accepted);
    };
    socket.setTimeout(timeoutMs, () => settle(false));
    socket.once("connect", () => settle(true));
    socket.once("error", () => settle(false));
  });
}

function bridgeConfig(port: number, uniqueId: string): ReturnType<typeof loadConfig> {
  return loadConfig({
    REEVE_GATEWAY_URL: "wss://x/ws/workloads/matter-bridge-1",
    REEVE_WORKLOAD_TOKEN: "rwt_test",
    MATTER_BRIDGE_PORT: String(port),
    MATTER_BRIDGE_UNIQUE_ID: uniqueId,
  });
}

describe("WebRTC signalling needs a large-payload session", () => {
  it("CONTROL: a ServerNode configured with only a port refuses TCP on it", async () => {
    const port = await freePort();
    const node = await ServerNode.create({
      id: "control-no-tcp",
      environment: freshEnvironment(),
      network: { port },
      basicInformation: { vendorId: VendorId(0xfff1), productId: 0x8000 },
    });
    try {
      await node.start();

      expect(await tcpAccepted(port)).toBe(false);
    } finally {
      await node.close();
    }
  }, 60_000);

  it("accepts a TCP connection on the Matter port, so ProvideOffer is reachable at all", async () => {
    const port = await freePort();
    const server = await MatterServer.create({
      config: bridgeConfig(port, "reeve-bridge-tcp"),
      environment: freshEnvironment(),
    });
    try {
      await server.start();

      expect(
        await tcpAccepted(port),
        "the bridge listens on TCP; without it every WebRTC signalling invoke is InvalidTransportType",
      ).toBe(true);
    } finally {
      await server.close();
    }
  }, 60_000);
});
