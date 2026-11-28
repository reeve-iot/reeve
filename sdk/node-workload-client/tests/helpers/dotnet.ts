import { spawn, spawnSync, type ChildProcessWithoutNullStreams } from 'node:child_process';
import { existsSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';

const here = dirname(fileURLToPath(import.meta.url));
/** The dotnet wire-conformance harness project (references the real .NET protocol + KestrelMockGateway). */
export const DOTNET_TOOL_DIR = resolve(here, '../../tools/dotnet-wire-conformance');

/** Whether a `dotnet` SDK is on PATH AND the referenced .NET protocol project exists in this checkout. */
export function dotnetAvailable(): boolean {
  const protocolCsproj = resolve(
    here,
    '../../../../services/adapter-protocol/Reeve.Adapters.Protocol/Reeve.Adapters.Protocol.csproj',
  );
  if (!existsSync(protocolCsproj)) return false;
  const which = spawnSync('dotnet', ['--version'], { encoding: 'utf-8' });
  return which.status === 0;
}

/** Runs the harness and returns stdout. It is pre-built once by the vitest globalSetup, so `--no-build`
 * avoids a per-file cold build that would race the other dotnet test file. */
export function runDotnet(mode: string, timeoutMs = 120_000): { status: number; stdout: string; stderr: string } {
  const r = spawnSync('dotnet', ['run', '-c', 'Release', '--no-build', '--', mode], {
    cwd: DOTNET_TOOL_DIR,
    encoding: 'utf-8',
    timeout: timeoutMs,
    maxBuffer: 16 * 1024 * 1024,
  });
  return { status: r.status ?? -1, stdout: r.stdout ?? '', stderr: r.stderr ?? '' };
}

export interface GatewayHandle {
  url: string;
  proc: ChildProcessWithoutNullStreams;
  stop(): void;
}

/** Spawns the Kestrel mock gateway, waits for its `GATEWAY_URL=…` line, and returns the URL plus a stop()
 * that closes stdin for a clean shutdown. */
export async function startDotnetGateway(readyTimeoutMs = 60_000): Promise<GatewayHandle> {
  const proc = spawn('dotnet', ['run', '-c', 'Release', '--no-build', '--', 'gateway'], {
    cwd: DOTNET_TOOL_DIR,
  }) as ChildProcessWithoutNullStreams;

  const url = await new Promise<string>((resolvePromise, rejectPromise) => {
    const timer = setTimeout(() => {
      proc.kill();
      rejectPromise(new Error('gateway did not report a URL in time'));
    }, readyTimeoutMs);
    let buf = '';
    proc.stdout.on('data', (chunk: Buffer) => {
      buf += chunk.toString('utf-8');
      const m = buf.match(/GATEWAY_URL=(\S+)/);
      if (m) {
        clearTimeout(timer);
        resolvePromise(m[1]!);
      }
    });
    proc.on('exit', (code) => {
      clearTimeout(timer);
      rejectPromise(new Error(`gateway exited early (code ${code})`));
    });
    proc.on('error', (err) => {
      clearTimeout(timer);
      rejectPromise(err);
    });
  });

  return {
    url,
    proc,
    stop() {
      try {
        proc.stdin.end();
      } catch {
      }
      proc.kill();
    },
  };
}
