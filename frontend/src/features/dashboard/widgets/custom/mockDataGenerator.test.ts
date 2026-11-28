import { describe, it, expect } from 'vitest';
import { generateMockState, generateMockHistory } from './mockDataGenerator';
import { deviceHistoryResponseSchema } from '../../../../contracts/generated/devices';

describe('generateMockState — realistic raw values for vendor + canonical keys', () => {
  it('returns a numeric wattage for an energy meter power key', () => {
    for (let i = 0; i < 20; i++) {
      const v = generateMockState('power');
      expect(typeof v).toBe('number');
      expect(v as number).toBeGreaterThanOrEqual(0);
    }
  });

  it('returns a numeric z2m brightness (0-254) for a brightness key', () => {
    for (let i = 0; i < 20; i++) {
      const v = generateMockState('brightness');
      expect(typeof v).toBe('number');
      expect(v as number).toBeGreaterThanOrEqual(0);
      expect(v as number).toBeLessThanOrEqual(254);
    }
  });

  it("returns an ON/OFF string for a switch vendor 'state' key", () => {
    const seen = new Set<unknown>();
    for (let i = 0; i < 30; i++) seen.add(generateMockState('state'));
    for (const v of seen) expect(['ON', 'OFF']).toContain(v);
  });

  it('returns a numeric temperature for a sensor.temperature canonical key', () => {
    const v = generateMockState('sensor.temperature');
    expect(typeof v).toBe('number');
    expect(v as number).toBeGreaterThan(-50);
    expect(v as number).toBeLessThan(80);
  });

  it('returns a 0-100 position for a cover.position canonical key', () => {
    for (let i = 0; i < 20; i++) {
      const v = generateMockState('cover.position');
      expect(typeof v).toBe('number');
      expect(v as number).toBeGreaterThanOrEqual(0);
      expect(v as number).toBeLessThanOrEqual(100);
    }
  });

  it('returns a media transport token for mediaplayer.state', () => {
    const seen = new Set<unknown>();
    for (let i = 0; i < 30; i++) seen.add(generateMockState('mediaplayer.state'));
    for (const v of seen) expect(['playing', 'paused', 'idle']).toContain(v);
  });

  it('returns a string title for a media_title vendor key', () => {
    expect(typeof generateMockState('media_title')).toBe('string');
  });
});

describe('generateMockHistory — real DeviceHistoryResponse shape', () => {
  it('produces an object that validates against the real deviceHistoryResponseSchema', () => {
    const history = generateMockHistory('sensor.power');
    const parsed = deviceHistoryResponseSchema.safeParse(history);
    expect(parsed.success).toBe(true);
  });

  it('emits telemetry samples tagged with the requested metric name and numeric values', () => {
    const history = generateMockHistory('sensor.power');
    expect(history.telemetry.length).toBeGreaterThan(0);
    for (const sample of history.telemetry) {
      expect(sample.metricName).toBe('sensor.power');
      expect(typeof sample.numericValue).toBe('number');
    }
  });
});
