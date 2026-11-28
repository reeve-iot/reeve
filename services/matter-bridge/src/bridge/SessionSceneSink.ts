import { randomUUID } from "node:crypto";

import { SessionProtocol } from "@reeve-iot/workload-client";
import { MatterBridgeDataKinds } from "../session/frames.js";
import type { SessionPublisher } from "../session/SessionBridgeClient.js";
import { buildSceneActivate, type SceneSink } from "./SceneSink.js";

export interface SessionSceneSinkOptions {
  readonly publisher: SessionPublisher;
}

export class SessionSceneSink implements SceneSink {
  readonly #publisher: SessionPublisher;

  constructor(opts: SessionSceneSinkOptions) {
    this.#publisher = opts.publisher;
  }

  activate(sceneId: string, fabricIndex: number): void {
    const correlationId = randomUUID();
    const activate = buildSceneActivate(correlationId, sceneId, fabricIndex);
    const envelope = SessionProtocol.createData(activate, MatterBridgeDataKinds.SceneActivate);
    if (!this.#publisher.publishData(envelope)) {
      console.error("[matter-bridge] bridge.scene_activate_publish_dropped", { sceneId, correlationId });
    }
  }
}
