import type { MatterServer } from "./MatterServer.js";
import type { CredentialDurabilityGuard } from "./DurableStorage.js";
import { FabricObserver } from "./FabricObserver.js";
import {
  computeCommissioningState,
  computeFabricList,
  type ExposedFabric,
  type OpenWindow,
} from "../health/CommissioningState.js";
import type {
  MatterBridgeCommissioningState,
  MatterBridgeFabricEvent,
  MatterBridgeFabricList,
} from "../protocol/index.js";

export const DEFAULT_PAIRING_WINDOW_SECONDS = 900;

export interface OpenPairingWindowResult {
  readonly qrPairingCode: string;
  readonly manualPairingCode: string;
  readonly expiresAt: Date;
}

export interface CommissioningPublishSinks {
  readonly emitCommissioningState: (state: MatterBridgeCommissioningState) => void;
  readonly emitFabricList: (list: MatterBridgeFabricList) => void;
  readonly emitFabricEvent: (event: MatterBridgeFabricEvent) => void;
}

export interface CommissioningControllerOptions {
  readonly server: MatterServer;
  readonly sinks: CommissioningPublishSinks;
  readonly windowSeconds?: number;
  readonly durability?: CredentialDurabilityGuard;
}

export class CommissioningController {
  readonly #server: MatterServer;
  readonly #sinks: CommissioningPublishSinks;
  readonly #windowSeconds: number;
  readonly #durability: CredentialDurabilityGuard | undefined;

  #openWindow: OpenWindow | undefined;
  #windowTimer: ReturnType<typeof setTimeout> | undefined;
  readonly #fabricObserver = new FabricObserver();
  #disposed = false;
  #unsubscribers: Array<() => void> = [];

  constructor(opts: CommissioningControllerOptions) {
    this.#server = opts.server;
    this.#sinks = opts.sinks;
    this.#windowSeconds = opts.windowSeconds ?? DEFAULT_PAIRING_WINDOW_SECONDS;
    this.#durability = opts.durability;
  }

  get isWindowOpen(): boolean {
    return this.#openWindow !== undefined;
  }

