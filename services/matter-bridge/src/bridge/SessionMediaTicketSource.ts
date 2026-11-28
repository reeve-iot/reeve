import { randomUUID } from "node:crypto";

import { SessionProtocol } from "@reeve-iot/workload-client";

import type { MatterBridgeMediaTicketRequest, MatterBridgeMediaTicketResponse } from "../protocol/index.js";
import { MatterBridgeDataKinds } from "../session/frames.js";
import type { SessionPublisher } from "../session/SessionBridgeClient.js";
import type { MediaTicket, MediaTicketSource } from "./MediaTicketSource.js";

export const DEFAULT_MEDIA_TICKET_TIMEOUT_MS = 5000;

export class MediaTicketTimeoutError extends Error {
  constructor(correlationId: string, timeoutMs: number) {
    super(`Media ticket ${correlationId} timed out after ${timeoutMs} ms.`);
    this.name = "MediaTicketTimeoutError";
  }
}

interface PendingTicket {
  readonly resolve: (ticket: MediaTicket) => void;
  readonly reject: (error: Error) => void;
  readonly timer: ReturnType<typeof setTimeout>;
}

export interface SessionMediaTicketSourceOptions {
  readonly publisher: SessionPublisher;
  readonly timeoutMs?: number;
  readonly newCorrelationId?: () => string;
}

export class SessionMediaTicketSource implements MediaTicketSource {
  readonly #publisher: SessionPublisher;
  readonly #timeoutMs: number;
  readonly #newCorrelationId: () => string;
  readonly #pending = new Map<string, PendingTicket>();

  constructor(opts: SessionMediaTicketSourceOptions) {
    this.#publisher = opts.publisher;
    this.#timeoutMs = opts.timeoutMs ?? DEFAULT_MEDIA_TICKET_TIMEOUT_MS;
    this.#newCorrelationId = opts.newCorrelationId ?? (() => randomUUID());
  }

  async request(logicalDeviceId: string, fabricIndex = 0): Promise<MediaTicket> {
    const correlationId = this.#newCorrelationId();
    const request: MatterBridgeMediaTicketRequest = { correlationId, logicalDeviceId, fabricIndex };

    const promise = new Promise<MediaTicket>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.#pending.delete(correlationId);
        reject(new MediaTicketTimeoutError(correlationId, this.#timeoutMs));
      }, this.#timeoutMs);
      timer.unref?.();
      this.#pending.set(correlationId, { resolve, reject, timer });
    });

    const envelope = SessionProtocol.createData(request, MatterBridgeDataKinds.MediaTicketRequest);
    if (!this.#publisher.publishData(envelope)) {
      this.#settleWithError(
        correlationId,
        new Error(`Media ticket ${correlationId} could not be requested (no live bridge session).`),
      );
    }

    return promise;
  }

  handleResponse(response: MatterBridgeMediaTicketResponse): void {
    const pending = this.#pending.get(response.correlationId);
    if (pending === undefined) {
      return;
    }
    clearTimeout(pending.timer);
    this.#pending.delete(response.correlationId);

    if (!response.success) {
      pending.reject(
        new Error(response.errorMessage ?? response.errorCode ?? "the backend refused the media ticket"),
      );
      return;
    }
    if (response.ticket === undefined || response.ticket.length === 0) {
      pending.reject(new Error("the backend granted media access but sent no ticket"));
      return;
    }
    if (response.streamPath === undefined || response.streamPath.length === 0) {
      pending.reject(new Error("the backend granted media access but named no stream path"));
      return;
    }

    pending.resolve({
      ticket: response.ticket,
      streamPath: response.streamPath,
      expiresAtUtc: response.expiresAtUtc,
    });
  }

  cancelAll(reason = "bridge shutting down"): void {
    for (const [correlationId, pending] of this.#pending) {
      clearTimeout(pending.timer);
      pending.reject(new Error(`Media ticket ${correlationId} cancelled: ${reason}.`));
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
