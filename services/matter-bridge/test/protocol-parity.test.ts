import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

import { toWireObject } from "../src/protocol/serialization.js";
import type {
  CanonicalCapabilityStateValue,
  CanonicalDeviceCommandRequest,
  CanonicalUnmappedProperty,
  CapabilityAvailability,
  CapabilityAvailabilityDescriptor,
  ColorValue,
  DeviceCommandValue,
} from "../src/protocol/canonical.js";
import type {
  MatterBridgeCanonicalCommand,
  MatterBridgeCommandResponse,
  MatterBridgeCommissioningRequest,
  MatterBridgeCommissioningState,
  MatterBridgeExposeDevice,
  MatterBridgeExposeRemove,
  MatterBridgeExposeSnapshot,
  MatterBridgeFabricDescriptor,
  MatterBridgeFabricEvent,
  MatterBridgeFabricList,
  MatterBridgeSceneActivate,
  MatterBridgeMediaTicketRequest,
  MatterBridgeMediaTicketResponse,
  MatterBridgeSnapshotRequest,
  MatterBridgeSnapshotResponse,
  MatterBridgeStateMessage,
  OnOffKind,
} from "../src/protocol/index.js";

type JsonValue =
  | string
  | number
  | boolean
  | null
  | JsonValue[]
  | { [key: string]: JsonValue };

type JsonObject = { [key: string]: JsonValue };

const here = dirname(fileURLToPath(import.meta.url));

const GOLDEN_PATH = resolve(
  here,
  "../../adapter-protocol/Reeve.MatterBridge.Protocol/fixtures/matter-bridge-protocol.golden.json",
);

const golden = JSON.parse(readFileSync(GOLDEN_PATH, "utf8")) as Record<string, JsonValue>;

function entry(key: string): JsonObject {
  if (!(key in golden)) {
    throw new Error(
      `Golden fixture '${GOLDEN_PATH}' has no entry for '${key}'. ` +
        "Every record under test must have a representative instance in the fixture.",
    );
  }
  return asObject(golden[key]!);
}

function deepEquals(a: JsonValue, b: JsonValue): boolean {
  if (a === null || b === null) {
    return a === b;
  }

  if (Array.isArray(a) || Array.isArray(b)) {
    if (!Array.isArray(a) || !Array.isArray(b) || a.length !== b.length) {
      return false;
    }
    return a.every((item, i) => deepEquals(item, b[i]!));
  }

  if (typeof a === "object" || typeof b === "object") {
    if (typeof a !== "object" || typeof b !== "object") {
      return false;
    }
    const aKeys = Object.keys(a);
    const bKeys = Object.keys(b);
    if (aKeys.length !== bKeys.length) {
      return false;
    }
    return aKeys.every(
      (key) => Object.prototype.hasOwnProperty.call(b, key) && deepEquals(a[key]!, b[key]!),
    );
  }

  if (typeof a === "number" && typeof b === "number") {
    return a === b;
  }
  return a === b;
}

function asObject(value: JsonValue): JsonObject {
  if (value === null || typeof value !== "object" || Array.isArray(value)) {
    throw new Error(`expected a JSON object, got ${JSON.stringify(value)}`);
  }
  return value;
}

function asArray(value: JsonValue): JsonValue[] {
  if (!Array.isArray(value)) {
    throw new Error(`expected a JSON array, got ${JSON.stringify(value)}`);
  }
  return value;
}

function asString(value: JsonValue): string {
  if (typeof value !== "string") {
    throw new Error(`expected a JSON string, got ${JSON.stringify(value)}`);
  }
  return value;
}

function asNumber(value: JsonValue): number {
  if (typeof value !== "number") {
    throw new Error(`expected a JSON number, got ${JSON.stringify(value)}`);
  }
  return value;
}

function asBoolean(value: JsonValue): boolean {
  if (typeof value !== "boolean") {
    throw new Error(`expected a JSON boolean, got ${JSON.stringify(value)}`);
  }
  return value;
}

