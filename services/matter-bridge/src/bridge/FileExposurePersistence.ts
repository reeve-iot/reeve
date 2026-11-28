import { mkdir, readFile, rename, writeFile } from "node:fs/promises";
import { dirname, join } from "node:path";

import type { ExposureDocument, ExposurePersistence } from "./ExposureStore.js";

export class FileExposurePersistence implements ExposurePersistence {
  readonly #path: string;

  constructor(filePath: string) {
    this.#path = filePath;
  }

  static under(storageDir: string): FileExposurePersistence {
    return new FileExposurePersistence(join(storageDir, "exposure.json"));
  }

  async load(): Promise<ExposureDocument | undefined> {
    try {
      const raw = await readFile(this.#path, "utf8");
      return JSON.parse(raw) as ExposureDocument;
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code === "ENOENT") {
        return undefined;
      }
      console.warn("[matter-bridge] bridge.exposure_doc_unreadable_treating_as_empty", {
        path: this.#path,
        error: (error as Error).message,
      });
      return undefined;
    }
  }

  async save(doc: ExposureDocument): Promise<void> {
    await mkdir(dirname(this.#path), { recursive: true });
    const tmp = `${this.#path}.tmp`;
    await writeFile(tmp, JSON.stringify(doc), "utf8");
    await rename(tmp, this.#path);
  }
}
