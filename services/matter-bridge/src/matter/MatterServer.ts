import { Crypto, Endpoint, Environment, Seconds, ServerNode, VendorId } from "@matter/main";
import { AggregatorEndpoint } from "@matter/main/endpoints/aggregator";
import { CRYPTO_PBKDF_ITERATIONS_MIN } from "@matter/general";
import { DeviceCommissioner, FabricManager, PaseClient, PaseServer, SessionManager } from "@matter/protocol";
import {
  CommissioningFlowType,
  DiscoveryCapabilitiesSchema,
  FabricIndex,
  ManualPairingCodeCodec,
  QrPairingCodeCodec,
} from "@matter/types";

import type { MatterBridgeOptions } from "../config.js";
import { resolveCommissioningIdentity, type CommissioningIdentity } from "./AttestationProvider.js";
import { NetworkInterfaceError, resolveMdnsInterface } from "./networkInterface.js";
import { installFabricPeerCleanup } from "./FabricPeerCleanup.js";
import { pruneStalePeersInStorage } from "./StalePeerPrune.js";

export const AGGREGATOR_ENDPOINT_ID = "aggregator";

export const EVENT_BUFFER_CONFIG = {
  minEventAllowance: 1_000,
  maxEventAllowance: 1_200,
  minPriorityEventAllowance: { info: 200, debug: 200 },
} as const;

export interface EnhancedCommissioningWindow {
  readonly passcode: number;
  readonly discriminator: number;
  readonly qrPairingCode: string;
  readonly manualPairingCode: string;
}

export interface CommissioningStateView {
  readonly fabrics: Record<number, ExposedFabricInformationLike>;
  readonly pairingCodes: { readonly manualPairingCode: string; readonly qrPairingCode: string };
  readonly passcode: number;
  readonly discriminator: number;
}

export interface ExposedFabricInformationLike {
  readonly fabricIndex: number;
  readonly rootVendorId: number;
  readonly nodeId: bigint | number | string;
  readonly label?: string;
}

type FabricsChangedAction = "added" | "deleted" | "updated";

interface FabricsChangedEvents {
  readonly fabricsChanged: {
    on(handler: (fabricIndex: number, action: FabricsChangedAction) => void): void;
    off(handler: (fabricIndex: number, action: FabricsChangedAction) => void): void;
  };
}

export function generateCommissioningCodes(server: { readonly env: Environment }): {
  passcode: number;
  discriminator: number;
} {
  const crypto = server.env.get(Crypto);
  return {
    passcode: PaseClient.generateRandomPasscode(crypto),
    discriminator: PaseClient.generateRandomDiscriminator(crypto),
  };
}

export interface MatterServerOptions {
  readonly config: MatterBridgeOptions;
  readonly environment?: Environment;
  readonly identity?: CommissioningIdentity;
}

export class MatterServer {
  readonly #config: MatterBridgeOptions;
  readonly #identity: CommissioningIdentity;
  #server?: ServerNode;
  #aggregator?: Endpoint;
  #started = false;
  #stopFabricPeerCleanup: (() => void) | undefined;

  private constructor(opts: MatterServerOptions, identity: CommissioningIdentity) {
    this.#config = opts.config;
    this.#identity = identity;
  }

  get config(): MatterBridgeOptions {
    return this.#config;
  }

  get server(): ServerNode {
    if (this.#server === undefined) {
      throw new Error("MatterServer.create() has not completed.");
    }
    return this.#server;
  }

  get aggregator(): Endpoint {
    if (this.#aggregator === undefined) {
      throw new Error("MatterServer.create() has not completed.");
    }
    return this.#aggregator;
  }

  get identity(): CommissioningIdentity {
    return this.#identity;
  }

  get isStarted(): boolean {
    return this.#started;
  }

  static async create(opts: MatterServerOptions): Promise<MatterServer> {
    const environment = opts.environment ?? Environment.default;
    const identity = opts.identity ?? resolveCommissioningIdentity(opts.config);

    if (opts.environment === undefined) {
      environment.vars.set("storage.path", opts.config.storagePath);
    }

    const reachability = resolveMdnsInterface(opts.config.networkInterface);
    if (!reachability.ok) {
      throw new NetworkInterfaceError(reachability.message);
    }
    if (reachability.netInterface !== undefined) {
      environment.vars.set("mdns.networkInterface", reachability.netInterface);
    }

    await pruneStalePeersInStorage(environment, opts.config.bridgeUniqueId).catch((error: unknown) => {
      console.warn("[matter-bridge] bridge.stale_peer_prune_failed", {
        error: error instanceof Error ? error.message : String(error),
      });
    });

    const self = new MatterServer(opts, identity);

    const server = await ServerNode.create({
      id: opts.config.bridgeUniqueId,
      environment,
      network: { port: opts.config.matterPort, tcp: { incoming: true } },
      productDescription: { deviceType: AggregatorEndpoint.deviceType },
      basicInformation: {
        vendorName: "Reeve",
        vendorId: VendorId(identity.vendorId),
        nodeLabel: opts.config.deviceName,
        productName: opts.config.deviceName,
        productId: identity.productId,
        serialNumber: `reeve-${opts.config.bridgeUniqueId}`,
        uniqueId: opts.config.bridgeUniqueId,
      },
      operationalCredentials: {
        supportedFabrics: opts.config.supportedFabrics,
        ...(identity.certification !== undefined ? { certification: identity.certification } : {}),
      },
      events: { buffers: EVENT_BUFFER_CONFIG },
    });

    self.#server = server;
    self.#stopFabricPeerCleanup = installFabricPeerCleanup(server);

    const aggregator = new Endpoint(AggregatorEndpoint, { id: AGGREGATOR_ENDPOINT_ID });
    await server.add(aggregator);
    self.#aggregator = aggregator;

    return self;
  }

