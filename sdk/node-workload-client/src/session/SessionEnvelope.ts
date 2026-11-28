import type { SessionDataKind } from './SessionDataKind.js';
import type { SessionFrameType } from './types.js';

/** The WS session frame envelope, camelCase, ported from the .NET record. `messageId` is the de-dup key
 * under at-least-once delivery; `dataKind` is present ONLY on DATA frames and stays off the wire otherwise. */
export interface SessionEnvelope {
  messageId: string;
  type: SessionFrameType;
  payload?: unknown;
  dataKind?: SessionDataKind;
}

/** Defined, non-throwing failure reasons for parsing/reading a session frame (mirrors .NET `SessionParseError`). */
export const SessionParseError = {
  None: 'none',
  MalformedJson: 'malformedJson',
  MissingMessageId: 'missingMessageId',
  UnknownFrameType: 'unknownFrameType',
  PayloadTypeMismatch: 'payloadTypeMismatch',
} as const;

export type SessionParseError = (typeof SessionParseError)[keyof typeof SessionParseError];

/** Result of parsing a raw wire string into a {@link SessionEnvelope}. Never throws. */
export type SessionParseResult =
  | { isSuccess: true; envelope: SessionEnvelope; error: typeof SessionParseError.None }
  | { isSuccess: false; envelope: undefined; error: Exclude<SessionParseError, typeof SessionParseError.None> };

/** Result of reading a typed payload out of a {@link SessionEnvelope}. Never throws. */
export type PayloadReadResult<T> =
  | { isSuccess: true; payload: T; error: typeof SessionParseError.None }
  | { isSuccess: false; payload: undefined; error: Exclude<SessionParseError, typeof SessionParseError.None> };
