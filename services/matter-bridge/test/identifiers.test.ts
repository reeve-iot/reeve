import { describe, expect, it } from "vitest";

import {
  buttonRef,
  channelRef,
  endpointIdFor,
  fnv1a64Hex,
  MATTER_SERIAL_NUMBER_MAX_LEN,
  MATTER_UNIQUE_ID_MAX_LEN,
  memberKey,
  parseEndpointId,
  serialNumberFor,
  singleRef,
  stripDashes,
  uniqueIdFor,
} from "../src/matter/identifiers.js";

const GUID = "11112222-3333-4444-5555-666677778888";
const GUID_STRIPPED = "11112222333344445555666677778888";
const GUID2 = "11112222-3333-4444-5555-66667777ffff";
const GUID2_STRIPPED = "1111222233334444555566667777ffff";

const isHex = (s: string): boolean => /^[0-9a-f]+$/.test(s);

describe("identifier scheme", () => {
  it("strips dashes and lower-cases the guid", () => {
    expect(stripDashes(GUID)).toBe(GUID_STRIPPED);
    expect(stripDashes("ABCD-EF")).toBe("abcdef");
  });

  it("single device: dev-{guid} / {guid} uniqueId / distinct ≤32 serialNumber", () => {
    const ref = singleRef(GUID);
    expect(endpointIdFor(ref)).toBe(`dev-${GUID_STRIPPED}`);
    expect(uniqueIdFor(ref)).toBe(GUID_STRIPPED);
    expect(serialNumberFor(ref)).toBe(`r${GUID_STRIPPED}`.slice(0, MATTER_SERIAL_NUMBER_MAX_LEN));
    expect(serialNumberFor(ref).length).toBeLessThanOrEqual(MATTER_SERIAL_NUMBER_MAX_LEN);
    expect(serialNumberFor(ref)).not.toBe(uniqueIdFor(ref));
  });

  it("single uniqueId is exactly 32 chars (at the ecosystem limit)", () => {
    expect(uniqueIdFor(singleRef(GUID))).toHaveLength(MATTER_UNIQUE_ID_MAX_LEN);
  });

  it("single uniqueId != serialNumber for a full GUID (matter.js warns if equal)", () => {
    expect(uniqueIdFor(singleRef(GUID))).not.toBe(serialNumberFor(singleRef(GUID)));
    expect(uniqueIdFor(singleRef("abc123"))).not.toBe(serialNumberFor(singleRef("abc123")));
  });

  it("serialNumber keeps the reeve- prefix for a short device id (room to spare)", () => {
    expect(serialNumberFor(singleRef("abc123"))).toBe("reeve-abc123");
  });

  it("single device with a full 32-char guid: uniqueId fits (does NOT throw)", () => {
    expect(() => uniqueIdFor(singleRef(GUID))).not.toThrow();
  });

  it("single uniqueId of a >32-char (non-standard) id THROWS (no silent de-dup-key truncation)", () => {
    const tooLong = "x".repeat(33);
    expect(() => uniqueIdFor(singleRef(tooLong))).toThrowError(/exceeds 32/);
  });
});