  async start(): Promise<void> {
    if (this.#started) {
      return;
    }
    await this.server.start();
    this.#started = true;
  }

  get isCommissioned(): boolean {
    return this.server.lifecycle.isCommissioned;
  }

  onLifecycle(handlers: {
    online?: () => void;
    offline?: () => void;
    commissioned?: () => void;
    decommissioned?: () => void;
  }): () => void {
    const lc = this.server.lifecycle;
    const offs: Array<() => void> = [];
    if (handlers.online) {
      lc.online.on(handlers.online);
      offs.push(() => lc.online.off(handlers.online!));
    }
    if (handlers.offline) {
      lc.offline.on(handlers.offline);
      offs.push(() => lc.offline.off(handlers.offline!));
    }
    if (handlers.commissioned) {
      lc.commissioned.on(handlers.commissioned);
      offs.push(() => lc.commissioned.off(handlers.commissioned!));
    }
    if (handlers.decommissioned) {
      lc.decommissioned.on(handlers.decommissioned);
      offs.push(() => lc.decommissioned.off(handlers.decommissioned!));
    }
    return () => {
      for (const off of offs) {
        off();
      }
    };
  }

  get commissioningState(): CommissioningStateView {
    return (this.server.state as { commissioning: CommissioningStateView }).commissioning;
  }

  fabrics(): ExposedFabricInformationLike[] {
    return Object.values(this.commissioningState.fabrics);
  }

  pairingCodes(): { manualPairingCode: string; qrPairingCode: string } {
    return { ...this.commissioningState.pairingCodes };
  }

  onFabricsChanged(handler: (fabricIndex: number, action: FabricsChangedAction) => void): () => void {
    const events = (this.server.events as { commissioning: FabricsChangedEvents }).commissioning;
    events.fabricsChanged.on(handler);
    return () => events.fabricsChanged.off(handler);
  }

  async openEnhancedCommissioningWindow(
    commissioningTimeoutSeconds: number,
  ): Promise<EnhancedCommissioningWindow> {
    if (commissioningTimeoutSeconds <= 0) {
      throw new Error(`Commissioning window timeout must be positive (got ${commissioningTimeoutSeconds}).`);
    }
    const crypto = this.server.env.get(Crypto);
    const commissioner = this.server.env.get(DeviceCommissioner);
    const sessions = this.server.env.get(SessionManager);

    const passcode = PaseClient.generateRandomPasscode(crypto);
    const discriminator = PaseClient.generateRandomDiscriminator(crypto);
    const salt = crypto.randomBytes(32);
    const iterations = CRYPTO_PBKDF_ITERATIONS_MIN;

    const pakePasscodeVerifier = await PaseClient.generatePakePasscodeVerifier(crypto, passcode, {
      iterations,
      salt,
    });

    await commissioner.allowEnhancedCommissioning(
      discriminator,
      PaseServer.fromVerificationValue(sessions, pakePasscodeVerifier, { iterations, salt }),
      { timeout: Seconds(commissioningTimeoutSeconds) },
    );

    const qrPairingCode = QrPairingCodeCodec.encode([
      {
        version: 0,
        vendorId: VendorId(this.identity.vendorId),
        productId: this.identity.productId,
        flowType: CommissioningFlowType.Standard,
        discriminator,
        passcode,
        discoveryCapabilities: DiscoveryCapabilitiesSchema.encode(this.#discoveryCapabilities()),
      },
    ]);
    const manualPairingCode = ManualPairingCodeCodec.encode({ discriminator, passcode });

    return { passcode, discriminator, qrPairingCode, manualPairingCode };
  }

  #discoveryCapabilities(): Record<string, boolean> {
    const net = (this.server.state as { network?: { discoveryCapabilities?: Record<string, boolean> } })
      .network;
    return net?.discoveryCapabilities ?? { onIpNetwork: true };
  }

  async revokeCommissioningWindow(): Promise<void> {
    try {
      await this.server.env.get(DeviceCommissioner).endCommissioning();
    } catch (error) {
      console.debug("[matter-bridge] bridge.revoke_commissioning_window_noop", {
        reason: (error as Error).message,
      });
    }
  }

  async openBasicCommissioningWindow(): Promise<void> {
    if (!this.server.lifecycle.isOnline) {
      return;
    }
    await this.revokeCommissioningWindow();
    if (this.isCommissioned) {
      return;
    }
    await this.server.env.get(DeviceCommissioner).allowBasicCommissioning();
  }

  async removeFabric(fabricIndex: number): Promise<number> {
    const fabrics = this.server.env.get(FabricManager);
    const fabric = fabrics.maybeFor(FabricIndex(fabricIndex));
    if (fabric === undefined) {
      return 11;
    }
    await fabric.leave();
    return 0;
  }

  async rotatePasscodeAndDiscriminator(
    codes?: { passcode: number; discriminator: number },
  ): Promise<{ passcode: number; discriminator: number }> {
    const next = codes ?? generateCommissioningCodes(this.server);
    await (this.server as unknown as { set(v: unknown): Promise<void> }).set({
      commissioning: { passcode: next.passcode, discriminator: next.discriminator },
    });
    return next;
  }

  async close(): Promise<void> {
    if (this.#server === undefined) {
      return;
    }
    this.#stopFabricPeerCleanup?.();
    this.#stopFabricPeerCleanup = undefined;
    await this.#server.close();
    this.#started = false;
  }
}
