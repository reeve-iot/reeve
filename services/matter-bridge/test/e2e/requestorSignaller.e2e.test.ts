import { createServer, type AddressInfo } from "node:net";
import { mkdtempSync } from "node:fs";
import { join } from "node:path";

import "@matter/nodejs";
import { ControllerBehavior, Environment, FabricId, NodeId, Seconds, ServerNode, VendorId } from "@matter/main";
import { StorageManager } from "@matter/general";
import { DeviceCommissioner, FabricManager, PeerAddress, PeerSet } from "@matter/protocol";
import { FabricIndex } from "@matter/types";
import { WebRtcTransportRequestorServer } from "@matter/main/behaviors/web-rtc-transport-requestor";
import { CameraControllerDevice } from "@matter/main/devices/camera-controller";
import { OnOffLightDevice } from "@matter/main/devices/on-off-light";
import { afterEach, describe, expect, it } from "vitest";

import { installFabricPeerCleanup } from "../../src/matter/FabricPeerCleanup.js";
import { pruneStalePeersInStorage } from "../../src/matter/StalePeerPrune.js";
import { MatterRequestorSignaller } from "../../src/matter/RequestorSignaller.js";
import { E2E_STORAGE_ROOT_ENV } from "./globalSetup.js";

const PASSCODE = 20202021;
const DISCRIMINATOR = 3171;

const closers: Array<() => Promise<void>> = [];

afterEach(async () => {
  while (closers.length > 0) {
    await closers.pop()!().catch(() => {});
  }
});

const directories = new WeakMap<Environment, string>();

function freshEnvironment(name: string): Environment {
  const directory = mkdtempSync(join(process.env[E2E_STORAGE_ROOT_ENV]!, `${name}-`));
  const environment = new Environment(name, Environment.default);
  directories.set(environment, directory);
  return pointAtStorage(environment);
}

function pointAtStorage(environment: Environment): Environment {
  environment.vars.set("storage.path", directories.get(environment)!);
  return environment;
}

async function freePort(): Promise<number> {
  const probe = createServer();
  await new Promise<void>((resolve) => probe.listen(0, "127.0.0.1", () => resolve()));
  const port = (probe.address() as AddressInfo).port;
  await new Promise<void>((resolve) => probe.close(() => resolve()));
  return port;
}

type Requestor = InstanceType<typeof WebRtcTransportRequestorServer>;

const received: Array<{ command: string; webRtcSessionId: number; sdp?: string }> = [];

class RecordingRequestor extends WebRtcTransportRequestorServer {
  override async answer(request: Parameters<Requestor["answer"]>[0]) {
    received.push({ command: "answer", webRtcSessionId: request.webRtcSessionId, sdp: request.sdp });
  }

  override async offer(request: Parameters<Requestor["offer"]>[0]) {
    received.push({ command: "offer", webRtcSessionId: request.webRtcSessionId, sdp: request.sdp });
  }
}

let sequence = 0;

async function startBridge(environment: Environment, port: number, id: string): Promise<ServerNode> {
  const bridge = await ServerNode.create({
    id,
    environment: pointAtStorage(environment),
    network: { port, tcp: { incoming: true } },
    commissioning: { passcode: PASSCODE, discriminator: DISCRIMINATOR },
    basicInformation: { vendorId: VendorId(0xfff1), productId: 0x8000 },
  });
  await bridge.add(OnOffLightDevice, { id: "light" });
  await bridge.start();
  closers.push(() => bridge.close());
  return bridge;
}

