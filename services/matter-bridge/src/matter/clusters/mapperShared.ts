import type { Endpoint } from "@matter/main";

import type {
  CanonicalCapabilityStateValue,
  CapabilityAvailability,
  CapabilityAvailabilityDescriptor,
} from "../../protocol/index.js";
import type { AppliedAttribute, StateProjection } from "../DeviceMapper.js";
import { rawWritePayload } from "./reeveRaw.js";

export type CanonicalStateFrame = Readonly<Record<string, CanonicalCapabilityStateValue | null>>;

export function hasCapability(descriptor: CapabilityAvailabilityDescriptor, key: string): boolean {
  return descriptor.capabilities.some((c) => c.key === key);
}

export function isControllable(descriptor: CapabilityAvailabilityDescriptor, key: string): boolean {
  return descriptor.capabilities.some((c) => c.key === key && c.controllable);
}

export function capabilityOf(
  descriptor: CapabilityAvailabilityDescriptor,
  key: string,
): CapabilityAvailability | undefined {
  return descriptor.capabilities.find((c) => c.key === key);
}

export function readToggle(state: CanonicalStateFrame, key: string): boolean | undefined {
  const v = state[key];
  if (v && v.kind === "Toggle" && typeof v.toggle === "boolean") {
    return v.toggle;
  }
  return undefined;
}

export function readNumber(state: CanonicalStateFrame, key: string): number | undefined {
  const v = state[key];
  if (v && v.kind === "Number" && typeof v.number === "number") {
    return v.number;
  }
  return undefined;
}

export function readText(state: CanonicalStateFrame, key: string): string | undefined {
  const v = state[key];
  if (v && (v.kind === "Enum" || v.kind === "OpenEnum" || v.kind === "Text") && typeof v.text === "string") {
    return v.text;
  }
  return undefined;
}

export function readTokens(state: CanonicalStateFrame, key: string): readonly string[] | undefined {
  const v = state[key];
  if (v && v.kind === "TokenSet" && Array.isArray(v.tokens)) {
    return v.tokens;
  }
  return undefined;
}

export function readColor(state: CanonicalStateFrame, key: string): CanonicalCapabilityStateValue["color"] | undefined {
  const v = state[key];
  if (v && v.kind === "Color" && v.color) {
    return v.color;
  }
  return undefined;
}

export class StateBuilder {
  readonly #set: Record<string, Record<string, unknown>> = {};
  readonly #applied: AppliedAttribute[] = [];
  readonly #raw: Array<{ key: string; value: string }> = [];

  cluster(clusterId: string, attributeName: string, value: unknown): this {
    const block = this.#set[clusterId] ?? (this.#set[clusterId] = {});
    block[attributeName] = value;
    this.#applied.push({ clusterId, attributeName, value });
    return this;
  }

  rawEntry(key: string, value: string): this {
    this.#raw.push({ key, value });
    return this;
  }

  get isEmpty(): boolean {
    return this.#applied.length === 0 && this.#raw.length === 0;
  }

  build(endpoint?: Endpoint): StateProjection {
    const set: Record<string, unknown> = { ...this.#set };
    if (this.#raw.length > 0) {
      let payload: { reeveRaw: { entries: Array<{ key: string; value: string }> } } | undefined;
      for (const { key, value } of this.#raw) {
        if (endpoint !== undefined) {
          payload = rawWritePayload(endpoint, key, value) as {
            reeveRaw: { entries: Array<{ key: string; value: string }> };
          };
          (endpoint as unknown as { state: { reeveRaw?: { entries?: unknown } } }).state.reeveRaw = {
            entries: payload.reeveRaw.entries,
          };
        } else {
          const entries = payload?.reeveRaw.entries ?? [];
          const next = entries.filter((e) => e.key !== key);
          next.push({ key, value });
          payload = { reeveRaw: { entries: next } };
        }
      }
      if (payload !== undefined) {
        (set as { reeveRaw?: unknown }).reeveRaw = payload.reeveRaw;
      }
    }
    return { set, applied: this.#applied };
  }
}

export function rawString(value: unknown): string {
  if (typeof value === "string") {
    return value;
  }
  if (typeof value === "number" || typeof value === "boolean") {
    return String(value);
  }
  return JSON.stringify(value);
}
