import type { ServerNode } from "@matter/main";
import { WebRtcTransportRequestorClient } from "@matter/main/behaviors/web-rtc-transport-requestor";
import { ClientInteraction, FabricManager, Invoke, PeerAddress, PeerSet } from "@matter/protocol";
import { EndpointNumber, FabricIndex, NodeId, Status, StatusResponseError } from "@matter/types";
import { setTimeout as sleep } from "node:timers/promises";

import type { WebRtcIceCandidate, WebRtcSignalEgress } from "../bridge/WebRtcMediaPort.js";

export interface RequestorTarget {
  readonly webRtcSessionId: number;
  readonly fabricIndex: number;
  readonly peerNodeId: bigint;
  readonly peerEndpointId: number;
}

export interface RequestorSignaller {
  forSession(target: RequestorTarget, ended?: AbortSignal): WebRtcSignalEgress;
}

export interface MatterRequestorSignallerOptions {
  readonly node: ServerNode;
  readonly notFoundBackoffMs?: readonly number[];
}

const DEFAULT_NOT_FOUND_BACKOFF_MS: readonly number[] = [50, 100, 200, 400];

export class MatterRequestorSignaller implements RequestorSignaller {
  readonly #node: ServerNode;
  readonly #backoffMs: readonly number[];

  constructor(opts: MatterRequestorSignallerOptions) {
    this.#node = opts.node;
    this.#backoffMs = opts.notFoundBackoffMs ?? DEFAULT_NOT_FOUND_BACKOFF_MS;
  }

  forSession(target: RequestorTarget, ended?: AbortSignal): WebRtcSignalEgress {
    const { webRtcSessionId } = target;
    let introduced = false;
    const introduce = async (command: string, fields: object): Promise<void> => {
      await this.#invoke(target, command, fields, !introduced, ended);
      introduced = true;
    };
    return {
      offer: (sdp: string) => introduce("offer", { webRtcSessionId, sdp }),
      answer: (sdp: string) => introduce("answer", { webRtcSessionId, sdp }),
      iceCandidates: (candidates: readonly WebRtcIceCandidate[]) =>
        this.#invoke(target, "iceCandidates", { webRtcSessionId, iceCandidates: [...candidates] }),
      end: (reason: number) => this.#invoke(target, "end", { webRtcSessionId, reason }),
    };
  }

  async #invoke(
    target: RequestorTarget,
    command: string,
    fields: object,
    firstPush = false,
    ended?: AbortSignal,
  ): Promise<void> {
    for (let attempt = 0; ; attempt += 1) {
      if (firstPush && ended?.aborted) return;
      try {
        await this.#invokeOnce(target, command, fields);
        return;
      } catch (error) {
        if (await this.#awaitRetryOrThrow(target, command, error, attempt, firstPush, ended)) continue;
        return;
      }
    }
  }

  async #awaitRetryOrThrow(
    target: RequestorTarget,
    command: string,
    error: unknown,
    attempt: number,
    firstPush: boolean,
    ended: AbortSignal | undefined,
  ): Promise<boolean> {
    if (firstPush && ended?.aborted) return false;
    const unknownSession = StatusResponseError.is(error, Status.NotFound);
    if (firstPush && unknownSession && attempt < this.#backoffMs.length) {
      try {
        await sleep(this.#backoffMs[attempt]!, undefined, ended === undefined ? undefined : { signal: ended });
      } catch {
        return false;
      }
      return true;
    }
    console.warn("[matter-bridge] bridge.webrtc_requestor_invoke_failed", {
      command,
      webRtcSessionId: target.webRtcSessionId,
      fabricIndex: target.fabricIndex,
      peerEndpointId: target.peerEndpointId,
      attempts: attempt + 1,
      error: error instanceof Error ? error.message : String(error),
    });
    if (firstPush && unknownSession) throw error;
    return false;
  }

  async #invokeOnce(target: RequestorTarget, command: string, fields: object): Promise<void> {
    let interaction: ClientInteraction | undefined;
    try {
      const env = this.#node.env;
      const address = PeerAddress({ fabricIndex: FabricIndex(target.fabricIndex), nodeId: NodeId(target.peerNodeId) });
      if (!env.get(FabricManager).has(address)) {
        throw new Error(`Fabric ${target.fabricIndex} no longer exists`);
      }
      const peer = env.get(PeerSet).for(address);
      interaction = new ClientInteraction({ environment: env, exchangeProvider: peer.exchangeProvider });

      const request = Invoke({
        commands: [
          Invoke.ConcreteCommandRequest<any>({
            endpoint: EndpointNumber(target.peerEndpointId),
            cluster: WebRtcTransportRequestorClient.cluster,
            command,
            fields,
          }),
        ],
      });

      for await (const chunk of interaction.invoke({ ...request, network: "unlimited" })) {
        for (const entry of chunk) {
          if (entry.kind === "cmd-status" && entry.status !== Status.Success) {
            throw StatusResponseError.create(entry.status, undefined, entry.clusterStatus);
          }
          if (entry.kind === "cmd-status" || entry.kind === "cmd-response") {
            return;
          }
        }
      }
    } finally {
      await interaction?.close().catch(() => {});
    }
  }
}
