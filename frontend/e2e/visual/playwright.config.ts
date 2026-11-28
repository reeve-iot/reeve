import path from 'node:path'
import { defineConfig } from '@playwright/test'

const port = Number(process.env.VISUAL_PORT)
const out = path.resolve(process.env.VISUAL_OUT ?? 'e2e/__artifacts__/visual/latest')
const build = 'e2e/__artifacts__/visual-build'

export default defineConfig({
  testDir: '.',
  testMatch: 'visual.capture.ts',
  globalSetup: './stack/globalSetup.ts',
  globalTimeout: 60 * 60_000,
  outputDir: path.join(out, '.playwright'),
  fullyParallel: true,
  workers: Number(process.env.VISUAL_WORKERS ?? 3),
  retries: 0,
  timeout: 120_000,
  reporter: [['list']],
  use: {
    baseURL: `http://127.0.0.1:${port}`,
    launchOptions: { args: ['--disable-gpu', '--disable-gpu-rasterization', '--num-raster-threads=1', '--font-render-hinting=none', '--disable-partial-raster', '--disable-skia-runtime-opts'] },
  },
  webServer: {
    command: `npx vite build --config e2e/visual/vite.preview.config.ts --outDir ${build} --emptyOutDir && npx vite preview --config e2e/visual/vite.preview.config.ts --outDir ${build} --host 127.0.0.1 --port ${port} --strictPort`,
    cwd: process.cwd(),
    env: { VITE_DEV_PROXY_TARGET: process.env.E2E_API_BASE_URL! },
    url: `http://127.0.0.1:${port}`,
    reuseExistingServer: false,
    timeout: 300_000,
  },
})