function buildColorValue(o: JsonObject): ColorValue {
  return {
    red: asNumber(o["red"]!),
    green: asNumber(o["green"]!),
    blue: asNumber(o["blue"]!),
    model: asNumber(o["model"]!) as ColorValue["model"],
    ...("hue" in o ? { hue: asNumber(o["hue"]!) } : {}),
    ...("saturation" in o ? { saturation: asNumber(o["saturation"]!) } : {}),
    ...("x" in o ? { x: asNumber(o["x"]!) } : {}),
    ...("y" in o ? { y: asNumber(o["y"]!) } : {}),
    ...("white" in o ? { white: asNumber(o["white"]!) } : {}),
    ...("warmWhite" in o ? { warmWhite: asNumber(o["warmWhite"]!) } : {}),
    ...("coldWhite" in o ? { coldWhite: asNumber(o["coldWhite"]!) } : {}),
  };
}

function buildStateValue(o: JsonObject): CanonicalCapabilityStateValue {
  type S = CanonicalCapabilityStateValue;
  return {
    kind: asString(o["kind"]!) as CanonicalCapabilityStateValue["kind"],
    ...("toggle" in o ? ({ toggle: asBoolean(o["toggle"]!) } satisfies Partial<S>) : {}),
    ...("number" in o ? ({ number: asNumber(o["number"]!) } satisfies Partial<S>) : {}),
    ...("text" in o ? ({ text: asString(o["text"]!) } satisfies Partial<S>) : {}),
    ...("color" in o ? ({ color: buildColorValue(asObject(o["color"]!)) } satisfies Partial<S>) : {}),
    ...("tokens" in o ? ({ tokens: asArray(o["tokens"]!).map(asString) } satisfies Partial<S>) : {}),
  };
}

function buildCanonicalState(
  o: JsonObject,
): Record<string, CanonicalCapabilityStateValue | null> {
  const out: Record<string, CanonicalCapabilityStateValue | null> = {};
  for (const [key, value] of Object.entries(o)) {
    out[key] = value === null ? null : buildStateValue(asObject(value));
  }
  return out;
}

function buildCapability(o: JsonObject): CapabilityAvailability {
  return {
    key: asString(o["key"]!),
    kind: asString(o["kind"]!) as CapabilityAvailability["kind"],
    controllable: asBoolean(o["controllable"]!),
    label: asString(o["label"]!),
    ...("allowedTokens" in o
      ? { allowedTokens: asArray(o["allowedTokens"]!).map(asString) }
      : {}),
    ...("unit" in o ? { unit: asString(o["unit"]!) } : {}),
    ...("min" in o ? { min: asNumber(o["min"]!) } : {}),
    ...("max" in o ? { max: asNumber(o["max"]!) } : {}),
    ...("step" in o ? { step: asNumber(o["step"]!) } : {}),
    ...("channelLabels" in o
      ? {
          channelLabels: asArray(o["channelLabels"]!).map((c) => {
            const co = asObject(c);
            return { index: asNumber(co["index"]!), label: asString(co["label"]!) };
          }),
        }
      : {}),
    ...( "channels" in o
      ? {
          channels: asArray(o["channels"]!).map((c) => {
            const co = asObject(c);
            return {
              number: asNumber(co["number"]!),
              ...("sourceId" in co && co["sourceId"] !== null
                ? { sourceId: asString(co["sourceId"]!) }
                : {}),
              label: asString(co["label"]!),
              controllable: asBoolean(co["controllable"]!),
            };
          }),
        }
      : {}),
    isCritical: asBoolean(o["isCritical"]!),
    ...("options" in o && o["options"] !== null
      ? {
          options: asArray(o["options"]!).map((x) => {
            const xo = asObject(x);
            return {
              token: asString(xo["token"]!),
              ...("sourceId" in xo && xo["sourceId"] !== null ? { sourceId: asString(xo["sourceId"]!) } : {}),
              ...("semantics" in xo && xo["semantics"] !== null ? { semantics: asArray(xo["semantics"]!).map(asString) } : {}),
            };
          }),
        }
      : {}),
  };
}

