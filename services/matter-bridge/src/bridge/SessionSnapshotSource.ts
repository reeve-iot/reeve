import { randomUUID } from "node:crypto";

import { SessionProtocol } from "@reeve-iot/workload-client";

import type { MatterBridgeSnapshotRequest, MatterBridgeSnapshotResponse } from "../protocol/index.js";
import { MatterBridgeDataKinds } from "../session/frames.js";
import type { SessionPublisher } from "../session/SessionBridgeClient.js";
import type { CapturedSnapshot, SnapshotSource } from "./SnapshotSource.js";

export const DEFAULT_SNAPSHOT_TIMEOUT_MS = 8000;

export class SnapshotTimeoutError extends Error {
  constructor(correlationId: string, timeoutMs: number) {
    super(`Snapshot ${correlationId} timed out after ${timeoutMs} ms.`);
    this.name = "SnapshotTimeoutError";
  }
}

interface PendingSnapshot {
  readonly resolve: (frame: CapturedSnapshot) => void;
  readonly reject: (error: Error) => void;
  readonly timer: ReturnType<typeof setTimeout>;
}

export interface SessionSnapshotSourceOptions {
  readonly publisher: SessionPublisher;
  readonly timeoutMs?: number;
  readonly newCorrelationId?: () => string;
}

export class SessionSnapshotSource implements SnapshotSource {
  readonly #publisher: SessionPublisher;
  readonly #timeoutMs: number;
  readonly #newCorrelationId: () => string;
  readonly #pending = new Map<string, PendingSnapshot>();

  constructor(opts: SessionSnapshotSourceOptions) {
    this.#publisher = opts.publisher;
    this.#timeoutMs = opts.timeoutMs ?? DEFAULT_SNAPSHOT_TIMEOUT_MS;
    this.#newCorrelationId = opts.newCorrelationId ?? (() => randomUUID());
  }

  async capture(logicalDeviceId: string, fabricIndex = 0): Promise<CapturedSnapshot> {
    const correlationId = this.#newCorrelationId();
    const request: MatterBridgeSnapshotRequest = { correlationId, logicalDeviceId, fabricIndex };

    const promise = new Promise<CapturedSnapshot>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.#pending.delete(correlationId);
        reject(new SnapshotTimeoutError(correlationId, this.#timeoutMs));
      }, this.#timeoutMs);
      timer.unref?.();
      this.#pending.set(correlationId, { resolve, reject, timer });
    });

    const envelope = SessionProtocol.createData(request, MatterBridgeDataKinds.SnapshotRequest);
    if (!this.#publisher.publishData(envelope)) {
      this.#settleWithError(correlationId, new Error(`Snapshot ${correlationId} could not be sent (no live bridge session).`));
    }

    return promise;
  }

  handleResponse(response: MatterBridgeSnapshotResponse): void {
    const pending = this.#pending.get(response.correlationId);
    if (pending === undefined) {
      return;
    }
    clearTimeout(pending.timer);
    this.#pending.delete(response.correlationId);

    if (!response.success || response.dataBase64 === undefined) {
      pending.reject(
        new Error(response.errorMessage ?? response.errorCode ?? "the backend returned no frame"),
      );
      return;
    }

    const data = Buffer.from(response.dataBase64, "base64");
    const size = readJpegSize(data);
    if (size === undefined) {
      pending.reject(new Error("the frame is not a JPEG we can describe to a controller"));
      return;
    }
    pending.resolve({ data, width: size.width, height: size.height });
  }

  cancelAll(reason = "bridge shutting down"): void {
    for (const [correlationId, pending] of this.#pending) {
      clearTimeout(pending.timer);
      pending.reject(new Error(`Snapshot ${correlationId} cancelled: ${reason}.`));
    }
    this.#pending.clear();
  }

  get inFlight(): number {
    return this.#pending.size;
  }

  #settleWithError(correlationId: string, error: Error): void {
    const pending = this.#pending.get(correlationId);
    if (pending === undefined) {
      return;
    }
    clearTimeout(pending.timer);
    this.#pending.delete(correlationId);
    pending.reject(error);
  }
}

export function readJpegSize(data: Uint8Array): { width: number; height: number } | undefined {
  if (data.length < 4 || data[0] !== 0xff || data[1] !== 0xd8) {
    return undefined;
  }
  let i = 2;
  while (i + 3 < data.length) {
    if (data[i] !== 0xff) {
      i += 1;
      continue;
    }
    const marker = data[i + 1]!;
    if (marker === 0xff) {
      i += 1;
      continue;
    }
    if (marker === 0xd8 || marker === 0x01 || (marker >= 0xd0 && marker <= 0xd7)) {
      i += 2;
      continue;
    }
    const length = (data[i + 2]! << 8) | data[i + 3]!;
    const isStartOfFrame =
      marker >= 0xc0 && marker <= 0xcf && marker !== 0xc4 && marker !== 0xc8 && marker !== 0xcc;
    if (isStartOfFrame) {
      if (i + 9 >= data.length) {
        return undefined;
      }
      const height = (data[i + 5]! << 8) | data[i + 6]!;
      const width = (data[i + 7]! << 8) | data[i + 8]!;
      return { width, height };
    }
    i += 2 + length;
  }
  return undefined;
}
