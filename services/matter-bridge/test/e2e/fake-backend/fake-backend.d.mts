import type {
  MatterBridgeCommissioningState,
  MatterBridgeFabricDescriptor,
} from "../../../src/protocol/index.js";

export interface RecordedMediaTicket {
  correlationId?: string;
  logicalDeviceId?: string;
  fabricIndex?: number;
  ticket: string;
}

export interface RecordedMediaStream {
  path: string;
  queryString: string;
  bearerValid: boolean;
  ticketPresented: string | null;
  accept: string | null;
  logicalDeviceId: string | null;
  status: number;
  reason: string;
  bytesServed: number;
  fragmentsServed: number;
  closed: boolean;
}

export interface RecordedCommand {
  kind: string;
  correlationId?: string;
  logicalDeviceId?: string;
  fabricIndex?: number;
  sceneId?: string;
  change?: string;
  request?: { deviceType?: string; values?: ReadonlyArray<Record<string, unknown>> };
  fabric?: MatterBridgeFabricDescriptor;
}

export interface RecordedHello {
  instanceId?: string;
  appVersion?: string;
  specHash?: string;
}

export interface RecordedSnapshot {
  devices: unknown[];
  states: unknown[];
}

export interface FakeBackendOptions {
  instanceId: string;
  token: string;
  wsPort?: number;
  httpPort?: number;
  heartbeatSeconds?: number;
}

export interface FakeBackend {
  readonly wsUrl: string;
  readonly httpUrl: string;
  readonly wsPort: number;
  readonly httpPort: number;
  deviceIds(): string[];
  sessionCount(): number;
  rejectedConnections(): number;
  framesSent(): number;
  helloFrames(): RecordedHello[];
  snapshots(): RecordedSnapshot[];
  recorded(): RecordedCommand[];
  commissioning(): MatterBridgeCommissioningState | undefined;
  fabrics(): MatterBridgeFabricDescriptor[];
  mediaTicketRequests(): RecordedMediaTicket[];
  mediaStreamRequests(): RecordedMediaStream[];
  openStreamCount(): number;
  close(): Promise<void>;
}

export function startFakeBackend(options: FakeBackendOptions): Promise<FakeBackend>;