function buildDescriptor(o: JsonObject): CapabilityAvailabilityDescriptor {
  return {
    deviceType: asString(o["deviceType"]!) as CapabilityAvailabilityDescriptor["deviceType"],
    capabilities: asArray(o["capabilities"]!).map((c) => buildCapability(asObject(c))),
  };
}

function buildUnmappedProperty(o: JsonObject): CanonicalUnmappedProperty {
  return {
    key: asString(o["key"]!),
    valueType: asString(o["valueType"]!) as CanonicalUnmappedProperty["valueType"],
    currentValue: o["currentValue"] === null ? null : asString(o["currentValue"]!),
    writable: asBoolean(o["writable"]!),
    ...("displayName" in o ? { displayName: asString(o["displayName"]!) } : {}),
    ...("allowedValues" in o
      ? { allowedValues: asArray(o["allowedValues"]!).map(asString) }
      : {}),
    ...("unit" in o ? { unit: asString(o["unit"]!) } : {}),
    ...("description" in o ? { description: asString(o["description"]!) } : {}),
  };
}

function buildCommandValue(o: JsonObject): DeviceCommandValue {
  type C = DeviceCommandValue;
  return {
    key: asString(o["key"]!),
    kind: asString(o["kind"]!) as DeviceCommandValue["kind"],
    ...("boolValue" in o ? ({ boolValue: asBoolean(o["boolValue"]!) } satisfies Partial<C>) : {}),
    ...("tokenValue" in o ? ({ tokenValue: asString(o["tokenValue"]!) } satisfies Partial<C>) : {}),
    ...("numberValue" in o ? ({ numberValue: asNumber(o["numberValue"]!) } satisfies Partial<C>) : {}),
    ...("textValue" in o ? ({ textValue: asString(o["textValue"]!) } satisfies Partial<C>) : {}),
    ...("colorValue" in o ? ({ colorValue: buildColorValue(asObject(o["colorValue"]!)) } satisfies Partial<C>) : {}),
    ...("tokensValue" in o ? ({ tokensValue: asArray(o["tokensValue"]!).map(asString) } satisfies Partial<C>) : {}),
  };
}

function buildCommandRequest(o: JsonObject): CanonicalDeviceCommandRequest {
  return {
    deviceType: asString(o["deviceType"]!) as CanonicalDeviceCommandRequest["deviceType"],
    values: asArray(o["values"]!).map((v) => buildCommandValue(asObject(v))),
  };
}

function buildExposeDevice(o: JsonObject): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: asString(o["logicalDeviceId"]!),
    friendlyName: asString(o["friendlyName"]!),
    deviceType: asString(o["deviceType"]!) as MatterBridgeExposeDevice["deviceType"],
    availability: asString(o["availability"]!),
    availabilityDescriptor: buildDescriptor(asObject(o["availabilityDescriptor"]!)),
    ...("canonicalState" in o
      ? { canonicalState: buildCanonicalState(asObject(o["canonicalState"]!)) }
      : {}),
    ...("unmappedProperties" in o
      ? {
          unmappedProperties: asArray(o["unmappedProperties"]!).map((p) =>
            buildUnmappedProperty(asObject(p)),
          ),
        }
      : {}),
    ...("roomName" in o ? { roomName: asString(o["roomName"]!) } : {}),
    ...("silent" in o ? { silent: o["silent"] === true } : {}),
    ...("onOffKind" in o ? { onOffKind: asOnOffKind(o["onOffKind"]!) } : {}),
    ...("areaLabels" in o
      ? {
          areaLabels: Object.fromEntries(
            Object.entries(asObject(o["areaLabels"]!)).map(([token, label]) => [token, asString(label)]),
          ),
        }
      : {}),
  };
}

function asOnOffKind(v: JsonValue): OnOffKind {
  const s = asString(v);
  if (s !== "light" && s !== "plug") {
    throw new Error(`Golden fixture carries an unknown onOffKind '${s}'.`);
  }
  return s;
}