  attach(): void {
    if (this.#unsubscribers.length > 0) {
      return;
    }
    this.#fabricObserver.seed(this.#exposedFabrics());

    this.#unsubscribers.push(
      this.#server.onLifecycle({
        online: () => this.#safe("online", () => this.republishCommissioningState()),
        commissioned: () =>
          this.#safe("commissioned", async () => {
            await this.#durability?.flush();
            this.#closeWindow();
            this.republishCommissioningState();
          }),
        decommissioned: () =>
          this.#safe("decommissioned", async () => {
            await this.#server.rotatePasscodeAndDiscriminator();
            await this.#durability?.flush();
            this.#closeWindow();
            this.republishCommissioningState();
            this.republishFabricList();
          }),
      }),
    );

    this.#unsubscribers.push(
      this.#server.onFabricsChanged((fabricIndex, action) =>
        this.#safe("fabricsChanged", () => this.#onFabricsChanged(fabricIndex, action)),
      ),
    );
  }

  dispose(): void {
    this.#disposed = true;
    this.#clearWindowTimer();
    for (const off of this.#unsubscribers) {
      off();
    }
    this.#unsubscribers = [];
  }

  async openPairingWindow(windowSeconds: number = this.#windowSeconds): Promise<OpenPairingWindowResult> {
    const expiresAt = new Date(Date.now() + windowSeconds * 1000);

    if (!this.#server.isCommissioned) {
      await this.#server.openBasicCommissioningWindow();
      if (this.#server.isCommissioned) {
        return this.openPairingWindow(windowSeconds);
      }
      const base = this.#server.pairingCodes();
      this.#openWindow = {
        kind: "initial",
        qrPairingCode: base.qrPairingCode,
        manualPairingCode: base.manualPairingCode,
        expiresAt,
      };
      this.republishCommissioningState();
      return { qrPairingCode: base.qrPairingCode, manualPairingCode: base.manualPairingCode, expiresAt };
    }

    if (this.#openWindow !== undefined) {
      await this.#server.revokeCommissioningWindow();
      this.#clearWindowTimer();
      this.#openWindow = undefined;
    }

    const fresh = await this.#server.openEnhancedCommissioningWindow(windowSeconds);

    this.#openWindow = {
      kind: "enhanced",
      qrPairingCode: fresh.qrPairingCode,
      manualPairingCode: fresh.manualPairingCode,
      expiresAt,
    };

    this.#windowTimer = setTimeout(() => {
      this.#safe("window-timeout", async () => {
        await this.#server.revokeCommissioningWindow();
        this.#closeWindow();
        this.republishCommissioningState();
      });
    }, windowSeconds * 1000);
    this.#windowTimer.unref?.();

    this.republishCommissioningState();
    return {
      qrPairingCode: fresh.qrPairingCode,
      manualPairingCode: fresh.manualPairingCode,
      expiresAt,
    };
  }

  async removeFabric(fabricIndex: number): Promise<number> {
    const status = await this.#server.removeFabric(fabricIndex);
    await this.#durability?.flush();
    this.republishFabricList();
    this.republishCommissioningState();
    return status;
  }

  async rotateCodes(): Promise<void> {
    if (this.#openWindow === undefined) {
      this.republishCommissioningState();
      return;
    }
    if (!this.#server.isCommissioned) {
      await this.#server.rotatePasscodeAndDiscriminator();
      await this.#durability?.flush();
      if (this.#openWindow === undefined) {
        this.republishCommissioningState();
        return;
      }
    }
    await this.openPairingWindow();
  }

  republishCommissioningState(): void {
    this.#sinks.emitCommissioningState(this.currentCommissioningState());
  }

  republishFabricList(): void {
    this.#sinks.emitFabricList(this.currentFabricList());
  }

  currentCommissioningState(): MatterBridgeCommissioningState {
    return computeCommissioningState({
      commissioned: this.#server.isCommissioned,
      vendorId: this.#server.identity.vendorId,
      productId: this.#server.identity.productId,
      ...(this.#openWindow !== undefined ? { window: this.#openWindow } : {}),
    });
  }

  currentFabricList(): MatterBridgeFabricList {
    return computeFabricList(this.#exposedFabrics());
  }

  #onFabricsChanged(_fabricIndex: number, action: "added" | "deleted" | "updated"): void {
    const { list, events } = this.#fabricObserver.reconcile(this.#exposedFabrics());
    for (const event of events) {
      this.#sinks.emitFabricEvent(event);
    }
    if (action === "added") {
      this.#closeWindow();
    }
    this.#sinks.emitFabricList(list);
    this.republishCommissioningState();
  }

  #exposedFabrics(): ExposedFabric[] {
    return this.#server.fabrics().map((f) => ({
      fabricIndex: f.fabricIndex,
      rootVendorId: f.rootVendorId,
      nodeId: f.nodeId,
      ...(f.label !== undefined ? { label: f.label } : {}),
    }));
  }

  #closeWindow(): void {
    this.#clearWindowTimer();
    this.#openWindow = undefined;
  }

  #clearWindowTimer(): void {
    if (this.#windowTimer !== undefined) {
      clearTimeout(this.#windowTimer);
      this.#windowTimer = undefined;
    }
  }

  #safe(where: string, fn: () => void | Promise<void>): void {
    if (this.#disposed) {
      return;
    }
    try {
      const r = fn();
      if (r instanceof Promise) {
        r.catch((error: unknown) =>
          console.error(`[matter-bridge] bridge.commissioning_hook_failed`, { where, error }),
        );
      }
    } catch (error) {
      console.error(`[matter-bridge] bridge.commissioning_hook_failed`, { where, error });
    }
  }
}