describe("member identifier scheme — FIX 1 (multi-gang / multi-button, full 32-char GUID)", () => {
  it("gang/button endpoint ids carry the readable -ch{n}/-b{n} suffix", () => {
    expect(endpointIdFor(channelRef(GUID, 1))).toBe(`dev-${GUID_STRIPPED}-ch1`);
    expect(endpointIdFor(buttonRef(GUID, 2))).toBe(`dev-${GUID_STRIPPED}-b2`);
  });

  it("member uniqueId AND serialNumber are BOTH ≤32 for a full 32-char GUID (no throw)", () => {
    for (const ref of [channelRef(GUID, 0), channelRef(GUID, 1), buttonRef(GUID, 0)]) {
      expect(() => uniqueIdFor(ref)).not.toThrow();
      const uid = uniqueIdFor(ref);
      const ser = serialNumberFor(ref);
      expect(uid.length).toBeLessThanOrEqual(MATTER_UNIQUE_ID_MAX_LEN);
      expect(ser.length).toBeLessThanOrEqual(MATTER_SERIAL_NUMBER_MAX_LEN);
    }
  });

  it("member uniqueId != serialNumber (matter.js warns if equal) — serial is 'r'-prefixed, uid is hex-leading", () => {
    const ref = channelRef(GUID, 1);
    const uid = uniqueIdFor(ref);
    const ser = serialNumberFor(ref);
    expect(uid).not.toBe(ser);
    expect(ser.startsWith("r")).toBe(true);
    expect(isHex(uid[0]!)).toBe(true);
  });

  it("members of ONE device get DISTINCT ≤32 uniqueIds AND DISTINCT ≤32 serialNumbers", () => {
    const refs = [channelRef(GUID, 0), channelRef(GUID, 1), channelRef(GUID, 2), buttonRef(GUID, 0)];
    const uids = refs.map(uniqueIdFor);
    const sers = refs.map(serialNumberFor);
    expect(new Set(uids).size).toBe(refs.length);
    expect(new Set(sers).size).toBe(refs.length);
    refs.forEach((_ref, i) => {
      expect(uids[i]!.length).toBeLessThanOrEqual(MATTER_UNIQUE_ID_MAX_LEN);
      expect(sers[i]!.length).toBeLessThanOrEqual(MATTER_SERIAL_NUMBER_MAX_LEN);
      expect(uids[i]).not.toBe(sers[i]);
    });
  });

  it("two DIFFERENT devices' members do NOT collide (even when GUIDs share a long prefix)", () => {
    const a = [channelRef(GUID, 0), channelRef(GUID, 1)];
    const b = [channelRef(GUID2, 0), channelRef(GUID2, 1)];
    const allUids = [...a, ...b].map(uniqueIdFor);
    const allSers = [...a, ...b].map(serialNumberFor);
    expect(new Set(allUids).size).toBe(4);
    expect(new Set(allSers).size).toBe(4);
    expect(GUID_STRIPPED.slice(0, 24)).toBe(GUID2_STRIPPED.slice(0, 24));
    expect(uniqueIdFor(channelRef(GUID, 0))).not.toBe(uniqueIdFor(channelRef(GUID2, 0)));
  });

  it("member ids are STABLE across calls (deterministic digest, no salt)", () => {
    const ref = buttonRef(GUID2, 3);
    expect(uniqueIdFor(ref)).toBe(uniqueIdFor(ref));
    expect(serialNumberFor(ref)).toBe(serialNumberFor(ref));
  });

  it("member uniqueId fits readably for a SHORT device id (digest omitted when it fits)", () => {
    const shortGuid = "abc123";
    expect(uniqueIdFor(channelRef(shortGuid, 0))).toBe("abc123ch0");
    expect(uniqueIdFor(channelRef(shortGuid, 0)).length).toBeLessThanOrEqual(MATTER_UNIQUE_ID_MAX_LEN);
    expect(serialNumberFor(channelRef(shortGuid, 0))).toBe("rabc123ch0");
  });

  it("fnv1a64Hex is a stable 16-hex-char digest", () => {
    const h = fnv1a64Hex("11112222333344445555666677778888:ch1");
    expect(h).toMatch(/^[0-9a-f]{16}$/);
    expect(fnv1a64Hex("a")).not.toBe(fnv1a64Hex("b"));
  });

  it("single-device uniqueId + endpoint id are the bare-guid form (unaffected by the member scheme)", () => {
    expect(uniqueIdFor(singleRef(GUID))).toBe(GUID_STRIPPED);
    expect(endpointIdFor(singleRef(GUID))).toBe(`dev-${GUID_STRIPPED}`);
  });
});

describe("identifier scheme — reverse index", () => {
  it("round-trips an endpoint id back to a member ref (reverse-index rebuild)", () => {
    expect(parseEndpointId(`dev-${GUID_STRIPPED}`)).toEqual({
      reeveDeviceId: GUID_STRIPPED,
      kind: "single",
    });
    expect(parseEndpointId(`dev-${GUID_STRIPPED}-ch3`)).toEqual({
      reeveDeviceId: GUID_STRIPPED,
      kind: "channel",
      index: 3,
    });
    expect(parseEndpointId(`dev-${GUID_STRIPPED}-b7`)).toEqual({
      reeveDeviceId: GUID_STRIPPED,
      kind: "button",
      index: 7,
    });
  });

  it("returns undefined for a non-bridged-device endpoint id (e.g. the aggregator)", () => {
    expect(parseEndpointId("aggregator")).toBeUndefined();
    expect(parseEndpointId("root")).toBeUndefined();
  });

  it("memberKey is dash-insensitive and stable per physical endpoint", () => {
    expect(memberKey(singleRef(GUID))).toBe(memberKey(singleRef(GUID_STRIPPED)));
    expect(memberKey(channelRef(GUID, 0))).toBe(`${GUID_STRIPPED}:ch0`);
    expect(memberKey(buttonRef(GUID, 1))).toBe(`${GUID_STRIPPED}:b1`);
  });
});
