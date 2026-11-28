export function stripUndefined<T>(value: T): T {
  if (value === null || typeof value !== "object") {
    return value;
  }

  if (Array.isArray(value)) {
    return value.map((item) => stripUndefined(item)) as unknown as T;
  }

  const out: Record<string, unknown> = {};
  for (const [key, member] of Object.entries(value as Record<string, unknown>)) {
    if (member === undefined) {
      continue;
    }
    out[key] = stripUndefined(member);
  }
  return out as T;
}

export function serializePayload<T>(payload: T): string {
  return JSON.stringify(stripUndefined(payload));
}

export function toWireObject<T>(payload: T): unknown {
  return JSON.parse(serializePayload(payload));
}

export function deserializePayload<T>(json: string): T {
  return JSON.parse(json) as T;
}