async function commissionController(bridge: ServerNode, bridgePort: number, name: string, fabricId: number) {
  const known = new Set(bridge.state.operationalCredentials.fabrics.map((f) => f.fabricIndex as number));
  const controller = await ServerNode.create({
    id: `requestor-controller-${name}-${++sequence}`,
    environment: freshEnvironment(`controller-${name}`),
    network: { port: await freePort(), tcp: { incoming: true, outgoing: true } },
    basicInformation: { vendorId: VendorId(0xfff1), productId: 0x8001 },
  });
  controller.behaviors.require(ControllerBehavior, {
    adminNodeId: NodeId(0x1b669),
    adminFabricId: FabricId(fabricId),
    adminFabricLabel: name,
    nodeIdAssignment: "random",
  });
  const requestorEndpoint = await controller.add(CameraControllerDevice.with(RecordingRequestor), {
    id: "webrtc-requestor",
  });
  await controller.start();
  closers.push(() => controller.close());

  const peer = await controller.peers.forDescriptor({
    addresses: [{ type: "udp", ip: "127.0.0.1", port: bridgePort }],
    discriminator: DISCRIMINATOR,
  } as never);
  await peer.commission({ passcode: PASSCODE, timeout: Seconds(60) } as never);

  const fabric = bridge.state.operationalCredentials.fabrics.find((f) => !known.has(f.fabricIndex as number));
  return { requestorEndpoint: requestorEndpoint.number, fabricIndex: fabric!.fabricIndex as number };
}

async function commissionedBridge() {
  const bridgePort = await freePort();
  const bridgeEnvironment = freshEnvironment("bridge");
  const bridgeId = `requestor-bridge-${++sequence}`;
  const bridge = await startBridge(bridgeEnvironment, bridgePort, bridgeId);
  const first = await commissionController(bridge, bridgePort, "a", 1);
  return { bridge, bridgeEnvironment, bridgeId, bridgePort, ...first };
}

async function twiceCommissionedBridge() {
  const base = await commissionedBridge();
  await base.bridge.env.get(DeviceCommissioner).allowBasicCommissioning();
  const second = await commissionController(base.bridge, base.bridgePort, "b", 2);
  return { ...base, second };
}

async function persistedClientNodes(bridge: ServerNode): Promise<string[]> {
  const nodes = bridge.env.get(StorageManager).createContext("nodes");
  const persisted: string[] = [];
  for (const id of await nodes.contexts()) {
    const commissioning = nodes.createContext(id).createContext("endpoints").createContext("0").createContext("commissioning");
    if (await commissioning.has("peerAddress")) {
      persisted.push(id);
    }
  }
  return persisted;
}

