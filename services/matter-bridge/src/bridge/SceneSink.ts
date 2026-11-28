import type { MatterBridgeCommandResponse, MatterBridgeSceneActivate } from "../protocol/index.js";

export interface SceneSink {
  activate(sceneId: string, fabricIndex: number): void;
}

export function buildSceneActivate(
  correlationId: string,
  sceneId: string,
  fabricIndex: number,
): MatterBridgeSceneActivate {
  return { correlationId, sceneId, fabricIndex };
}

export type { MatterBridgeCommandResponse };
