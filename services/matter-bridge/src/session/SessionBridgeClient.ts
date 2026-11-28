import {
  SessionProtocol,
  WorkloadSessionClient,
  WsWorkloadClientTransport,
  type AdapterCommand,
  type AdapterCommandResponse,
  type SessionEnvelope,
  type SnapshotPayload,
  type WorkloadClientTransport,
  type WorkloadClientTransportFactory,
  type WorkloadSessionClientOptions,
  type WorkloadSessionObserver,
  type WorkloadSessionOwner,
} from "@reeve-iot/workload-client";
import { isResponseKind, parseResponse } from "./frames.js";

export interface SessionPublisher {
  publishData(envelope: SessionEnvelope): boolean;
}

export type InboundCommandHandler = (
  commandKind: string,
  payloadJson: string | undefined,
) => void | Promise<void>;

export interface SessionBridgeObserver {
  onReconnected?(): void | Promise<void>;
}

export interface SessionBridgeClientOptions {
  readonly gatewayUrl: string;
  readonly token: string;
  readonly instanceId: string;
  readonly appVersion: string;
  readonly specHash: string;
  readonly onInboundCommand: InboundCommandHandler;
  readonly onCommandResponse: (response: AdapterCommandResponse) => void;
  readonly observer?: SessionBridgeObserver;
  readonly buildClient?: (options: WorkloadSessionClientOptions) => WorkloadSessionClient;
  readonly buildInnerTransport?: (gatewayUrl: string, token: string) => WorkloadClientTransport;
}

export class SessionBridgeClient implements SessionPublisher {
  readonly #client: WorkloadSessionClient;
  readonly #onInboundCommand: InboundCommandHandler;
  readonly #onCommandResponse: (response: AdapterCommandResponse) => void;

  #transport: WorkloadClientTransport | undefined;
  readonly #neverAbort = new AbortController().signal;
  #sendChain: Promise<void> = Promise.resolve();

  readonly #buildInnerTransport: (gatewayUrl: string, token: string) => WorkloadClientTransport;

  constructor(options: SessionBridgeClientOptions) {
    this.#onInboundCommand = options.onInboundCommand;
    this.#onCommandResponse = options.onCommandResponse;
    this.#buildInnerTransport =
      options.buildInnerTransport ?? ((url, token) => new WsWorkloadClientTransport(url, token));

    const owner: WorkloadSessionOwner = {
      buildSnapshot: (): SnapshotPayload => ({ devices: [], states: [] }),
      handleCommand: (command: AdapterCommand): AdapterCommandResponse =>
        this.#handleInbound(command),
    };

    const observer: WorkloadSessionObserver = {
      onSnapshotSent: () => {
        void Promise.resolve(options.observer?.onReconnected?.()).catch(() => {});
      },
    };

    const transportFactory = this.#captureTransportFactory(options.gatewayUrl, options.token);

    const clientOptions: WorkloadSessionClientOptions = {
      gatewayUrl: options.gatewayUrl,
      token: options.token,
      instanceId: options.instanceId,
      appVersion: options.appVersion,
      specHash: options.specHash,
      owner,
      observer,
      transportFactory,
    };

    this.#client = (options.buildClient ?? ((o) => new WorkloadSessionClient(o)))(clientOptions);
  }

  start(): void {
    this.#client.start();
  }

  async stop(): Promise<void> {
    await this.#client.stop();
    this.#transport = undefined;
  }

  publishData(envelope: SessionEnvelope): boolean {
    const transport = this.#transport;
    if (transport === undefined) {
      return false;
    }
    const bytes = SessionProtocol.serializeToUtf8Bytes(envelope);
    const attempt = transport;
    this.#sendChain = this.#sendChain.then(
      () => attempt.send(bytes, this.#neverAbort).catch(() => undefined),
      () => attempt.send(bytes, this.#neverAbort).catch(() => undefined),
    );
    return true;
  }

  #handleInbound(command: AdapterCommand): AdapterCommandResponse {
    const trivialOk: AdapterCommandResponse = { correlationId: command.correlationId, success: true };
    try {
      if (isResponseKind(command.commandKind)) {
        const response = parseResponse(command.payloadJson);
        if (response !== undefined) {
          this.#onCommandResponse(response);
        }
        return trivialOk;
      }
      void Promise.resolve(this.#onInboundCommand(command.commandKind, command.payloadJson)).catch(
        (error: unknown) =>
          console.error("[matter-bridge] session.inbound_command_route_failed", {
            commandKind: command.commandKind,
            error,
          }),
      );
      return trivialOk;
    } catch (error) {
      console.error("[matter-bridge] session.inbound_command_failed", {
        commandKind: command.commandKind,
        error,
      });
      return trivialOk;
    }
  }

  #captureTransportFactory(gatewayUrl: string, token: string): WorkloadClientTransportFactory {
    const self = this;
    return {
      create(): WorkloadClientTransport {
        const inner = self.#buildInnerTransport(gatewayUrl, token);
        return self.#wrapTransport(inner);
      },
    };
  }

  #wrapTransport(inner: WorkloadClientTransport): WorkloadClientTransport {
    const self = this;
    return {
      async connect(signal: AbortSignal): Promise<void> {
        await inner.connect(signal);
        self.#transport = this;
      },
      send(utf8Frame: Uint8Array, signal: AbortSignal): Promise<void> {
        return inner.send(utf8Frame, signal);
      },
      receive(signal: AbortSignal): Promise<Uint8Array | null> {
        return inner.receive(signal);
      },
      close(code: number, reason: string): Promise<void> {
        return inner.close(code, reason);
      },
      async dispose(): Promise<void> {
        if (self.#transport === this) {
          self.#transport = undefined;
        }
        await inner.dispose();
      },
    };
  }
}
