import { describe, expect, it } from "vitest";

import {
  brightnessToLevel,
  kelvinToMireds,
  levelToBrightness,
  MATTER_LEVEL_MAX,
  MATTER_LEVEL_MIN,
  miredsToKelvin,
} from "../src/matter/valueKinds.js";

describe("brightness ↔ level (level = round(b/100 × 253) + 1)", () => {
  it("100% → 254 (max)", () => {
    expect(brightnessToLevel(100)).toBe(MATTER_LEVEL_MAX);
  });

  it("1% → low non-zero level (never 0)", () => {
    const level = brightnessToLevel(1);
    expect(level).toBeGreaterThanOrEqual(MATTER_LEVEL_MIN);
    expect(level).toBe(Math.round((1 / 100) * 253) + 1);
  });

  it("0% maps to level 1 here; the mapper turns 0% into onOff:false (not level 0)", () => {
    expect(brightnessToLevel(0)).toBe(MATTER_LEVEL_MIN);
  });

  it("50% → ~128", () => {
    expect(brightnessToLevel(50)).toBe(Math.round((50 / 100) * 253) + 1);
  });

  it("clamps out-of-range input", () => {
    expect(brightnessToLevel(200)).toBe(MATTER_LEVEL_MAX);
    expect(brightnessToLevel(-5)).toBe(MATTER_LEVEL_MIN);
  });

  it("round-trips within ±1% for every percent 0..100", () => {
    for (let pct = 0; pct <= 100; pct++) {
      const back = levelToBrightness(brightnessToLevel(pct));
      expect(Math.abs(back - pct)).toBeLessThanOrEqual(1);
    }
  });

  it("level 254 → 100%, level 1 → 0%", () => {
    expect(levelToBrightness(254)).toBe(100);
    expect(levelToBrightness(1)).toBe(0);
  });
});

describe("kelvin ↔ mireds (mireds = 1_000_000 K)", () => {
  it("2700K → ~370 mireds", () => {
    expect(kelvinToMireds(2700)).toBe(Math.round(1_000_000 / 2700));
  });

  it("clamps to the physical min/max", () => {
    expect(kelvinToMireds(100000, 153, 500)).toBe(153);
    expect(kelvinToMireds(1000, 153, 500)).toBe(500);
  });

  it("0 or negative kelvin clamps to the coolest (max) mireds", () => {
    expect(kelvinToMireds(0, 153, 500)).toBe(500);
  });

  it("inverse round-trips approximately", () => {
    const k = miredsToKelvin(kelvinToMireds(4000));
    expect(Math.abs(k - 4000)).toBeLessThanOrEqual(2);
  });
});
