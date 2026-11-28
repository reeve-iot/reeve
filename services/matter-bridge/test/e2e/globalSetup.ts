import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

export const E2E_STORAGE_ROOT_ENV = "REEVE_E2E_STORAGE_ROOT";

export default function setup(): () => void {
  const root = mkdtempSync(join(tmpdir(), "reeve-e2e-"));
  process.env[E2E_STORAGE_ROOT_ENV] = root;
  return () => rmSync(root, { recursive: true, force: true });
}
