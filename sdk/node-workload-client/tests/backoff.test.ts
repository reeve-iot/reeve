import { describe, it, expect } from 'vitest';
import { ReconnectBackoff } from '../src/session/backoff.js';

describe('ReconnectBackoff (exponential backoff + full jitter)', () => {
  it('defaults to base 500ms, cap 30s', () => {
    const b = new ReconnectBackoff();
    expect(b.ceilingForMs(0)).toBe(500);
    expect(b.ceilingForMs(30)).toBe(30_000);
  });

  it('doubles the ceiling per attempt until the cap', () => {
    const b = new ReconnectBackoff({ baseMs: 500, maxMs: 30_000 });
    expect(b.ceilingForMs(0)).toBe(500);
    expect(b.ceilingForMs(1)).toBe(1_000);
    expect(b.ceilingForMs(2)).toBe(2_000);
    expect(b.ceilingForMs(3)).toBe(4_000);
    expect(b.ceilingForMs(6)).toBe(30_000);
    expect(b.ceilingForMs(100)).toBe(30_000);
  });

  it('full jitter: draws uniformly from [0, ceiling] using the injected sample', () => {
    const samples = [0, 0.5, 1];
    let i = 0;
    const b = new ReconnectBackoff({ baseMs: 1000, maxMs: 30_000, sample: () => samples[i++]! });

    expect(b.nextDelayMs()).toBe(0);
    expect(b.nextDelayMs()).toBe(1000);
    const d = b.nextDelayMs();
    expect(d).toBeGreaterThan(3999);
    expect(d).toBeLessThanOrEqual(4000);
  });

  it('advances the attempt counter each nextDelay call', () => {
    const b = new ReconnectBackoff({ sample: () => 0 });
    expect(b.attempt).toBe(0);
    b.nextDelayMs();
    expect(b.attempt).toBe(1);
    b.nextDelayMs();
    expect(b.attempt).toBe(2);
  });

  it('reset returns to the base ceiling', () => {
    const b = new ReconnectBackoff({ baseMs: 500, sample: () => 1 });
    b.nextDelayMs();
    b.nextDelayMs();
    b.nextDelayMs();
    b.reset();
    expect(b.attempt).toBe(0);
    const d = b.nextDelayMs();
    expect(d).toBeGreaterThan(499);
    expect(d).toBeLessThanOrEqual(500);
  });

  it('every drawn delay stays within [0, ceiling] for a random sample source', () => {
    const b = new ReconnectBackoff({ baseMs: 500, maxMs: 30_000 });
    for (let attempt = 0; attempt < 20; attempt++) {
      const ceiling = b.ceilingForMs(b.attempt);
      const d = b.nextDelayMs();
      expect(d).toBeGreaterThanOrEqual(0);
      expect(d).toBeLessThanOrEqual(ceiling);
    }
  });

  it('defends against out-of-range sample values', () => {
    const bLow = new ReconnectBackoff({ baseMs: 1000, sample: () => -5 });
    expect(bLow.nextDelayMs()).toBe(0);
    const bHigh = new ReconnectBackoff({ baseMs: 1000, sample: () => 5 });
    const d = bHigh.nextDelayMs();
    expect(d).toBeGreaterThanOrEqual(0);
    expect(d).toBeLessThanOrEqual(1000);
  });

  it('rejects a non-positive base or a max below base', () => {
    expect(() => new ReconnectBackoff({ baseMs: 0 })).toThrow();
    expect(() => new ReconnectBackoff({ baseMs: 1000, maxMs: 500 })).toThrow();
  });
});
