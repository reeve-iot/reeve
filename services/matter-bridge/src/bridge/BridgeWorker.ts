import type { EndpointFactory } from "../matter/EndpointFactory.js";
import type { CommissioningController } from "../matter/CommissioningController.js";
import { SessionDataKind, SessionProtocol } from "@reeve-iot/workload-client";
import { MatterBridgeCommandKinds, MatterBridgeDataKinds } from "../session/frames.js";
import type { SessionPublisher } from "../session/SessionBridgeClient.js";
import type {
  AdapterHealthMessage,
  MatterBridgeCommissioningRequest,
  MatterBridgeCommissioningState,
  MatterBridgeExposeDevice,
  MatterBridgeExposeRemove,
  MatterBridgeExposeSnapshot,
  MatterBridgeFabricEvent,
  MatterBridgeFabricList,
  MatterBridgeMediaTicketResponse,
  MatterBridgeSnapshotResponse,
  MatterBridgeStateMessage,
} from "../protocol/index.js";
import type { ExposureStore } from "./ExposureStore.js";
import type { SessionCommandSink } from "./SessionCommandSink.js";
import type { SessionMediaTicketSource } from "./SessionMediaTicketSource.js";
import type { SessionSnapshotSource } from "./SessionSnapshotSource.js";
import type { StateFeed } from "./StateFeed.js";

export interface BridgeWorkerOptions {
  readonly publisher: SessionPublisher;
  readonly instanceId: string;
  readonly factory: EndpointFactory;
  readonly store: ExposureStore;
  readonly stateFeed: StateFeed;
  readonly commandSink: SessionCommandSink;
  readonly commissioning: CommissioningController;
  readonly snapshotSource?: SessionSnapshotSource;
  readonly mediaTicketSource?: SessionMediaTicketSource;
  readonly endpointBuildTimeoutMs?: number;
  readonly onEndpointBuildStuck?: (logicalDeviceId: string) => void;
}

const DEFAULT_ENDPOINT_BUILD_TIMEOUT_MS = 60_000;

export class BridgeWorker {
  readonly #publisher: SessionPublisher;
  readonly #factory: EndpointFactory;
  readonly #store: ExposureStore;
  readonly #stateFeed: StateFeed;
  readonly #commandSink: SessionCommandSink;
  readonly #commissioning: CommissioningController;
  readonly #snapshotSource: SessionSnapshotSource | undefined;
  readonly #mediaTicketSource: SessionMediaTicketSource | undefined;
  readonly #endpointBuildTimeoutMs: number;
  readonly #onEndpointBuildStuck: (logicalDeviceId: string) => void;
  #accepting = true;
  #exposureChain: Promise<void> = Promise.resolve();

  constructor(opts: BridgeWorkerOptions) {
    this.#publisher = opts.publisher;
    this.#factory = opts.factory;
    this.#store = opts.store;
    this.#stateFeed = opts.stateFeed;
    this.#commandSink = opts.commandSink;
    this.#commissioning = opts.commissioning;
    this.#snapshotSource = opts.snapshotSource;
    this.#mediaTicketSource = opts.mediaTicketSource;
    this.#endpointBuildTimeoutMs = opts.endpointBuildTimeoutMs ?? DEFAULT_ENDPOINT_BUILD_TIMEOUT_MS;
    this.#onEndpointBuildStuck = opts.onEndpointBuildStuck ?? (() => undefined);
  }

  get commandSink(): SessionCommandSink {
    return this.#commandSink;
  }

  stopAccepting(): void {
    this.#accepting = false;
  }

  async handleInboundCommand(commandKind: string, payloadJson: string | undefined): Promise<void> {
    try {
      switch (commandKind) {
        case MatterBridgeCommandKinds.ExposeSnapshot: {
          const snapshot = this.#decode<MatterBridgeExposeSnapshot>(payloadJson);
          await this.#serialiseExposure(() => this.#onSnapshot(snapshot));
          return;
        }
        case MatterBridgeCommandKinds.ExposeAdd: {
          const device = this.#decode<MatterBridgeExposeDevice>(payloadJson);
          await this.#serialiseExposure(() => this.#onExposeAdd(device));
          return;
        }
        case MatterBridgeCommandKinds.ExposeRemove: {
          const remove = this.#decode<MatterBridgeExposeRemove>(payloadJson);
          await this.#serialiseExposure(() => this.#onExposeRemove(remove));
          return;
        }
        case MatterBridgeCommandKinds.State:
          await this.#onState(this.#decode<MatterBridgeStateMessage>(payloadJson));
          return;
        case MatterBridgeCommandKinds.CommissioningRequest:
          await this.#onCommissioningRequest(this.#decode<CommissioningRequestExt>(payloadJson));
          return;
        case MatterBridgeCommandKinds.SnapshotResponse:
          this.#snapshotSource?.handleResponse(this.#decode<MatterBridgeSnapshotResponse>(payloadJson));
          return;
        case MatterBridgeCommandKinds.MediaTicketResponse:
          this.#mediaTicketSource?.handleResponse(this.#decode<MatterBridgeMediaTicketResponse>(payloadJson));
          return;
        default:
          console.debug("[matter-bridge] bridge.unrouted_command", { commandKind });
          return;
      }
    } catch (error) {
      console.error("[matter-bridge] bridge.inbound_command_failed", { commandKind, error });
    }
  }

