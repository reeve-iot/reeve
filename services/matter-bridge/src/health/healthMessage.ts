import type { AdapterHealthMessage, AdapterStatus } from "../protocol/index.js";
import { ADAPTER_PROTOCOL_VERSION } from "../protocol/index.js";

export const MATTER_BRIDGE_ADAPTER_TYPE = "matter-bridge";

export const MATTER_BRIDGE_CAPABILITIES = ["matter-bridge", "commissioning", "fabric-management"] as const;

export function buildHealthMessage(
  instanceId: string,
  status: AdapterStatus,
  options: { lastErrorMessage?: string; timestamp?: Date } = {},
): AdapterHealthMessage {
  return {
    adapterType: MATTER_BRIDGE_ADAPTER_TYPE,
    instanceId,
    status,
    version: ADAPTER_PROTOCOL_VERSION,
    capabilities: [...MATTER_BRIDGE_CAPABILITIES],
    ...(options.lastErrorMessage !== undefined ? { lastErrorMessage: options.lastErrorMessage } : {}),
    timestamp: (options.timestamp ?? new Date()).toISOString(),
  };
}

export function onlineHealth(instanceId: string): AdapterHealthMessage {
  return buildHealthMessage(instanceId, "Online");
}

export function offlineHealth(instanceId: string): AdapterHealthMessage {
  return buildHealthMessage(instanceId, "Offline");
}
