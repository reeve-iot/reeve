import { describe, expect, it } from "vitest";

import { nativeFootprintBytes, readMemoryFootprint } from "../src/health/memoryFootprint.js";

describe("memory footprint", () => {
  it("reports a plausible live footprint without throwing", () => {
    const footprint = readMemoryFootprint();
    expect(footprint.rssBytes).toBeGreaterThan(0);
    expect(footprint.heapUsedBytes).toBeGreaterThan(0);
    expect(footprint.processRssBytes).toBeGreaterThan(0);
    for (const value of [footprint.peakRssBytes, footprint.limitBytes]) {
      expect(value === -1 || value > 0).toBe(true);
    }
  });

  it("counts the bytes V8 cannot account for — that is the whole point", () => {
    const gap = nativeFootprintBytes({
      rssBytes: 140_000_000,
      peakRssBytes: 140_000_000,
      limitBytes: 536_870_912,
      heapUsedBytes: 60_000_000,
      externalBytes: 20_000_000,
      processRssBytes: 176_000_000,
      fromCgroup: true,
    });
    expect(gap).toBe(60_000_000);
  });

  it("never reports a negative native footprint", () => {
    const gap = nativeFootprintBytes({
      rssBytes: 50_000_000,
      peakRssBytes: -1,
      limitBytes: -1,
      heapUsedBytes: 45_000_000,
      externalBytes: 20_000_000,
      processRssBytes: 50_000_000,
      fromCgroup: false,
    });
    expect(gap).toBe(0);
  });

  it("degrades to the process figures when no cgroup is readable", () => {
    const footprint = readMemoryFootprint();
    if (!footprint.fromCgroup) {
      expect(footprint.rssBytes).toBe(footprint.processRssBytes);
    }
    expect(typeof footprint.fromCgroup).toBe("boolean");
  });
});
