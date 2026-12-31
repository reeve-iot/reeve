import type {
  CanonicalCapabilityStateValue,
  CanonicalDeviceCommandRequest,
  CanonicalUnmappedProperty,
  CapabilityAvailabilityDescriptor,
  DeviceType,
} from "./canonical.js";

export interface MatterBridgeExposeDevice {
  logicalDeviceId: string;
  friendlyName: string;
  deviceType: DeviceType;
  availability: string;
  availabilityDescriptor: CapabilityAvailabilityDescriptor;
  canonicalState?: Record<string, CanonicalCapabilityStateValue | null>;
  unmappedProperties?: readonly CanonicalUnmappedProperty[];
  roomName?: string;
  onOffKind?: OnOffKind;
  areaLabels?: Readonly<Record<string, string>>;
  silent?: boolean;
}

export type OnOffKind = "light" | "plug" | "switch";

export interface MatterBridgeExposeSnapshot {
  devices: readonly MatterBridgeExposeDevice[];
  retainedDeviceIds?: readonly string[];
  revision: number;
  sequenceNumber?: number;
}

export interface MatterBridgeExposeRemove {
  logicalDeviceId: string;
}

export interface MatterBridgeStateMessage {
  logicalDeviceId: string;
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>;
  timestamp: string;
  sequenceNumber: number;
  availability?: string;
  silent?: boolean;
}

export interface MatterBridgeCanonicalCommand {
  correlationId: string;
  logicalDeviceId: string;
  fabricIndex: number;
  request: CanonicalDeviceCommandRequest;
  answerWithinMs?: number;
}

export interface MatterBridgeSceneActivate {
  correlationId: string;
  sceneId: string;
  fabricIndex: number;
}

export interface MatterBridgeCommandResponse {
  correlationId: string;
  success: boolean;
  status?: string;
  errorCode?: string;
  errorMessage?: string;
  durationMs?: number;
}

export interface MatterBridgeSnapshotRequest {
  correlationId: string;
  logicalDeviceId: string;
  fabricIndex: number;
}

export interface MatterBridgeSnapshotResponse {
  correlationId: string;
  success: boolean;
  dataBase64?: string;
  errorCode?: string;
  errorMessage?: string;
}

export interface MatterBridgeMediaTicketRequest {
  correlationId: string;
  logicalDeviceId: string;
  fabricIndex: number;
}

export interface MatterBridgeMediaTicketResponse {
  correlationId: string;
  success: boolean;
  ticket?: string;
  streamPath?: string;
  expiresAtUtc?: string;
  errorCode?: string;
  errorMessage?: string;
}

export interface MatterBridgeCommissioningState {
  commissioned: boolean;
  windowOpen: boolean;
  vendorId: number;
  productId: number;
  windowKind?: string;
  qrCodePayload?: string;
  manualPairingCode?: string;
  windowExpiresAtUtc?: string;
}

export interface MatterBridgeFabricDescriptor {
  fabricIndex: number;
  rootVendorId: number;
  nodeId: string;
  label?: string;
}

export interface MatterBridgeFabricList {
  fabrics: readonly MatterBridgeFabricDescriptor[];
}

export interface MatterBridgeFabricEvent {
  change: string;
  fabric: MatterBridgeFabricDescriptor;
  timestampUtc: string;
}

export interface MatterBridgeCommissioningRequest {
  action: string;
  fabricIndex?: number;
}