  publishHealth(message: AdapterHealthMessage): Promise<void> {
    return this.#publishDeferringFailure(SessionProtocol.createData(message, SessionDataKind.Health));
  }

  publishCommissioningState(state: MatterBridgeCommissioningState): Promise<void> {
    return this.#publishDeferringFailure(SessionProtocol.createData(state, MatterBridgeDataKinds.Commissioning));
  }

  publishFabricList(list: MatterBridgeFabricList): Promise<void> {
    return this.#publishDeferringFailure(SessionProtocol.createData(list, MatterBridgeDataKinds.FabricList));
  }

  publishFabricEvent(event: MatterBridgeFabricEvent): Promise<void> {
    return this.#publishDeferringFailure(SessionProtocol.createData(event, MatterBridgeDataKinds.FabricEvent));
  }

  async emitReconnectSnapshot(): Promise<void> {
    await this.publishFabricList(this.#commissioning.currentFabricList());
    await this.publishCommissioningState(this.#commissioning.currentCommissioningState());
  }

  async rebuildFromStore(): Promise<void> {
    for (const device of this.#store.devices) {
      try {
        await this.#rebuildEndpoint(device, false);
      } catch (error) {
        console.error("[matter-bridge] bridge.rebuild_endpoint_failed", {
          logicalDeviceId: device.logicalDeviceId,
          deviceType: device.deviceType,
          error: error instanceof Error ? error.message : String(error),
        });
      }
    }
  }

  async #onSnapshot(snapshot: MatterBridgeExposeSnapshot): Promise<void> {
    if (!this.#accepting) {
      return;
    }
    const result = await this.#store.applySnapshot(snapshot);
    await this.#removeStaleDevices(result.toRemove, new Set(snapshot.retainedDeviceIds ?? []));
    const rebuilt = await this.#rebuildAddedDevices(result.toAdd, snapshot.sequenceNumber);
    await this.#applySnapshotStates(snapshot, rebuilt);
    await this.emitReconnectSnapshot();
  }

  async #removeStaleDevices(toRemove: Iterable<string>, retained: ReadonlySet<string>): Promise<void> {
    for (const id of toRemove) {
      try {
        await this.#factory.unexposeDevice(id, retained.has(id));
      } catch (error) {
        console.error("[matter-bridge] bridge.unexpose_endpoint_failed", {
          logicalDeviceId: id,
          error: error instanceof Error ? error.message : String(error),
        });
      }
      this.#stateFeed.forget(id);
    }
  }

