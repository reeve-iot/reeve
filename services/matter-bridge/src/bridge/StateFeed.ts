import type { EndpointFactory } from "../matter/EndpointFactory.js";
import type { DeviceMapperRegistry } from "../matter/DeviceMapper.js";
import type {
  CapabilityAvailabilityDescriptor,
  MatterBridgeExposeDevice,
  MatterBridgeStateMessage,
} from "../protocol/index.js";

export type DescriptorResolver = (logicalDeviceId: string) => CapabilityAvailabilityDescriptor | undefined;

export interface StateFeedOptions {
  readonly factory: EndpointFactory;
  readonly registry: DeviceMapperRegistry;
  readonly resolveDescriptor: DescriptorResolver;
}

export interface StateApplyResult {
  readonly applied: boolean;
  readonly droppedReason?: "stale-sequence" | "superseded" | "not-exposed" | "no-mapper" | "apply-failed" | "stopped";
}

type PendingItem = { message: MatterBridgeStateMessage; projectState: boolean; resolve: (result: StateApplyResult) => void };

export class StateFeed {
  readonly #factory: EndpointFactory;
  readonly #registry: DeviceMapperRegistry;
  readonly #resolveDescriptor: DescriptorResolver;
  readonly #lastSequence = new Map<string, number>();
  readonly #pending = new Map<string, PendingItem>();
  readonly #queuedSequence = new Map<string, number>();
  readonly #inFlight = new Set<string>();
  #draining = false;
  #drainPromise: Promise<void> | undefined;
  #stopped = false;

  constructor(opts: StateFeedOptions) {
    this.#factory = opts.factory;
    this.#registry = opts.registry;
    this.#resolveDescriptor = opts.resolveDescriptor;
  }

  apply(message: MatterBridgeStateMessage): Promise<StateApplyResult> {
    return this.#enqueue(message, true);
  }

  #enqueue(message: MatterBridgeStateMessage, projectState: boolean): Promise<StateApplyResult> {
    if (this.#stopped) return Promise.resolve({ applied: false, droppedReason: "stopped" });
    const id = message.logicalDeviceId;
    const last = this.#lastSequence.get(id);
    const queued = this.#queuedSequence.get(id);
    if ((last !== undefined && message.sequenceNumber <= last) || (queued !== undefined && message.sequenceNumber <= queued)) {
      return Promise.resolve({ applied: false, droppedReason: "stale-sequence" });
    }

    return new Promise((resolve) => {
      const prior = this.#pending.get(id);
      if (prior !== undefined) {
        prior.resolve({ applied: false, droppedReason: "superseded" });
        const { availability, silent } = message.availability !== undefined ? message : prior.message;
        const { silent: _replaced, ...latest } = message;
        prior.message = {
          ...latest,
          canonicalState: projectState ? message.canonicalState : prior.message.canonicalState,
          ...(availability !== undefined ? { availability } : {}),
          ...(silent !== undefined ? { silent } : {}),
        };
        prior.projectState = projectState || prior.projectState;
        prior.resolve = resolve;
      } else {
        this.#pending.set(id, { message, projectState, resolve });
      }
      this.#queuedSequence.set(id, message.sequenceNumber);
      this.#startDrain();
    });
  }