async function until(condition: () => boolean | Promise<boolean>, what: string): Promise<void> {
  const deadline = Date.now() + 30_000;
  while (!(await condition())) {
    if (Date.now() > deadline) {
      throw new Error(`Timed out waiting for ${what}`);
    }
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
}

describe("MatterRequestorSignaller against a real commissioning controller", () => {
  it("delivers the Answer to the controller's Requestor endpoint, which the bridge never interviewed", async () => {
    const { bridge, requestorEndpoint, fabricIndex } = await commissionedBridge();
    const egress = new MatterRequestorSignaller({ node: bridge }).forSession({
      webRtcSessionId: 9,
      fabricIndex,
      peerNodeId: 0x1b669n,
      peerEndpointId: requestorEndpoint,
    });

    await egress.answer("v=0\r\n");

    expect(received).toContainEqual({ command: "answer", webRtcSessionId: 9, sdp: "v=0\r\n" });
  }, 120_000);

  it("persists no client node for the controller it invokes", async () => {
    const { bridge, requestorEndpoint, fabricIndex } = await commissionedBridge();
    const egress = new MatterRequestorSignaller({ node: bridge }).forSession({
      webRtcSessionId: 10,
      fabricIndex,
      peerNodeId: 0x1b669n,
      peerEndpointId: requestorEndpoint,
    });

    await egress.offer("v=0\r\no=offer\r\n");

    expect(received).toContainEqual({ command: "offer", webRtcSessionId: 10, sdp: "v=0\r\no=offer\r\n" });
    expect([...bridge.peers]).toEqual([]);
    expect(await persistedClientNodes(bridge)).toEqual([]);
  }, 120_000);

  it("restarts on the same storage after the controller's fabric was removed", async () => {
    const { bridge, bridgeEnvironment, bridgeId, bridgePort, requestorEndpoint, fabricIndex } = await commissionedBridge();
    await new MatterRequestorSignaller({ node: bridge })
      .forSession({ webRtcSessionId: 11, fabricIndex, peerNodeId: 0x1b669n, peerEndpointId: requestorEndpoint })
      .answer("v=0\r\n");

    await bridge.env.get(FabricManager).for(fabricIndex as never).leave();
    await until(() => !bridge.lifecycle.isCommissioned, "the bridge to leave its last fabric");
    await bridge.close();

    const restarted = await startBridge(bridgeEnvironment, bridgePort, bridgeId);

    expect(restarted.lifecycle.isOnline).toBe(true);
    expect([...restarted.peers]).toEqual([]);
  }, 120_000);

  it("deletes only the client nodes of the removed fabric, and the node stays commissioned", async () => {
    const { bridge, fabricIndex, second } = await twiceCommissionedBridge();
    const stop = installFabricPeerCleanup(bridge);
    closers.push(async () => stop());
    await bridge.peers.forAddress({ fabricIndex: fabricIndex as never, nodeId: 0x1b669n as never });
    await bridge.peers.forAddress({ fabricIndex: second.fabricIndex as never, nodeId: 0x1b669n as never });
    expect(await persistedClientNodes(bridge)).toHaveLength(2);

    await bridge.env.get(FabricManager).for(fabricIndex as never).leave();

    await until(async () => (await persistedClientNodes(bridge)).length === 1, "the client node to be deleted");
    expect([...bridge.peers].map((node) => (node as unknown as { peerAddress: { fabricIndex: number } }).peerAddress.fabricIndex))
      .toEqual([second.fabricIndex]);
    expect(bridge.lifecycle.isCommissioned).toBe(true);
  }, 180_000);

  it("drops the protocol peers of a removed fabric and keeps those of the others", async () => {
    const { bridge, fabricIndex, second } = await twiceCommissionedBridge();
    const stop = installFabricPeerCleanup(bridge);
    closers.push(async () => stop());
    const peerOf = (index: number) =>
      bridge.env.get(PeerSet).get(PeerAddress({ fabricIndex: FabricIndex(index), nodeId: NodeId(0x1b669n) }));
    expect(peerOf(fabricIndex)).toBeDefined();
    expect(peerOf(second.fabricIndex)).toBeDefined();

    await bridge.env.get(FabricManager).for(fabricIndex as never).leave();

    await until(() => peerOf(fabricIndex) === undefined, "the protocol peer to be dropped");
    expect(peerOf(second.fabricIndex)).toBeDefined();
  }, 180_000);

  it("fails an invoke for a removed fabric at once instead of waiting out the connection", async () => {
    const { bridge, fabricIndex, requestorEndpoint } = await twiceCommissionedBridge();
    const egress = new MatterRequestorSignaller({ node: bridge }).forSession({
      webRtcSessionId: 12,
      fabricIndex,
      peerNodeId: 0x1b669n,
      peerEndpointId: requestorEndpoint,
    });
    await egress.answer("v=0\r\n");
    await bridge.env.get(FabricManager).for(fabricIndex as never).leave();
    expect(bridge.lifecycle.isCommissioned).toBe(true);
    const before = received.length;

    const started = Date.now();
    await egress.end(0);

    expect(Date.now() - started).toBeLessThan(5_000);
    expect(received).toHaveLength(before);
  }, 180_000);

  it("prunes what matter.js itself persisted for a removed fabric, and the node restarts", async () => {
    const { bridge, bridgeEnvironment, bridgeId, bridgePort, fabricIndex } = await twiceCommissionedBridge();
    await bridge.peers.forAddress({ fabricIndex: fabricIndex as never, nodeId: 0x1b669n as never });
    await bridge.close();
    expect(await pruneStalePeersInStorage(pointAtStorage(bridgeEnvironment), bridgeId)).toEqual([]);

    const again = await startBridge(bridgeEnvironment, bridgePort, bridgeId);
    expect(await persistedClientNodes(again)).toHaveLength(1);
    await again.env.get(FabricManager).for(fabricIndex as never).leave();
    expect(again.lifecycle.isCommissioned).toBe(true);
    await again.close();

    expect(await pruneStalePeersInStorage(pointAtStorage(bridgeEnvironment), bridgeId)).toEqual([
      { nodeId: expect.any(String), fabricIndex },
    ]);
    const third = await startBridge(bridgeEnvironment, bridgePort, bridgeId);
    expect(third.lifecycle.isOnline).toBe(true);
    expect(await persistedClientNodes(third)).toEqual([]);
  }, 180_000);
});
