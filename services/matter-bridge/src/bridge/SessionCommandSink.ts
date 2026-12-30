import type {
  MatterBridgeCanonicalCommand,
  MatterBridgeCommandResponse,
} from "../protocol/index.js";
import { SessionProtocol } from "@reeve-iot/workload-client";
import { MatterBridgeDataKinds } from "../session/frames.js";
import type { SessionPublisher } from "../session/SessionBridgeClient.js";
import { type CommandSink, CommandTimeoutError, DEFAULT_COMMAND_TIMEOUT_MS } from "./CommandSink.js";

interface PendingCommand {
  readonly resolve: (response: MatterBridgeCommandResponse) => void;
  readonly reject: (error: Error) => void;
  readonly timer: ReturnType<typeof setTimeout>;
}

export interface SessionCommandSinkOptions {
  readonly publisher: SessionPublisher;
}

export class SessionCommandSink implements CommandSink {
  readonly #publisher: SessionPublisher;
  readonly #pending = new Map<string, PendingCommand>();

  constructor(opts: SessionCommandSinkOptions) {
    this.#publisher = opts.publisher;
  }

  publish(command: MatterBridgeCanonicalCommand): void {
    if (!this.#send(command)) {
      console.error("[matter-bridge] bridge.canonical_command_publish_dropped", {
        correlationId: command.correlationId,
      });
    }
  }

  publishAndAwait(
    command: MatterBridgeCanonicalCommand,
    timeoutMs: number = DEFAULT_COMMAND_TIMEOUT_MS,
  ): Promise<MatterBridgeCommandResponse> {
    const correlationId = command.correlationId;
    if (this.#pending.has(correlationId)) {
      return Promise.reject(
        new Error(`A command with correlationId ${correlationId} is already awaiting a response.`),
      );
    }

    const promise = new Promise<MatterBridgeCommandResponse>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.#pending.delete(correlationId);
        reject(new CommandTimeoutError(correlationId, timeoutMs));
      }, timeoutMs);
      timer.unref?.();
      this.#pending.set(correlationId, { resolve, reject, timer });
    });

    if (!this.#send({ ...command, answerWithinMs: timeoutMs })) {
      const pending = this.#pending.get(correlationId);
      if (pending !== undefined) {
        clearTimeout(pending.timer);
        this.#pending.delete(correlationId);
        pending.reject(
          new Error(`Canonical command ${correlationId} could not be sent (no live bridge session).`),
        );
      }
    }

    return promise;
  }

  handleResponse(response: MatterBridgeCommandResponse): void {
    const pending = this.#pending.get(response.correlationId);
    if (pending === undefined) {
      return;
    }
    clearTimeout(pending.timer);
    this.#pending.delete(response.correlationId);
    pending.resolve(response);
  }

  cancelAll(reason = "bridge shutting down"): void {
    for (const [correlationId, pending] of this.#pending) {
      clearTimeout(pending.timer);
      pending.reject(new Error(`Canonical command ${correlationId} cancelled: ${reason}.`));
    }
    this.#pending.clear();
  }

  get inFlight(): number {
    return this.#pending.size;
  }

  #send(command: MatterBridgeCanonicalCommand): boolean {
    const envelope = SessionProtocol.createData(command, MatterBridgeDataKinds.CanonicalCommand);
    return this.#publisher.publishData(envelope);
  }
}
