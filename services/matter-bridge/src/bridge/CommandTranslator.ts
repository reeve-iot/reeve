import { randomUUID } from "node:crypto";

import type { Endpoint } from "@matter/main";

import type {
  DeviceCommandValue,
  DeviceType,
  MatterBridgeCanonicalCommand,
} from "../protocol/index.js";
import { ACCEPTED_STATUS_SET } from "../protocol/accepted.js";
import {
  type CommandSink,
  DEFAULT_COMMAND_TIMEOUT_MS,
} from "./CommandSink.js";
import { RepeatSuppressor } from "./repeatLog.js";

export interface CommandTranslatorOptions {
  readonly logicalDeviceId: string;
  readonly deviceType: DeviceType;
  readonly sink: CommandSink;
  readonly fabricIndex?: number;
  readonly timeoutMs?: number;
}

function echoKey(clusterId: string, attributeName: string): string {
  return `${clusterId}.${attributeName}`;
}

export interface AppliedAttribute {
  readonly clusterId: string;
  readonly attributeName: string;
  readonly value: unknown;
}

export interface StateApplyOutcome {
  readonly applied: readonly string[];
  readonly dropped: readonly { readonly cluster: string; readonly error: string }[];
}

export class CommandTranslator {
  readonly #opts: CommandTranslatorOptions;
  readonly #pendingEcho = new Map<string, unknown>();
  readonly #dropReports = new RepeatSuppressor();

  constructor(opts: CommandTranslatorOptions) {
    this.#opts = opts;
  }

  async applyState(
    endpoint: Endpoint,
    payload: Record<string, unknown>,
    applied: readonly AppliedAttribute[],
  ): Promise<void> {
    for (const a of applied) {
      this.#pendingEcho.set(echoKey(a.clusterId, a.attributeName), a.value);
    }
    try {
      await endpoint.set(payload);
    } catch (error) {
      for (const a of applied) {
        const key = echoKey(a.clusterId, a.attributeName);
        if (this.#pendingEcho.has(key) && this.#pendingEcho.get(key) === a.value) {
          this.#pendingEcho.delete(key);
        }
      }
      throw error;
    }
  }

  async applyProjection(
    endpoint: Endpoint,
    projection: { readonly set: Record<string, unknown>; readonly applied: readonly AppliedAttribute[] },
  ): Promise<StateApplyOutcome> {
    if (Object.keys(projection.set).length === 0) {
      return { applied: [], dropped: [] };
    }
    const set = this.#mergeRawEntries(endpoint, projection.set);
    const clusters = Object.keys(set);
    try {
      await this.applyState(endpoint, set, projection.applied);
      for (const cluster of clusters) {
        this.#dropReports.clearPrefix(`${cluster}|`);
      }
      this.#dropReports.clear("__empty__|error");
      return { applied: clusters, dropped: [] };
    } catch (error) {
      return await this.#applyPerCluster(endpoint, set, projection.applied, error);
    }
  }

  async #applyPerCluster(
    endpoint: Endpoint,
    set: Record<string, unknown>,
    applied: readonly AppliedAttribute[],
    atomicError: unknown,
  ): Promise<StateApplyOutcome> {
    const appliedClusters: string[] = [];
    const dropped: { cluster: string; error: string }[] = [];

    for (const cluster of Object.keys(set)) {
      const block = { [cluster]: set[cluster] };
      const tuples = applied.filter((a) => a.clusterId === cluster);
      try {
        await this.applyState(endpoint, block, tuples);
        appliedClusters.push(cluster);
        this.#dropReports.clearPrefix(`${cluster}|`);
      } catch (error) {
        this.#dropCluster(endpoint, cluster, error, dropped);
      }
    }

    if (appliedClusters.length === 0) {
      this.#reportEmptyApply(endpoint, atomicError, dropped);
    }

    return { applied: appliedClusters, dropped };
  }

  #dropCluster(
    endpoint: Endpoint,
    cluster: string,
    error: unknown,
    dropped: { cluster: string; error: string }[],
  ): void {
    const message = error instanceof Error ? error.message : String(error);
    dropped.push({ cluster, error: message });
    const errorKind = error instanceof Error ? error.constructor.name : typeof error;
    const occurrences = this.#dropReports.record(`${cluster}|${errorKind}`);
    if (occurrences !== undefined) {
      console.warn("[matter-bridge] bridge.state_cluster_dropped", {
        logicalDeviceId: this.#opts.logicalDeviceId,
        endpointId: endpoint.id,
        cluster,
        error: message,
        occurrences,
      });
    }
  }

  #reportEmptyApply(
    endpoint: Endpoint,
    atomicError: unknown,
    dropped: readonly { cluster: string; error: string }[],
  ): void {
    const message = atomicError instanceof Error ? atomicError.message : String(atomicError);
    if (this.#dropReports.record("__empty__|error") !== undefined) {
      console.error("[matter-bridge] bridge.state_apply_empty", {
        logicalDeviceId: this.#opts.logicalDeviceId,
        endpointId: endpoint.id,
        clusters: dropped.map((d) => d.cluster),
        error: message,
      });
    }
  }

  #mergeRawEntries(endpoint: Endpoint, set: Record<string, unknown>): Record<string, unknown> {
    const raw = set["reeveRaw"] as { entries?: ReadonlyArray<{ key: string; value: string }> } | undefined;
    const incoming = raw?.entries;
    if (incoming === undefined || incoming.length === 0) {
      return set;
    }
    const current =
      (endpoint.state as unknown as { reeveRaw?: { entries?: ReadonlyArray<{ key: string; value: string }> } })
        .reeveRaw?.entries ?? [];
    const byKey = new Map<string, string>();
    for (const e of current) {
      byKey.set(e.key, e.value);
    }
    for (const e of incoming) {
      byKey.set(e.key, e.value);
    }
    const merged = [...byKey].map(([key, value]) => ({ key, value }));
    return { ...set, reeveRaw: { entries: merged } };
  }

  isEcho(clusterId: string, attributeName: string, value: unknown): boolean {
    const key = echoKey(clusterId, attributeName);
    if (!this.#pendingEcho.has(key)) {
      return false;
    }
    const expected = this.#pendingEcho.get(key);
    if (Object.is(expected, value) || expected === value) {
      this.#pendingEcho.delete(key);
      return true;
    }
    return false;
  }

  #buildCommand(values: readonly DeviceCommandValue[]): MatterBridgeCanonicalCommand {
    return {
      correlationId: randomUUID(),
      logicalDeviceId: this.#opts.logicalDeviceId,
      fabricIndex: this.#opts.fabricIndex ?? 0,
      request: { deviceType: this.#opts.deviceType, values: [...values] },
    };
  }

  publishOptimistic(values: readonly DeviceCommandValue[]): void {
    if (values.length === 0) {
      return;
    }
    this.#opts.sink.publish(this.#buildCommand(values));
  }

  async publishAndAwait(values: readonly DeviceCommandValue[]): Promise<boolean> {
    if (values.length === 0) {
      return true;
    }
    const command = this.#buildCommand(values);
    const timeout = this.#opts.timeoutMs ?? DEFAULT_COMMAND_TIMEOUT_MS;
    const response = await this.#opts.sink.publishAndAwait(command, timeout);
    if (response.success) {
      return true;
    }
    if (response.status !== undefined && ACCEPTED_STATUS_SET.has(response.status)) {
      return true;
    }
    return false;
  }
}

export { CommandTimeoutError } from "./CommandSink.js";
