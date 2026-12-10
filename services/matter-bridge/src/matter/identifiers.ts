export const MATTER_UNIQUE_ID_MAX_LEN = 32;

export const MATTER_SERIAL_NUMBER_MAX_LEN = 32;

const MEMBER_DIGEST_LEN = 16;

export function stripDashes(guid: string): string {
  return guid.replaceAll("-", "").toLowerCase();
}

export type MemberKind = "single" | "channel" | "button";

export interface MemberRef {
  readonly reeveDeviceId: string;
  readonly kind: MemberKind;
  readonly index?: number;
}

export function singleRef(reeveDeviceId: string): MemberRef {
  return { reeveDeviceId, kind: "single" };
}

export function channelRef(reeveDeviceId: string, index: number): MemberRef {
  return { reeveDeviceId, kind: "channel", index };
}

export function buttonRef(reeveDeviceId: string, index: number): MemberRef {
  return { reeveDeviceId, kind: "button", index };
}

function bareSuffix(ref: MemberRef): string {
  if (ref.kind === "channel") {
    return `ch${ref.index ?? 0}`;
  }
  if (ref.kind === "button") {
    return `b${ref.index ?? 0}`;
  }
  return "";
}

function memberSuffix(ref: MemberRef, sep: "" | "-" | ":"): string {
  const bare = bareSuffix(ref);
  return bare === "" ? "" : `${sep}${bare}`;
}

export function fnv1a64Hex(input: string): string {
  const FNV_OFFSET = 0xcbf29ce484222325n;
  const FNV_PRIME = 0x100000001b3n;
  const MASK = 0xffffffffffffffffn;
  let hash = FNV_OFFSET;
  for (let i = 0; i < input.length; i++) {
    hash ^= BigInt(input.charCodeAt(i) & 0xff);
    hash = (hash * FNV_PRIME) & MASK;
  }
  return hash.toString(16).padStart(MEMBER_DIGEST_LEN, "0");
}

export function memberKey(ref: MemberRef): string {
  return `${stripDashes(ref.reeveDeviceId)}${memberSuffix(ref, ":")}`;
}

export function endpointIdFor(ref: MemberRef): string {
  return `dev-${stripDashes(ref.reeveDeviceId)}${memberSuffix(ref, "-")}`;
}

function memberBody(ref: MemberRef, maxLen: number): string {
  const stripped = stripDashes(ref.reeveDeviceId);
  const suffix = bareSuffix(ref);
  const readable = `${stripped}${suffix}`;
  if (readable.length <= maxLen) {
    return readable;
  }
  const digest = fnv1a64Hex(memberKey(ref));
  const headBudget = maxLen - digest.length - suffix.length;
  if (headBudget < 0) {
    return `${digest}${suffix}`.slice(0, maxLen);
  }
  const head = stripped.slice(0, headBudget);
  return `${head}${digest}${suffix}`;
}

export function uniqueIdFor(ref: MemberRef): string {
  if (ref.kind === "single") {
    const id = stripDashes(ref.reeveDeviceId);
    if (id.length > MATTER_UNIQUE_ID_MAX_LEN) {
      throw new Error(
        `Matter uniqueId '${id}' exceeds ${MATTER_UNIQUE_ID_MAX_LEN} chars (reeveDeviceId='${ref.reeveDeviceId}'). ` +
          `A standard 128-bit GUID is 32 hex chars; a longer device id cannot be a de-dup key without ` +
          `truncation, which would collide distinct devices in an ecosystem — refusing.`,
      );
    }
    return id;
  }
  return memberBody(ref, MATTER_UNIQUE_ID_MAX_LEN);
}

export function serialNumberFor(ref: MemberRef): string {
  const stripped = stripDashes(ref.reeveDeviceId);
  if (ref.kind === "single") {
    const withPrefix = `reeve-${stripped}`;
    if (withPrefix.length <= MATTER_SERIAL_NUMBER_MAX_LEN) {
      return withPrefix;
    }
    const rForm = `r${stripped}`.slice(0, MATTER_SERIAL_NUMBER_MAX_LEN);
    if (rForm !== uniqueIdFor(ref)) {
      return rForm;
    }
    return `r${fnv1a64Hex(memberKey(ref))}`.slice(0, MATTER_SERIAL_NUMBER_MAX_LEN);
  }
  const body = memberBody(ref, MATTER_SERIAL_NUMBER_MAX_LEN - 1);
  return `r${body}`;
}

export function parseEndpointId(endpointId: string): MemberRef | undefined {
  const m = /^dev-([0-9a-f]+?)(?:-ch(\d+)|-b(\d+))?$/.exec(endpointId);
  if (!m) {
    return undefined;
  }
  const guid = m[1]!;
  if (m[2] !== undefined) {
    return { reeveDeviceId: guid, kind: "channel", index: Number.parseInt(m[2], 10) };
  }
  if (m[3] !== undefined) {
    return { reeveDeviceId: guid, kind: "button", index: Number.parseInt(m[3], 10) };
  }
  return { reeveDeviceId: guid, kind: "single" };
}
