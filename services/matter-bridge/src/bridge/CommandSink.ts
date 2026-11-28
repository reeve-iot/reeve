import type {
  MatterBridgeCanonicalCommand,
  MatterBridgeCommandResponse,
} from "../protocol/index.js";

export const DEFAULT_COMMAND_TIMEOUT_MS = 3000;

export interface CommandSink {
  publish(command: MatterBridgeCanonicalCommand): void;

  publishAndAwait(
    command: MatterBridgeCanonicalCommand,
    timeoutMs?: number,
  ): Promise<MatterBridgeCommandResponse>;
}

export class CommandTimeoutError extends Error {
  constructor(
    readonly correlationId: string,
    readonly timeoutMs: number,
  ) {
    super(
      `No backend response for canonical command ${correlationId} within ${timeoutMs}ms (await-accept timeout).`,
    );
    this.name = "CommandTimeoutError";
  }
}