  async #rebuildAddedDevices(
    toAdd: Iterable<MatterBridgeExposeDevice>,
    sequenceNumber: MatterBridgeExposeSnapshot["sequenceNumber"],
  ): Promise<Set<string>> {
    const rebuilt = new Set<string>();
    for (const device of toAdd) {
      try {
        await this.#rebuildEndpoint(device);
        this.#stateFeed.noteRebuilt(device, sequenceNumber);
      } catch (error) {
        console.error("[matter-bridge] bridge.expose_endpoint_failed", {
          logicalDeviceId: device.logicalDeviceId,
          deviceType: device.deviceType,
          error: error instanceof Error ? error.message : String(error),
        });
        await this.#forgetUnbuilt(device.logicalDeviceId);
      }
      rebuilt.add(device.logicalDeviceId);
    }
    return rebuilt;
  }

  async #applySnapshotStates(snapshot: MatterBridgeExposeSnapshot, rebuilt: ReadonlySet<string>): Promise<void> {
    for (const device of snapshot.devices) {
      if (rebuilt.has(device.logicalDeviceId)) {
        continue;
      }
      try {
        await this.#stateFeed.applyFromSnapshot(device, snapshot.sequenceNumber);
      } catch (error) {
        console.warn("[matter-bridge] bridge.snapshot_state_apply_failed", {
          logicalDeviceId: device.logicalDeviceId,
          error: error instanceof Error ? error.message : String(error),
        });
      }
    }
  }

  async #onExposeAdd(device: MatterBridgeExposeDevice): Promise<void> {
    if (!this.#accepting) {
      return;
    }
    const { rebuilt } = await this.#store.applyAdd(device);
    if (rebuilt) {
      try {
        await this.#rebuildEndpoint(device);
      } catch (error) {
        await this.#forgetUnbuilt(device.logicalDeviceId);
        throw error;
      }
      this.#stateFeed.noteRebuilt(device);
    } else {
      await this.#stateFeed.applyFromSnapshot(device);
    }
  }

  async #onExposeRemove(remove: MatterBridgeExposeRemove): Promise<void> {
    if (!this.#accepting) {
      return;
    }
    const { removed } = await this.#store.applyRemove(remove.logicalDeviceId);
    if (removed) {
      await this.#factory.unexposeDevice(remove.logicalDeviceId);
      this.#stateFeed.forget(remove.logicalDeviceId);
    }
  }

  async #onState(message: MatterBridgeStateMessage): Promise<void> {
    if (!this.#accepting) {
      return;
    }
    await this.#stateFeed.apply(message);
  }

  async #onCommissioningRequest(request: CommissioningRequestExt): Promise<void> {
    if (!this.#accepting) {
      return;
    }
    switch (request.action) {
      case "open-window":
        await this.#commissioning.openPairingWindow(request.windowSeconds);
        break;
      case "remove-fabric":
        if (request.fabricIndex === undefined) {
          console.warn("[matter-bridge] bridge.remove_fabric_missing_index");
          return;
        }
        await this.#commissioning.removeFabric(request.fabricIndex);
        break;
      case "rotate":
        await this.#commissioning.rotateCodes();
        break;
      default:
        console.warn("[matter-bridge] bridge.unknown_commissioning_action", { action: request.action });
    }
  }

  async #rebuildEndpoint(device: MatterBridgeExposeDevice, closeFirst = true): Promise<void> {
    const build = (async () => {
      if (closeFirst) {
        await this.#factory.unexposeDevice(device.logicalDeviceId, true);
      }
      await this.#factory.exposeDevice(device);
    })();
    build.catch(() => undefined);
    let timer: ReturnType<typeof setTimeout> | undefined;
    let stuck = false;
    const deadline = new Promise<never>((_, reject) => {
      timer = setTimeout(() => {
        stuck = true;
        reject(new Error(`endpoint build did not finish within ${this.#endpointBuildTimeoutMs} ms`));
      }, this.#endpointBuildTimeoutMs);
    });
    try {
      await Promise.race([build, deadline]);
    } catch (error) {
      if (stuck) {
        console.error("[matter-bridge] bridge.endpoint_build_stuck", {
          logicalDeviceId: device.logicalDeviceId,
          timeoutMs: this.#endpointBuildTimeoutMs,
        });
        await this.#forgetUnbuilt(device.logicalDeviceId);
        this.#onEndpointBuildStuck(device.logicalDeviceId);
      }
      throw error;
    } finally {
      clearTimeout(timer);
    }
  }

  async #forgetUnbuilt(logicalDeviceId: string): Promise<void> {
    try {
      await this.#store.applyRemove(logicalDeviceId);
    } catch (error) {
      console.error("[matter-bridge] bridge.forget_unbuilt_failed", {
        logicalDeviceId,
        error: error instanceof Error ? error.message : String(error),
      });
    }
  }

  #serialiseExposure(work: () => Promise<void>): Promise<void> {
    const run = this.#exposureChain.then(work);
    this.#exposureChain = run.catch(() => undefined);
    return run;
  }

  #decode<T>(payloadJson: string | undefined): T {
    if (payloadJson === undefined || payloadJson.length === 0) {
      throw new Error("empty command payload");
    }
    return JSON.parse(payloadJson) as T;
  }

  #publishDeferringFailure(envelope: ReturnType<typeof SessionProtocol.createData>): Promise<void> {
    return new Promise<void>((resolve) => {
      this.#publish(envelope);
      resolve();
    });
  }

  #publish(envelope: ReturnType<typeof SessionProtocol.createData>): void {
    if (!this.#publisher.publishData(envelope)) {
      console.debug("[matter-bridge] bridge.outbound_data_dropped", { dataKind: envelope.dataKind });
    }
  }
}

interface CommissioningRequestExt extends MatterBridgeCommissioningRequest {
  readonly windowSeconds?: number;
  readonly correlationId?: string;
}
