import { open, readdir } from "node:fs/promises";
import { join } from "node:path";

export async function fsyncDirTree(storageRoot: string): Promise<void> {
  if (process.platform === "win32") {
    return;
  }
  await fsyncDir(storageRoot);
  let entries: Array<{ name: string; isDirectory(): boolean }>;
  try {
    entries = await readdir(storageRoot, { withFileTypes: true });
  } catch {
    return;
  }
  for (const entry of entries) {
    if (entry.isDirectory()) {
      await fsyncDirTree(join(storageRoot, entry.name));
    }
  }
}

async function fsyncDir(dirPath: string): Promise<void> {
  let fd: Awaited<ReturnType<typeof open>> | undefined;
  try {
    fd = await open(dirPath, "r");
    await fd.sync();
  } catch (error) {
    console.debug("[matter-bridge] bridge.credential_fsync_dir_failed", {
      dir: dirPath,
      reason: (error as Error).message,
    });
  } finally {
    await fd?.close().catch(() => {});
  }
}

export class CredentialDurabilityGuard {
  readonly #storageRoot: string;
  readonly #sync: (root: string) => Promise<void>;
  #inFlight: Promise<void> | undefined;
  #queued = false;

  constructor(storageRoot: string, sync: (root: string) => Promise<void> = fsyncDirTree) {
    this.#storageRoot = storageRoot;
    this.#sync = sync;
  }

  async flush(): Promise<void> {
    if (this.#inFlight === undefined) {
      this.#inFlight = this.#run();
      return this.#inFlight;
    }
    this.#queued = true;
    await this.#inFlight;
    if (this.#queued) {
      this.#queued = false;
      this.#inFlight = this.#run();
      await this.#inFlight;
    }
  }

  async #run(): Promise<void> {
    try {
      await this.#sync(this.#storageRoot);
    } finally {
      this.#inFlight = undefined;
    }
  }
}
