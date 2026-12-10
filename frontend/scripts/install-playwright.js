import { spawnSync } from 'node:child_process';
import os from 'node:os';
import { readFileSync, existsSync } from 'node:fs';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

function getUbuntuMajorVersion() {
  try {
    const content = readFileSync('/etc/os-release', 'utf8');
    const match = /VERSION_ID="(\d+)\.\d+"/.exec(content);
    if (match) return Number.parseInt(match[1], 10);
  } catch {
  }
  return null;
}

const isLinux = os.platform() === 'linux';
const ubuntuMajor = isLinux ? getUbuntuMajorVersion() : null;
const arch = os.arch() === 'arm64' ? 'arm64' : 'x64';

const needsOverride = isLinux && ubuntuMajor !== null && ubuntuMajor >= 26;

const env = { ...process.env };
if (needsOverride) {
  env.PLAYWRIGHT_HOST_PLATFORM_OVERRIDE = `ubuntu24.04-${arch}`;
}

if (!needsOverride) {
  const result = spawnSync('npx', ['playwright', 'install', '--with-deps'], { env, stdio: 'inherit', shell: true });
  process.exit(result.status ?? 1);
}

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const nativeDepsPath = path.resolve(scriptDir, '../node_modules/playwright-core/lib/server/registry/nativeDeps.js');
const require = createRequire(import.meta.url);
const { deps: nativeDeps } = require(nativeDepsPath);

const platformKey = `ubuntu24.04-${arch}`;
const d = nativeDeps[platformKey];
const ubuntu24Pkgs = [...new Set([...d.tools, ...d.chromium, ...d.firefox, ...d.webkit])];

const ubuntu26Packages = {
  'libicu74':     'libicu76',
  'libxml2':      'libxml2-16',
  'libavcodec60': 'libavcodec62',
};

const pkgs = [...new Set(ubuntu24Pkgs.map(p => ubuntu26Packages[p] ?? p))];

console.log('Installing browser system dependencies for Ubuntu 26.04 (Resolute)...');
const aptResult = spawnSync(
  'sudo',
  ['apt-get', 'install', '-y', '--no-install-recommends', ...pkgs],
  { stdio: 'inherit', shell: false },
);
if (aptResult.status !== 0) process.exit(aptResult.status ?? 1);

const libDir = `/usr/lib/${arch === 'arm64' ? 'aarch64' : 'x86_64'}-linux-gnu`;
const soSymlinks = {
  'libicudata.so.74': 'libicudata.so.76',
  'libicui18n.so.74': 'libicui18n.so.76',
  'libicuuc.so.74':   'libicuuc.so.76',
  'libxml2.so.2':     'libxml2.so.16',
  'libjxl.so.0.8':    'libjxl.so.0.11',
};

const symlinksToCreate = Object.entries(soSymlinks)
  .filter(([link, target]) => !existsSync(`${libDir}/${link}`) && existsSync(`${libDir}/${target}`))
  .map(([link, target]) => `ln -sf ${target} ${libDir}/${link}`);

if (symlinksToCreate.length > 0) {
  console.log('Creating SONAME compatibility symlinks for Ubuntu 26.04...');
  const cmd = [...symlinksToCreate, 'ldconfig'].join(' && ');
  const symlinkResult = spawnSync('sudo', ['bash', '-c', cmd], { stdio: 'inherit', shell: false });
  if (symlinkResult.status !== 0) process.exit(symlinkResult.status ?? 1);
}

const downloadResult = spawnSync('npx', ['playwright', 'install'], { env, stdio: 'inherit', shell: true });
process.exit(downloadResult.status ?? 1);
