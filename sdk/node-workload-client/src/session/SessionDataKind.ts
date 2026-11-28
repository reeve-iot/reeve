/** The sub-discriminator for a DATA frame, so the gateway routes deterministically rather than by shape. OPEN by
 * design: `dataKind` is a free camelCase STRING, and downstream kinds never appear here. */
export const SessionDataKind = {
  State: 'state',
  Discovered: 'discovered',
  Health: 'health',
} as const;

/** A DATA-frame kind: one of the well-known generic kinds, OR any downstream/Matter string (open). */
export type SessionDataKind = string;

/** The set of WELL-KNOWN generic data-kind strings. NOT a closed allowlist for parsing — an unrecognized
 * downstream `dataKind` is retained verbatim, not rejected. */
export const SESSION_DATA_KINDS: ReadonlySet<string> = new Set(Object.values(SessionDataKind));