function buildFabricDescriptor(o: JsonObject): MatterBridgeFabricDescriptor {
  return {
    fabricIndex: asNumber(o["fabricIndex"]!),
    rootVendorId: asNumber(o["rootVendorId"]!),
    nodeId: asString(o["nodeId"]!),
    ...("label" in o ? { label: asString(o["label"]!) } : {}),
  };
}

const builders = {
  MatterBridgeExposeDevice: (o: JsonObject): MatterBridgeExposeDevice => buildExposeDevice(o),

  MatterBridgeExposeSnapshot: (o: JsonObject): MatterBridgeExposeSnapshot => ({
    devices: asArray(o["devices"]!).map((d) => buildExposeDevice(asObject(d))),
    revision: asNumber(o["revision"]!),
    ...("sequenceNumber" in o ? { sequenceNumber: asNumber(o["sequenceNumber"]!) } : {}),
  }),

  MatterBridgeExposeRemove: (o: JsonObject): MatterBridgeExposeRemove => ({
    logicalDeviceId: asString(o["logicalDeviceId"]!),
  }),

  MatterBridgeStateMessage: (o: JsonObject): MatterBridgeStateMessage => ({
    logicalDeviceId: asString(o["logicalDeviceId"]!),
    canonicalState: buildCanonicalState(asObject(o["canonicalState"]!)),
    timestamp: asString(o["timestamp"]!),
    sequenceNumber: asNumber(o["sequenceNumber"]!),
    ...("availability" in o ? { availability: asString(o["availability"]!) } : {}),
    ...("silent" in o ? { silent: o["silent"] === true } : {}),
  }),

  MatterBridgeCanonicalCommand: (o: JsonObject): MatterBridgeCanonicalCommand => ({
    correlationId: asString(o["correlationId"]!),
    logicalDeviceId: asString(o["logicalDeviceId"]!),
    fabricIndex: asNumber(o["fabricIndex"]!),
    request: buildCommandRequest(asObject(o["request"]!)),
    ...(o["answerWithinMs"] !== undefined ? { answerWithinMs: asNumber(o["answerWithinMs"]) } : {}),
  }),

  MatterBridgeSceneActivate: (o: JsonObject): MatterBridgeSceneActivate => ({
    correlationId: asString(o["correlationId"]!),
    sceneId: asString(o["sceneId"]!),
    fabricIndex: asNumber(o["fabricIndex"]!),
  }),

  MatterBridgeSnapshotRequest: (o: JsonObject): MatterBridgeSnapshotRequest => ({
    correlationId: asString(o["correlationId"]!),
    logicalDeviceId: asString(o["logicalDeviceId"]!),
    fabricIndex: asNumber(o["fabricIndex"]!),
  }),

  MatterBridgeSnapshotResponse: (o: JsonObject): MatterBridgeSnapshotResponse => ({
    correlationId: asString(o["correlationId"]!),
    success: asBoolean(o["success"]!),
    ...("dataBase64" in o ? { dataBase64: asString(o["dataBase64"]!) } : {}),
    ...("errorCode" in o ? { errorCode: asString(o["errorCode"]!) } : {}),
    ...("errorMessage" in o ? { errorMessage: asString(o["errorMessage"]!) } : {}),
  }),

  MatterBridgeSnapshotResponseFailure: (o: JsonObject): MatterBridgeSnapshotResponse => ({
    correlationId: asString(o["correlationId"]!),
    success: asBoolean(o["success"]!),
    ...("dataBase64" in o ? { dataBase64: asString(o["dataBase64"]!) } : {}),
    ...("errorCode" in o ? { errorCode: asString(o["errorCode"]!) } : {}),
    ...("errorMessage" in o ? { errorMessage: asString(o["errorMessage"]!) } : {}),
  }),

  MatterBridgeMediaTicketRequest: (o: JsonObject): MatterBridgeMediaTicketRequest => ({
    correlationId: asString(o["correlationId"]!),
    logicalDeviceId: asString(o["logicalDeviceId"]!),
    fabricIndex: asNumber(o["fabricIndex"]!),
  }),

  MatterBridgeMediaTicketResponse: (o: JsonObject): MatterBridgeMediaTicketResponse => ({
    correlationId: asString(o["correlationId"]!),
    success: asBoolean(o["success"]!),
    ...("ticket" in o ? { ticket: asString(o["ticket"]!) } : {}),
    ...("streamPath" in o ? { streamPath: asString(o["streamPath"]!) } : {}),
    ...("expiresAtUtc" in o ? { expiresAtUtc: asString(o["expiresAtUtc"]!) } : {}),
    ...("errorCode" in o ? { errorCode: asString(o["errorCode"]!) } : {}),
    ...("errorMessage" in o ? { errorMessage: asString(o["errorMessage"]!) } : {}),
  }),

  MatterBridgeMediaTicketResponseFailure: (o: JsonObject): MatterBridgeMediaTicketResponse => ({
    correlationId: asString(o["correlationId"]!),
    success: asBoolean(o["success"]!),
    ...("ticket" in o ? { ticket: asString(o["ticket"]!) } : {}),
    ...("streamPath" in o ? { streamPath: asString(o["streamPath"]!) } : {}),
    ...("expiresAtUtc" in o ? { expiresAtUtc: asString(o["expiresAtUtc"]!) } : {}),
    ...("errorCode" in o ? { errorCode: asString(o["errorCode"]!) } : {}),
    ...("errorMessage" in o ? { errorMessage: asString(o["errorMessage"]!) } : {}),
  }),

  MatterBridgeCommandResponse: (o: JsonObject): MatterBridgeCommandResponse => ({
    correlationId: asString(o["correlationId"]!),
    success: asBoolean(o["success"]!),
    ...("status" in o ? { status: asString(o["status"]!) } : {}),
    ...("errorCode" in o ? { errorCode: asString(o["errorCode"]!) } : {}),
    ...("errorMessage" in o ? { errorMessage: asString(o["errorMessage"]!) } : {}),
    ...("durationMs" in o ? { durationMs: asNumber(o["durationMs"]!) } : {}),
  }),

  MatterBridgeCommissioningState: (o: JsonObject): MatterBridgeCommissioningState => ({
    commissioned: asBoolean(o["commissioned"]!),
    windowOpen: asBoolean(o["windowOpen"]!),
    vendorId: asNumber(o["vendorId"]!),
    productId: asNumber(o["productId"]!),
    ...("windowKind" in o ? { windowKind: asString(o["windowKind"]!) } : {}),
    ...("qrCodePayload" in o ? { qrCodePayload: asString(o["qrCodePayload"]!) } : {}),
    ...("manualPairingCode" in o
      ? { manualPairingCode: asString(o["manualPairingCode"]!) }
      : {}),
    ...("windowExpiresAtUtc" in o
      ? { windowExpiresAtUtc: asString(o["windowExpiresAtUtc"]!) }
      : {}),
  }),

  MatterBridgeFabricDescriptor: (o: JsonObject): MatterBridgeFabricDescriptor =>
    buildFabricDescriptor(o),

  MatterBridgeFabricList: (o: JsonObject): MatterBridgeFabricList => ({
    fabrics: asArray(o["fabrics"]!).map((f) => buildFabricDescriptor(asObject(f))),
  }),

  MatterBridgeFabricEvent: (o: JsonObject): MatterBridgeFabricEvent => ({
    change: asString(o["change"]!),
    fabric: buildFabricDescriptor(asObject(o["fabric"]!)),
    timestampUtc: asString(o["timestampUtc"]!),
  }),

  MatterBridgeCommissioningRequest: (o: JsonObject): MatterBridgeCommissioningRequest => ({
    action: asString(o["action"]!),
    ...("fabricIndex" in o ? { fabricIndex: asNumber(o["fabricIndex"]!) } : {}),
  }),
} as const;

