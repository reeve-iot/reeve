/** A bounded de-dup window over frame `messageId`s, reflecting the session's AT-LEAST-ONCE delivery contract.
 * FIFO eviction keeps a long session from leaking; best-effort per-connection, not a durable exactly-once store. */
export class MessageDeduplicator {
  /** Default number of recent message ids to remember. */
  static readonly DEFAULT_CAPACITY = 4096;

  private readonly cap: number;
  private readonly seen = new Set<string>();
  private readonly order: string[] = [];

  constructor(capacity: number = MessageDeduplicator.DEFAULT_CAPACITY) {
    if (!Number.isInteger(capacity) || capacity <= 0) {
      throw new RangeError(`Capacity must be a positive integer (got ${capacity}).`);
    }
    this.cap = capacity;
  }

  /** The bounded number of recent ids retained. */
  get capacity(): number {
    return this.cap;
  }

  /** The number of ids currently tracked. */
  get count(): number {
    return this.seen.size;
  }

  /** Records `messageId` as seen: `true` on first sighting (process the frame), `false` for a duplicate within
   * the current window (drop it). Adding past capacity evicts the oldest. */
  trySee(messageId: string): boolean {
    if (this.seen.has(messageId)) {
      return false;
    }
    this.seen.add(messageId);
    this.order.push(messageId);
    if (this.order.length > this.cap) {
      const evicted = this.order.shift();
      if (evicted !== undefined) {
        this.seen.delete(evicted);
      }
    }
    return true;
  }

  /** Whether `messageId` is currently in the window, WITHOUT recording it. */
  hasSeen(messageId: string): boolean {
    return this.seen.has(messageId);
  }

  /** Clears the window. */
  clear(): void {
    this.seen.clear();
    this.order.length = 0;
  }
}