  #startDrain(): void {
    if (!this.#draining) {
      this.#drainPromise = this.#drain();
      void this.#drainPromise.catch(() => {});
    }
  }

  async #drain(): Promise<void> {
    if (this.#draining) return;
    this.#draining = true;
    try {
      while (this.#pending.size > 0) {
        const [id, item] = this.#pending.entries().next().value as [string, PendingItem];
        this.#pending.delete(id);
        this.#inFlight.add(id);
        try {
          const last = this.#lastSequence.get(id);
          const stale = last !== undefined && item.message.sequenceNumber <= last;
          const result: StateApplyResult = stale
            ? { applied: false, droppedReason: "stale-sequence" }
            : await this.#applyOne(item.message, item.projectState);
          if (!stale) this.#lastSequence.set(id, Math.max(item.message.sequenceNumber, this.#lastSequence.get(id) ?? 0));
          item.resolve(result);
        } catch (error) {
          console.error("[matter-bridge] bridge.state_apply_failed", { logicalDeviceId: id, error });
          item.resolve({ applied: false, droppedReason: "apply-failed" });
        } finally {
          this.#inFlight.delete(id);
          if (this.#queuedSequence.get(id) === item.message.sequenceNumber) this.#queuedSequence.delete(id);
        }
      }
    } finally {
      this.#draining = false;
      if (this.#pending.size > 0) this.#startDrain();
    }
  }

  async #applyOne(message: MatterBridgeStateMessage, projectState: boolean): Promise<StateApplyResult> {
    const id = message.logicalDeviceId;

    const descriptor = this.#resolveDescriptor(id);
    if (descriptor === undefined) {
      return { applied: false, droppedReason: "not-exposed" };
    }

    const mapper = this.#registry.forType(descriptor.deviceType);
    if (mapper === undefined) {
      return { applied: false, droppedReason: "no-mapper" };
    }

    const members = projectState ? this.#factory.membersForDevice(id) : [];
    for (const { endpoint, member, translator } of members) {
      try {
        const projection = mapper.stateToAttributes(member, message.canonicalState, descriptor);
        await translator.applyProjection(endpoint, projection);
      } catch (error) {
        console.error("[matter-bridge] bridge.state_member_apply_failed", {
          logicalDeviceId: id,
          endpointId: endpoint.id,
          error: error instanceof Error ? error.message : String(error),
        });
      }
    }

    if (message.availability !== undefined) {
      await this.#factory.setReachable(id, message.availability, message.silent);
    }

    return { applied: true };
  }

  async applyFromSnapshot(device: MatterBridgeExposeDevice, sequenceNumber?: number): Promise<boolean> {
    const id = device.logicalDeviceId;
    if (sequenceNumber !== undefined) {
      const result = await this.#enqueue(
        {
          logicalDeviceId: id,
          canonicalState: device.canonicalState ?? {},
          timestamp: new Date().toISOString(),
          sequenceNumber,
          availability: device.availability,
          ...(device.silent !== undefined ? { silent: device.silent } : {}),
        } satisfies MatterBridgeStateMessage,
        device.canonicalState !== undefined,
      );
      return result.applied;
    }
    if (device.canonicalState === undefined || this.#lastSequence.has(id) || this.#queuedSequence.has(id) || this.#pending.has(id) || this.#inFlight.has(id)) {
      return false;
    }
    const descriptor = this.#resolveDescriptor(id);
    if (descriptor === undefined) {
      return false;
    }
    const mapper = this.#registry.forType(descriptor.deviceType);
    if (mapper === undefined) {
      return false;
    }
    let projected = false;
    for (const { endpoint, member, translator } of this.#factory.membersForDevice(id)) {
      try {
        const projection = mapper.stateToAttributes(member, device.canonicalState, descriptor);
        await translator.applyProjection(endpoint, projection);
        projected = true;
      } catch (error) {
        console.error("[matter-bridge] bridge.state_member_apply_failed", {
          logicalDeviceId: id,
          endpointId: endpoint.id,
          error: error instanceof Error ? error.message : String(error),
        });
      }
    }
    return projected;
  }

  noteRebuilt(device: MatterBridgeExposeDevice, sequenceNumber?: number): void {
    const id = device.logicalDeviceId;
    if (sequenceNumber !== undefined) this.#lastSequence.set(id, Math.max(sequenceNumber, this.#lastSequence.get(id) ?? sequenceNumber));
  }

  forget(logicalDeviceId: string): void {
    this.#lastSequence.delete(logicalDeviceId);
    this.#queuedSequence.delete(logicalDeviceId);
    const pending = this.#pending.get(logicalDeviceId);
    this.#pending.delete(logicalDeviceId);
    pending?.resolve({ applied: false, droppedReason: "stale-sequence" });
  }

  async stop(): Promise<void> {
    this.#stopped = true;
    for (const item of this.#pending.values()) item.resolve({ applied: false, droppedReason: "stopped" });
    this.#pending.clear();
    await this.#drainPromise;
  }
}