function assertRoundTrips<K extends keyof typeof builders>(
  builderKey: K,
  fixtureKey: string = builderKey,
): JsonValue {
  const goldenEntry = entry(fixtureKey);
  const typed = builders[builderKey](goldenEntry);
  const reSerialised = toWireObject(typed) as JsonValue;

  expect(
    deepEquals(reSerialised, goldenEntry),
    `record ${fixtureKey} must re-serialise to the golden fixture entry.\n` +
      `  golden:    ${JSON.stringify(goldenEntry)}\n` +
      `  reSerial.: ${JSON.stringify(reSerialised)}`,
  ).toBe(true);

  return reSerialised;
}

describe("Matter-bridge protocol parity (shared golden fixture)", () => {
  it("MatterBridgeExposeDevice (full) round-trips", () =>
    void assertRoundTrips("MatterBridgeExposeDevice"));

  it("MatterBridgeExposeDevice (minimal) round-trips", () =>
    void assertRoundTrips("MatterBridgeExposeDevice", "MatterBridgeExposeDeviceMinimal"));

  it("MatterBridgeExposeDevice (TokenSet capability) round-trips", () =>
    void assertRoundTrips("MatterBridgeExposeDevice", "MatterBridgeExposeDeviceVacuum"));

  it("MatterBridgeExposeDevice (onOffKind) round-trips", () =>
    void assertRoundTrips("MatterBridgeExposeDevice", "MatterBridgeExposeDeviceSwitch"));

  it("MatterBridgeExposeSnapshot round-trips", () =>
    void assertRoundTrips("MatterBridgeExposeSnapshot"));

  it("MatterBridgeExposeRemove round-trips", () =>
    void assertRoundTrips("MatterBridgeExposeRemove"));

  it("MatterBridgeStateMessage (full) round-trips", () =>
    void assertRoundTrips("MatterBridgeStateMessage"));

  it("MatterBridgeStateMessage (minimal) round-trips", () =>
    void assertRoundTrips("MatterBridgeStateMessage", "MatterBridgeStateMessageMinimal"));

  it("MatterBridgeCanonicalCommand round-trips", () =>
    void assertRoundTrips("MatterBridgeCanonicalCommand"));

  it("MatterBridgeCanonicalCommand (TokenSet value) round-trips", () =>
    void assertRoundTrips("MatterBridgeCanonicalCommand", "MatterBridgeCanonicalCommandVacuum"));

  it("MatterBridgeSceneActivate round-trips", () =>
    void assertRoundTrips("MatterBridgeSceneActivate"));

  it("MatterBridgeCommandResponse (success) round-trips", () =>
    void assertRoundTrips("MatterBridgeCommandResponse"));

  it("MatterBridgeCommandResponse (failure) round-trips", () =>
    void assertRoundTrips("MatterBridgeCommandResponse", "MatterBridgeCommandResponseFailure"));

  it("MatterBridgeCommissioningState (open) round-trips", () =>
    void assertRoundTrips("MatterBridgeCommissioningState"));

  it("MatterBridgeCommissioningState (closed) round-trips", () =>
    void assertRoundTrips("MatterBridgeCommissioningState", "MatterBridgeCommissioningStateClosed"));

  it("MatterBridgeFabricDescriptor (labelled) round-trips", () =>
    void assertRoundTrips("MatterBridgeFabricDescriptor"));

  it("MatterBridgeFabricDescriptor (unlabelled) round-trips", () =>
    void assertRoundTrips("MatterBridgeFabricDescriptor", "MatterBridgeFabricDescriptorUnlabelled"));

  it("MatterBridgeFabricList round-trips", () => void assertRoundTrips("MatterBridgeFabricList"));

  it("MatterBridgeFabricEvent round-trips", () => void assertRoundTrips("MatterBridgeFabricEvent"));

  it("MatterBridgeCommissioningRequest (remove-fabric) round-trips", () =>
    void assertRoundTrips("MatterBridgeCommissioningRequest"));

  it("MatterBridgeCommissioningRequest (open-window) round-trips", () =>
    void assertRoundTrips(
      "MatterBridgeCommissioningRequest",
      "MatterBridgeCommissioningRequestOpenWindow",
    ));

  it("wire enums serialise as member-name strings", () => {
    const wire = asObject(assertRoundTrips("MatterBridgeExposeDevice"));

    expect(wire["deviceType"]).toBe("Light");
    const descriptor = asObject(wire["availabilityDescriptor"]!);
    expect(descriptor["deviceType"]).toBe("Light");

    const firstCap = asObject(asArray(descriptor["capabilities"]!)[0]!);
    expect(firstCap["kind"]).toBe("Toggle");
    expect(firstCap).toHaveProperty("isCritical");
    expect(firstCap["isCritical"]).toBe(false);

    const canonicalState = asObject(wire["canonicalState"]!);
    const brightness = asObject(canonicalState["light.brightness"]!);
    expect(brightness["kind"]).toBe("Number");

    const firstUnmapped = asObject(asArray(wire["unmappedProperties"]!)[0]!);
    expect(firstUnmapped["valueType"]).toBe("Number");
  });

  it("command request deviceType and value kinds are strings", () => {
    const wire = asObject(assertRoundTrips("MatterBridgeCanonicalCommand"));
    const request = asObject(wire["request"]!);
    expect(request["deviceType"]).toBe("Light");

    const values = asArray(request["values"]!);
    expect(asObject(values[0]!)["kind"]).toBe("Toggle");
    expect(asObject(values[1]!)["kind"]).toBe("Number");
  });

  it("ColorModel serialises as a numeric ordinal (Rgb = 0), not a string", () => {
    const wire = asObject(assertRoundTrips("MatterBridgeExposeDevice"));
    const canonicalState = asObject(wire["canonicalState"]!);
    const color = asObject(asObject(canonicalState["light.color"]!)["color"]!);

    expect(color["model"]).toBe(0);
    expect(typeof color["model"]).toBe("number");
  });

  it("null optional fields are omitted from the wire (key absent, not null)", () => {
    const minimal = asObject(
      assertRoundTrips("MatterBridgeExposeDevice", "MatterBridgeExposeDeviceMinimal"),
    );
    expect("canonicalState" in minimal).toBe(false);
    expect("unmappedProperties" in minimal).toBe(false);
    expect("roomName" in minimal).toBe(false);

    const closed = asObject(
      assertRoundTrips("MatterBridgeCommissioningState", "MatterBridgeCommissioningStateClosed"),
    );
    expect("qrCodePayload" in closed).toBe(false);
    expect("manualPairingCode" in closed).toBe(false);
    expect("windowKind" in closed).toBe(false);
    expect("windowExpiresAtUtc" in closed).toBe(false);
  });

  it("an explicit null canonicalState value is preserved as JSON null", () => {
    const wire = asObject(assertRoundTrips("MatterBridgeStateMessage"));
    const canonicalState = asObject(wire["canonicalState"]!);

    expect("lock.doorState" in canonicalState).toBe(true);
    expect(canonicalState["lock.doorState"]).toBeNull();
  });

  it("every protocol record name has a golden fixture entry (coverage guard)", () => {
    const recordTypeNames = [
      "MatterBridgeExposeDevice",
      "MatterBridgeExposeSnapshot",
      "MatterBridgeExposeRemove",
      "MatterBridgeStateMessage",
      "MatterBridgeCanonicalCommand",
      "MatterBridgeSceneActivate",
      "MatterBridgeSnapshotRequest",
      "MatterBridgeSnapshotResponse",
      "MatterBridgeMediaTicketRequest",
      "MatterBridgeMediaTicketResponse",
      "MatterBridgeCommandResponse",
      "MatterBridgeCommissioningState",
      "MatterBridgeFabricDescriptor",
      "MatterBridgeFabricList",
      "MatterBridgeFabricEvent",
      "MatterBridgeCommissioningRequest",
    ] as const;

    const fixtureKeys = Object.keys(golden).filter((k) => !k.startsWith("_"));
    for (const name of recordTypeNames) {
      expect(fixtureKeys, `record ${name} must have a golden fixture entry of the same name`).toContain(
        name,
      );
      expect(
        Object.prototype.hasOwnProperty.call(builders, name),
        `record ${name} must have a typed builder (so its field names are compiler-enforced)`,
      ).toBe(true);
    }
  });
});
