import { describe, expect, it, vi } from "vitest";

const nativeModuleLoads = vi.hoisted(() => vi.fn());

vi.mock("node-datachannel", () => {
  nativeModuleLoads();
  return {};
});

describe("bridge main media imports", () => {
  it("does not load node-datachannel when the main module is imported", async () => {
    await import("../src/main.js");
    expect(nativeModuleLoads).not.toHaveBeenCalled();
  });
});
