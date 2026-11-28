import { networkInterfaces } from "node:os";

import "@matter/nodejs";
import { Environment } from "@matter/main";

import { loadConfig, type MatterBridgeOptions } from "./config.js";
import { closeAllWebRtcSessions } from "./matter/clusters/cameraWebRtc.js";
import { MatterServer } from "./matter/MatterServer.js";
import { MatterRequestorSignaller } from "./matter/RequestorSignaller.js";
import { CommissioningController } from "./matter/CommissioningController.js";
import { CredentialDurabilityGuard } from "./matter/DurableStorage.js";
import { EndpointFactory } from "./matter/EndpointFactory.js";
import { NetworkInterfaceError, resolveMdnsInterface } from "./matter/networkInterface.js";
import { createDefaultMapperRegistry } from "./matter/registry.js";
import { SessionBridgeClient } from "./session/SessionBridgeClient.js";
import { BridgeWorker } from "./bridge/BridgeWorker.js";
import { ExposureStore } from "./bridge/ExposureStore.js";
import { FileExposurePersistence } from "./bridge/FileExposurePersistence.js";
import { SessionCommandSink } from "./bridge/SessionCommandSink.js";
import { BackendCameraStream } from "./bridge/BackendCameraStream.js";
import { SessionMediaTicketSource } from "./bridge/SessionMediaTicketSource.js";
import { SessionSnapshotSource } from "./bridge/SessionSnapshotSource.js";
import { SessionSceneSink } from "./bridge/SessionSceneSink.js";
import { StateFeed } from "./bridge/StateFeed.js";
import { offlineHealth, onlineHealth } from "./health/healthMessage.js";
import { HealthServer } from "./health/HealthServer.js";
import { loadMediaModule } from "./media/loadMediaModule.js";

export interface Ipv6Preflight {
  readonly ok: boolean;
  readonly addresses: readonly string[];
  readonly message: string;
}

export function checkIpv6(interfaces = networkInterfaces(), onlyInterface?: string): Ipv6Preflight {
  const usable: string[] = [];
  for (const [name, addrs] of Object.entries(interfaces)) {
    if (onlyInterface !== undefined && name !== onlyInterface) {
      continue;
    }
    for (const addr of addrs ?? []) {
      if (addr.family !== "IPv6") {
        continue;
      }
      if (addr.internal) {
        continue;
      }
      usable.push(`${addr.address}%${name}`);
    }
  }

  if (usable.length === 0) {
    const scope =
      onlyInterface === undefined
        ? "no usable non-loopback IPv6 address found"
        : `no usable non-loopback IPv6 address found on the pinned interface "${onlyInterface}" ` +
          "(MATTER_BRIDGE_NETWORK_INTERFACE)";
    return {
      ok: false,
      addresses: [],
      message:
        `IPv6 pre-flight FAILED: ${scope}. Matter-over-IP ` +
        "requires IPv6 + mDNS on one L2 segment. Enable IPv6 on the host network interface " +
        "(hostNetwork / network_mode: host) and ensure the bridge can advertise over IPv6.",
    };
  }

  return {
    ok: true,
    addresses: usable,
    message: `IPv6 pre-flight OK: ${usable.length} usable address(es) [${usable.join(", ")}].`,
  };
}

export class Ipv6PreflightError extends Error {
  readonly exitCode = 78;
  constructor(message: string) {
    super(message);
    this.name = "Ipv6PreflightError";
  }
}

export interface RunningBridge {
  readonly server: MatterServer;
  readonly worker: BridgeWorker;
  readonly commissioning: CommissioningController;
  readonly config: MatterBridgeOptions;
  readonly health: HealthServer;
  shutdown(): Promise<void>;
}

const SHUTDOWN_FLUSH_TIMEOUT_MS = 2_000;

