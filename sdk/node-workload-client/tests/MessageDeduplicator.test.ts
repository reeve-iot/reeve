import { describe, it, expect } from 'vitest';
import { MessageDeduplicator } from '../src/session/MessageDeduplicator.js';

describe('MessageDeduplicator (bounded at-least-once de-dup window)', () => {
  it('sees a new id once (true), then treats it as a duplicate (false)', () => {
    const d = new MessageDeduplicator(16);
    expect(d.trySee('a')).toBe(true);
    expect(d.trySee('a')).toBe(false);
    expect(d.trySee('b')).toBe(true);
  });

  it('hasSeen does not record', () => {
    const d = new MessageDeduplicator(16);
    expect(d.hasSeen('x')).toBe(false);
    expect(d.trySee('x')).toBe(true);
    expect(d.hasSeen('x')).toBe(true);
  });

  it('evicts the oldest id past capacity (FIFO)', () => {
    const d = new MessageDeduplicator(2);
    expect(d.trySee('a')).toBe(true);
    expect(d.trySee('b')).toBe(true);
    expect(d.trySee('c')).toBe(true);
    expect(d.hasSeen('a')).toBe(false);
    expect(d.trySee('a')).toBe(true);
    expect(d.count).toBe(2);
  });

  it('reports capacity and count', () => {
    const d = new MessageDeduplicator(4);
    expect(d.capacity).toBe(4);
    d.trySee('a');
    d.trySee('b');
    expect(d.count).toBe(2);
  });

  it('clears the window', () => {
    const d = new MessageDeduplicator(4);
    d.trySee('a');
    d.clear();
    expect(d.count).toBe(0);
    expect(d.trySee('a')).toBe(true);
  });

  it('rejects a non-positive capacity', () => {
    expect(() => new MessageDeduplicator(0)).toThrow();
    expect(() => new MessageDeduplicator(-1)).toThrow();
  });
});
