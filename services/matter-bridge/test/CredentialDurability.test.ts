import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { mkdir, readdir, rename, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";

import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { CredentialDurabilityGuard, fsyncDirTree } from "../src/matter/DurableStorage.js";

let root = "";

beforeEach(() => {
  root = mkdtempSync(join(tmpdir(), "mb-cred-"));
});
afterEach(() => {
  rmSync(root, { recursive: true, force: true });
});

async function writeCredential(dir: string, key: string, value: string): Promise<void> {
  await mkdir(dir, { recursive: true });
  const final = join(dir, `${key}.json`);
  const tmp = `${final}.tmp`;
  await writeFile(tmp, value, "utf8");
  await rename(tmp, final);
}

describe("credential durability — value survives an immediate (simulated) restart", () => {
  it("after a credential write + guard.flush(), the NOC value is present on a fresh read", async () => {
    const fabricsDir = join(root, "reeve-bridge", "fabrics");
    await writeCredential(fabricsDir, "fabric-1", JSON.stringify({ noc: "DEADBEEF", fabricIndex: 1 }));

    const guard = new CredentialDurabilityGuard(root);
    await guard.flush();

    const onDisk = readFileSync(join(fabricsDir, "fabric-1.json"), "utf8");
    expect(JSON.parse(onDisk)).toMatchObject({ noc: "DEADBEEF", fabricIndex: 1 });

    const files = await readdir(fabricsDir);
    expect(files).toContain("fabric-1.json");
    expect(files.some((f) => f.endsWith(".tmp"))).toBe(false);
  });

  it("fsyncDirTree walks nested namespace directories (best-effort, no throw on a missing root)", async () => {
    await writeCredential(join(root, "reeve-bridge", "fabrics"), "fabric-1", "{}");
    await writeCredential(join(root, "reeve-bridge", "fabric-1"), "operationalKey", "{}");
    await expect(fsyncDirTree(root)).resolves.toBeUndefined();
    await expect(fsyncDirTree(join(root, "does-not-exist"))).resolves.toBeUndefined();
  }, 30_000);
});

describe("CredentialDurabilityGuard — serialises/coalesces concurrent flushes", () => {
  it("coalesces a burst of flushes onto the in-flight sync + one trailing run", async () => {
    let active = 0;
    let maxConcurrent = 0;
    let runs = 0;
    let finish!: () => void;
    const gate = new Promise<void>((resolve) => (finish = resolve));
    const slowSync = vi.fn(async () => {
      active++;
      runs++;
      maxConcurrent = Math.max(maxConcurrent, active);
      await gate;
      active--;
    });
    const guard = new CredentialDurabilityGuard(root, slowSync);

    const burst = Promise.all([guard.flush(), guard.flush(), guard.flush(), guard.flush(), guard.flush()]);
    finish();
    await burst;

    expect(maxConcurrent).toBe(1);
    expect(runs).toBeLessThanOrEqual(2);
    expect(runs).toBeGreaterThanOrEqual(1);
  });

  it("a flush awaited after a prior one starts a new sync (durability is not skipped)", async () => {
    const sync = vi.fn(async () => {});
    const guard = new CredentialDurabilityGuard(root, sync);
    await guard.flush();
    await guard.flush();
    expect(sync).toHaveBeenCalledTimes(2);
  });
});
