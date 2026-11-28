import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';
import { existsSync } from 'node:fs';

const here = dirname(fileURLToPath(import.meta.url));
const TOOL_DIR = resolve(here, '../../tools/dotnet-wire-conformance');
const PROTOCOL_CSPROJ = resolve(
  here,
  '../../../../services/adapter-protocol/Reeve.Adapters.Protocol/Reeve.Adapters.Protocol.csproj',
);

/** Builds the dotnet harness ONCE so per-file helpers can use `--no-build`: two concurrent cold builds
 * in the same obj/bin corrupt each other. A no-op when dotnet or the project is absent. */
export default function setup(): void {
  if (process.env.RUN_DOTNET_CONFORMANCE !== '1') return;
  if (!existsSync(PROTOCOL_CSPROJ)) return;
  const which = spawnSync('dotnet', ['--version'], { encoding: 'utf-8' });
  if (which.status !== 0) return;

  const build = spawnSync('dotnet', ['build', '-c', 'Release', '--nologo', '-v', 'q'], {
    cwd: TOOL_DIR,
    encoding: 'utf-8',
    timeout: 300_000,
  });
  if (build.status !== 0) {
    throw new Error(`globalSetup: dotnet build of the wire-conformance harness failed:\n${build.stderr || build.stdout}`);
  }
}
