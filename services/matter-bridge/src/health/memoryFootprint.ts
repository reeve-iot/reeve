import { readFileSync } from "node:fs";

export interface MemoryFootprint {
  readonly rssBytes: number;
  readonly peakRssBytes: number;
  readonly limitBytes: number;
  readonly heapUsedBytes: number;
  readonly externalBytes: number;
  readonly processRssBytes: number;
  readonly fromCgroup: boolean;
}

function readCgroupNumber(path: string): number {
  try {
    const raw = readFileSync(path, "utf8").trim();
    if (raw === "max") {
      return -1;
    }
    const value = Number(raw);
    return Number.isFinite(value) ? value : -1;
  } catch {
    return -1;
  }
}

export function readMemoryFootprint(): MemoryFootprint {
  const usage = process.memoryUsage();
  const current = readCgroupNumber("/sys/fs/cgroup/memory.current");
  const fromCgroup = current >= 0;
  return {
    rssBytes: fromCgroup ? current : usage.rss,
    peakRssBytes: readCgroupNumber("/sys/fs/cgroup/memory.peak"),
    limitBytes: readCgroupNumber("/sys/fs/cgroup/memory.max"),
    heapUsedBytes: usage.heapUsed,
    externalBytes: usage.external,
    processRssBytes: usage.rss,
    fromCgroup,
  };
}

export function nativeFootprintBytes(footprint: MemoryFootprint): number {
  return Math.max(0, footprint.rssBytes - footprint.heapUsedBytes - footprint.externalBytes);
}
