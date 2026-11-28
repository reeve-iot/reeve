export {
  WorkloadSessionClient,
  PROTOCOL_VERSION,
  type WorkloadSessionClientOptions,
} from './session/WorkloadSessionClient.js';

export type { WorkloadSessionOwner, WorkloadSessionObserver } from './session/owner.js';

export {
  type WorkloadClientTransport,
  type WorkloadClientTransportFactory,
  WsWorkloadClientTransport,
  WsWorkloadClientTransportFactory,
} from './session/transport.js';

export { ReconnectBackoff, type ReconnectBackoffOptions } from './session/backoff.js';
export { MessageDeduplicator } from './session/MessageDeduplicator.js';

export {
  WorkloadRestClient,
  WorkloadRestEnvVars,
  WorkloadRestError,
  WorkloadNotConsentedError,
  WorkloadUnauthorizedError,
  type WorkloadSelfConfig,
  type WorkloadRestClientOptions,
  type FetchLike,
  type FetchLikeResponse,
} from './session/rest.js';

export { SessionProtocol, MAX_FRAME_BYTES, SnapshotEntryTooLargeError } from './session/SessionProtocol.js';
export {
  type SessionEnvelope,
  type SessionParseResult,
  type PayloadReadResult,
  SessionParseError,
} from './session/SessionEnvelope.js';
export { SessionDataKind, SESSION_DATA_KINDS } from './session/SessionDataKind.js';

export {
  SessionFrameType,
  SESSION_FRAME_TYPES,
  type ProtocolRange,
  type HelloFrame,
  type HelloAckFrame,
  type ReauthFrame,
  type AckFrame,
  type CloseFrame,
  type ErrorFrame,
  type AdapterStatus,
  type AdapterHealthMessage,
  type DiscoveredDeviceMessage,
  type DeviceStateMessage,
  type AdapterCommand,
  type AdapterCommandResponse,
  type SnapshotPayload,
} from './session/types.js';

export { applyTrustedCaCertificates, CaCertificateError } from './tls/trustedCaCertificates.js';