export async function runBridge(env: NodeJS.ProcessEnv = process.env): Promise<RunningBridge> {
  const config = loadConfig(env);
  console.log(
    `[matter-bridge] config loaded: instance=${config.instanceId} gateway=${config.gatewayUrl} ` +
      `vendorId=0x${config.vendorId.toString(16)} productId=0x${config.productId.toString(16)}`,
  );

  let sessionRef: SessionBridgeClient | undefined;
  let sessionConnectedRef = false;
  let serverRef: MatterServer | undefined;
  let factoryRef: EndpointFactory | undefined;
  let commissioningRef: CommissioningController | undefined;
  const health = new HealthServer(
    {
      sessionConnected: () => sessionConnectedRef,
      nodeStarted: () => serverRef?.isStarted ?? false,
      fabricCount: () => commissioningRef?.currentFabricList().fabrics.length ?? 0,
      bridgedEndpointCount: () => factoryRef?.size ?? 0,
      devicesWithoutEndpointsCount: () => factoryRef?.devicesWithoutEndpointsCount ?? 0,
    },
    config.healthPort,
  );
  await health.start();
  console.log(`[matter-bridge] health server listening on :${config.healthPort} (/healthz, /readyz, /metrics).`);

  const reachability = resolveMdnsInterface(config.networkInterface);
  if (!reachability.ok) {
    console.error(`[matter-bridge] ${reachability.message}`);
    throw new NetworkInterfaceError(reachability.message);
  }
  console.log(`[matter-bridge] ${reachability.message}`);

  const preflight = checkIpv6(networkInterfaces(), reachability.netInterface);
  if (!preflight.ok) {
    console.error(`[matter-bridge] ${preflight.message}`);
    throw new Ipv6PreflightError(preflight.message);
  }
  console.log(`[matter-bridge] ${preflight.message}`);

  const instanceId = config.instanceId;

  const server = await MatterServer.create({ config });
  serverRef = server;

  const durability = new CredentialDurabilityGuard(config.storagePath);

  const store = new ExposureStore(FileExposurePersistence.under(config.storagePath));
  await store.load();
  const registry = createDefaultMapperRegistry();

  let worker!: BridgeWorker;
  const session = new SessionBridgeClient({
    gatewayUrl: config.gatewayUrl,
    token: config.gatewayToken,
    instanceId,
    appVersion: config.appVersion,
    specHash: config.specHash,
    onInboundCommand: (commandKind, payloadJson) =>
      void worker.handleInboundCommand(commandKind, payloadJson),
    onCommandResponse: (response) => worker.commandSink.handleResponse(response),
    observer: {
      onReconnected: async () => {
        sessionConnectedRef = true;
        await worker.emitReconnectSnapshot();
        await worker.publishHealth(onlineHealth(instanceId));
      },
    },
  });
  sessionRef = session;

  const commandSink = new SessionCommandSink({ publisher: session });
  const sceneSink = new SessionSceneSink({ publisher: session });
  const snapshotSource = new SessionSnapshotSource({ publisher: session });
  const mediaTicketSource = new SessionMediaTicketSource({ publisher: session });

  const mediaModule = await loadMediaModule(config.backendUrl);
  const mediaPlane =
    mediaModule === undefined
      ? undefined
      : {
          webRtcMediaPort: new mediaModule.NodeDataChannelMediaPort({
            streams: new BackendCameraStream({
              tickets: mediaTicketSource,
              backendUrl: config.backendUrl,
              gatewayToken: config.gatewayToken,
            }),
            udpPort: config.mediaPort,
          }),
          requestorSignaller: new MatterRequestorSignaller({ node: server.server }),
        };
  console.log(
    mediaPlane === undefined
      ? "[matter-bridge] no REEVE_BACKEND_URL — cameras are exposed as snapshot-only."
      : `[matter-bridge] media plane enabled on udp/${config.mediaPort} — cameras expose the full Matter camera type.`,
  );

  const factory = new EndpointFactory({
    aggregator: server.aggregator,
    exposureStore: store,
    registry,
    sink: commandSink,
    sceneSink,
    snapshotSource,
    ...(mediaPlane ?? {}),
  });
  factoryRef = factory;
  const stateFeed = new StateFeed({
    factory,
    registry,
    resolveDescriptor: (id) => store.get(id)?.availabilityDescriptor,
  });

  const commissioning = new CommissioningController({
    server,
    durability,
    sinks: {
      emitCommissioningState: (state) =>
        void worker.publishCommissioningState(state).catch((error: unknown) =>
          console.error("[matter-bridge] bridge.commissioning_state_publish_failed", { error }),
        ),
      emitFabricList: (list) =>
        void worker.publishFabricList(list).catch((error: unknown) =>
          console.error("[matter-bridge] bridge.fabric_list_publish_failed", { error }),
        ),
      emitFabricEvent: (event) =>
        void worker.publishFabricEvent(event).catch((error: unknown) =>
          console.error("[matter-bridge] bridge.fabric_event_publish_failed", { error }),
        ),
    },
  });
  commissioningRef = commissioning;

  worker = new BridgeWorker({
    publisher: session,
    instanceId,
    factory,
    store,
    stateFeed,
    commandSink,
    commissioning,
    snapshotSource,
    mediaTicketSource,
    onEndpointBuildStuck: () => {
      console.error("[matter-bridge] an endpoint build is stuck; exiting so the workload restarts the bridge.");
      process.exit(1);
    },
  });

  commissioning.attach();

  await worker.rebuildFromStore();

  session.start();

  await server.start();
  console.log(
    `[matter-bridge] node started — ${server.isCommissioned ? "OPERATIONAL" : "COMMISSIONABLE"} ` +
      `(${factory.size} endpoint(s)).`,
  );

  let shuttingDown = false;
  const shutdown = async (): Promise<void> => {
    if (shuttingDown) {
      return;
    }
    shuttingDown = true;
    console.log("[matter-bridge] SIGTERM — graceful shutdown.");
    worker.stopAccepting();
    await Promise.race([
      stateFeed.stop(),
      new Promise<void>((resolve) => {
        const timer = setTimeout(resolve, SHUTDOWN_FLUSH_TIMEOUT_MS);
        timer.unref?.();
      }),
    ]);
    await drainInFlight(commandSink, SHUTDOWN_FLUSH_TIMEOUT_MS);
    commandSink.cancelAll("bridge shutting down");
    snapshotSource.cancelAll("bridge shutting down");
    mediaTicketSource.cancelAll("bridge shutting down");
    await closeAllWebRtcSessions().catch((error: unknown) =>
      console.error("[matter-bridge] bridge.webrtc_shutdown_failed", { error }),
    );
    commissioning.dispose();
    await worker.publishHealth(offlineHealth(instanceId)).catch(() => {});
    sessionConnectedRef = false;
    await server.close().catch((error: unknown) =>
      console.error("[matter-bridge] bridge.server_close_failed", { error }),
    );
    await session.stop().catch(() => {});
    await health.stop().catch(() => {});
    console.log("[matter-bridge] shutdown complete.");
  };

  void sessionRef;
  return { server, worker, commissioning, config, health, shutdown };
}

