export const MatterBridgeDataKinds = {
  Commissioning: "matterBridgeCommissioning",
  FabricList: "matterBridgeFabricList",
  FabricEvent: "matterBridgeFabricEvent",
  CanonicalCommand: "matterBridgeCanonicalCommand",
  SceneActivate: "matterBridgeSceneActivate",
  SnapshotRequest: "matterBridgeSnapshotRequest",
  MediaTicketRequest: "matterBridgeMediaTicketRequest",
} as const;

export const MatterBridgeCommandKinds = {
  ExposeSnapshot: "matterBridge.expose.snapshot",
  ExposeAdd: "matterBridge.expose.add",
  ExposeRemove: "matterBridge.expose.remove",
  State: "matterBridge.state",
  CommissioningRequest: "matterBridge.commissioning.request",
  CommandResponse: "matterBridge.command.response",
  SceneResponse: "matterBridge.scene.response",
  SnapshotResponse: "matterBridge.snapshot.response",
  MediaTicketResponse: "matterBridge.mediaTicket.response",
} as const;

export const MATTER_BRIDGE_COMMAND_KINDS: ReadonlySet<string> = new Set(
  Object.values(MatterBridgeCommandKinds),
);

export const MATTER_BRIDGE_DATA_KINDS: ReadonlySet<string> = new Set(
  Object.values(MatterBridgeDataKinds),
);

export function isResponseKind(commandKind: string): boolean {
  return (
    commandKind === MatterBridgeCommandKinds.CommandResponse ||
    commandKind === MatterBridgeCommandKinds.SceneResponse
  );
}

export function parseResponse(
  payloadJson: string | undefined,
): import("../protocol/index.js").MatterBridgeCommandResponse | undefined {
  if (payloadJson === undefined || payloadJson.length === 0) {
    return undefined;
  }
  try {
    const value = JSON.parse(payloadJson) as unknown;
    if (value === null || typeof value !== "object" || typeof (value as { correlationId?: unknown }).correlationId !== "string") {
      return undefined;
    }
    return value as import("../protocol/index.js").MatterBridgeCommandResponse;
  } catch {
    return undefined;
  }
}
