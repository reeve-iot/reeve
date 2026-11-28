export type AdapterStatus = "Online" | "Offline" | "Degraded" | "PermissionDenied";

export interface AdapterHealthMessage {
  adapterType: string;
  instanceId: string;
  status: AdapterStatus;
  version: string;
  capabilities: readonly string[];
  lastErrorMessage?: string;
  timestamp?: string;
  metadata?: Record<string, string>;
}

export const ADAPTER_PROTOCOL_VERSION = "1";