async function drainInFlight(sink: SessionCommandSink, timeoutMs: number): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  while (sink.inFlight > 0 && Date.now() < deadline) {
    await new Promise<void>((resolve) => {
      const t = setTimeout(resolve, 50);
      t.unref?.();
    });
  }
}

export async function bootstrap(env: NodeJS.ProcessEnv = process.env): Promise<MatterBridgeOptions> {
  const config = loadConfig(env);
  const preflight = checkIpv6();
  if (!preflight.ok) {
    console.error(`[matter-bridge] ${preflight.message}`);
    throw new Ipv6PreflightError(preflight.message);
  }
  console.log(`[matter-bridge] ${preflight.message}`);
  void Environment.default;
  return config;
}

const isDirectRun = process.argv[1] !== undefined && import.meta.url === `file://${process.argv[1]}`;

if (isDirectRun) {
  runBridge()
    .then((bridge) => {
      const onSignal = (signal: string): void => {
        console.log(`[matter-bridge] received ${signal}.`);
        bridge
          .shutdown()
          .then(() => process.exit(0))
          .catch((error: unknown) => {
            console.error("[matter-bridge] shutdown failed:", error);
            process.exit(1);
          });
      };
      process.on("SIGTERM", () => onSignal("SIGTERM"));
      process.on("SIGINT", () => onSignal("SIGINT"));
    })
    .catch((error: unknown) => {
      let exitCode = 1;
      if (error instanceof Ipv6PreflightError || error instanceof NetworkInterfaceError) {
        exitCode = error.exitCode;
        console.error(`[matter-bridge] fatal: ${error.message}`);
      } else {
        console.error("[matter-bridge] fatal:", error);
      }
      process.exit(exitCode);
    });
}
