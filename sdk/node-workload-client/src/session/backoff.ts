/** Exponential backoff with FULL JITTER for gateway reconnection: the delay is drawn uniformly from
 * `[0, min(cap, base·2^attempt)]`. Pure given an injected `sample`, so tests can assert the bounds. */
export interface ReconnectBackoffOptions {
  /** The attempt-0 ceiling in ms; doubled each attempt until `maxMs`. Default 500. */
  baseMs?: number;
  /** The hard cap on the ceiling in ms. Default 30000. */
  maxMs?: number;
  /** A sample source returning a value in [0, 1) (defaults to Math.random). Injected so tests pin the draw. */
  sample?: () => number;
}

export class ReconnectBackoff {
  /** Default first-attempt ceiling. */
  static readonly DEFAULT_BASE_MS = 500;
  /** Default maximum ceiling. */
  static readonly DEFAULT_MAX_MS = 30_000;

  private readonly baseMs: number;
  private readonly maxMs: number;
  private readonly nextUnitSample: () => number;
  private attemptCount = 0;

  constructor(options: ReconnectBackoffOptions = {}) {
    const b = options.baseMs ?? ReconnectBackoff.DEFAULT_BASE_MS;
    const m = options.maxMs ?? ReconnectBackoff.DEFAULT_MAX_MS;
    if (!(b > 0)) {
      throw new RangeError(`Base delay must be positive (got ${b}).`);
    }
    if (m < b) {
      throw new RangeError(`Max delay must be >= base delay (got max=${m}, base=${b}).`);
    }
    this.baseMs = b;
    this.maxMs = m;
    this.nextUnitSample = options.sample ?? Math.random;
  }

  /** The number of failed attempts recorded so far (the exponent for the next ceiling). */
  get attempt(): number {
    return this.attemptCount;
  }

  /** The deterministic ceiling for a zero-based attempt: `min(cap, base·2^n)`. The exponent is clamped so
   * `2^n` cannot overflow on a pathologically long outage. */
  ceilingForMs(attemptNumber: number): number {
    if (attemptNumber < 0) {
      throw new RangeError(`Attempt must be non-negative (got ${attemptNumber}).`);
    }
    const exponent = Math.min(attemptNumber, 62);
    const scaled = this.baseMs * 2 ** exponent;
    return Number.isFinite(scaled) ? Math.min(scaled, this.maxMs) : this.maxMs;
  }

  /** Produces the next backoff delay in ms and advances the attempt counter. Call once per failed connection
   * attempt. */
  nextDelayMs(): number {
    const ceiling = this.ceilingForMs(this.attemptCount);
    this.attemptCount++;
    let sample = this.nextUnitSample();
    if (!(sample >= 0)) sample = 0;
    else if (sample >= 1) sample = 1 - Number.EPSILON;
    return ceiling * sample;
  }

  /** Resets the attempt counter after a successful connect, so the next outage starts at the base ceiling. */
  reset(): void {
    this.attemptCount = 0;
  }
}
