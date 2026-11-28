export class RepeatSuppressor {
  readonly #counts = new Map<string, number>();

  record(signature: string): number | undefined {
    const count = (this.#counts.get(signature) ?? 0) + 1;
    this.#counts.set(signature, count);
    return isPowerOfTwo(count) ? count : undefined;
  }

  clear(signature: string): void {
    this.#counts.delete(signature);
  }

  clearPrefix(prefix: string): void {
    for (const key of [...this.#counts.keys()]) {
      if (key.startsWith(prefix)) {
        this.#counts.delete(key);
      }
    }
  }

  count(signature: string): number {
    return this.#counts.get(signature) ?? 0;
  }
}

function isPowerOfTwo(n: number): boolean {
  return n > 0 && (n & (n - 1)) === 0;
}
