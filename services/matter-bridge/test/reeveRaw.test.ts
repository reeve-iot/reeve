import { describe, expect, it } from "vitest";

import {
  REEVE_RAW_BEHAVIOR_KEY,
  REEVE_RAW_CLUSTER_ID,
  REEVE_RAW_ENTRIES_ATTRIBUTE_ID,
  ReeveRaw,
  ReeveRawClusterModel,
  ReeveRawServer,
  rawWritePayload,
  reeveRawDefaults,
} from "../src/matter/clusters/reeveRaw.js";
import { AttributeModel } from "@matter/main/model";
import type { Endpoint } from "@matter/main";

function fakeEndpoint(entries: { key: string; value: string }[]): Endpoint {
  return { state: { reeveRaw: { entries } } } as unknown as Endpoint;
}

describe("Reeve Raw manufacturer cluster", () => {
  it("is allocated at 0xFFF1FC01 with the Entries attribute and a derivable behavior key", () => {
    expect(REEVE_RAW_CLUSTER_ID).toBe(0xfff1fc01);
    expect(REEVE_RAW_ENTRIES_ATTRIBUTE_ID).toBe(0x0000);
    expect(REEVE_RAW_BEHAVIOR_KEY).toBe("reeveRaw");
  });

  it("builds a usable ClusterType (id + name + Entries attribute) and a composable behavior", () => {
    expect(ReeveRaw.id).toBe(REEVE_RAW_CLUSTER_ID);
    expect(ReeveRaw.name).toBe("ReeveRaw");
    expect(Object.keys(ReeveRaw.attributes ?? {})).toContain("entries");
    expect((ReeveRawServer as { cluster?: { id?: number } }).cluster?.id).toBe(REEVE_RAW_CLUSTER_ID);
  });

  it("reeveRawDefaults wraps entries into the construction-defaults block", () => {
    expect(reeveRawDefaults([{ key: "tone", value: "siren1" }])).toEqual({
      reeveRaw: { entries: [{ key: "tone", value: "siren1" }] },
    });
  });

  it("rawWritePayload replaces an existing key and preserves the rest", () => {
    const ep = fakeEndpoint([
      { key: "a", value: "1" },
      { key: "b", value: "2" },
    ]);
    expect(rawWritePayload(ep, "b", "9")).toEqual({
      reeveRaw: { entries: [{ key: "a", value: "1" }, { key: "b", value: "9" }] },
    });
  });

  it("rawWritePayload appends a new key", () => {
    const ep = fakeEndpoint([{ key: "a", value: "1" }]);
    expect(rawWritePayload(ep, "c", "3")).toEqual({
      reeveRaw: { entries: [{ key: "a", value: "1" }, { key: "c", value: "3" }] },
    });
  });

  it("declares Entries as fabric-read-only, so a controller cannot author Reeve state", () => {
    const entries = ReeveRawClusterModel.children.find((c) => c.name === "Entries") as AttributeModel | undefined;

    expect(entries?.access.definition).toBe("R");
    expect(String(entries?.quality)).toContain("N");
  });

  it("rawWritePayload is pure (does not mutate the endpoint's current entries)", () => {
    const entries = [{ key: "a", value: "1" }];
    const ep = fakeEndpoint(entries);
    rawWritePayload(ep, "a", "2");
    expect(entries).toEqual([{ key: "a", value: "1" }]);
  });
});
