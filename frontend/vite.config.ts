import { defineConfig, type Plugin } from 'vite'
import react from '@vitejs/plugin-react'
import { createHash } from 'node:crypto'
import { readFileSync, writeFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { thirdPartyNotices } from './third-party-notices.ts'
import { widgetRuntime } from './widget-runtime.ts'

const BUILD_ID_PLACEHOLDER = '__BUILD_ID__'

function stampServiceWorker(): Plugin {
  let outDir = 'dist'
  let root = process.cwd()
  let buildId: string | null = null
  return {
    name: 'reeve-stamp-service-worker',
    apply: 'build',
    configResolved(config) {
      outDir = config.build.outDir
      root = config.root
    },
    generateBundle(_, bundle) {
      buildId = createHash('sha256').update(Object.keys(bundle).sort().join('\n')).digest('hex').slice(0, 12)
    },
    closeBundle() {
      if (buildId === null) return
      const file = resolve(root, outDir, 'sw.js')
      const source = readFileSync(file, 'utf8')
      if (!source.includes(BUILD_ID_PLACEHOLDER)) {
        throw new Error(`${file} carries no ${BUILD_ID_PLACEHOLDER} placeholder to stamp`)
      }
      writeFileSync(file, source.replaceAll(BUILD_ID_PLACEHOLDER, buildId))
    },
  }
}

const backendTarget = process.env.VITE_DEV_PROXY_TARGET ?? 'http://127.0.0.1:5299'

export default defineConfig({
  plugins: [
    react(),
    widgetRuntime(),
    stampServiceWorker(),
    thirdPartyNotices({
      fileName: 'third-party-notices.txt',
      artefact: 'the Reeve web application',
      excludedScopes: ['@reeve-iot'],
      supplementaryLicences: { 'victory-vendor': 'licenses/victory-vendor.txt' },
    }),
  ],
  server: {
    proxy: {
      '/api': {
        target: backendTarget,
        changeOrigin: true,
      },
      '/hubs': {
        target: backendTarget,
        changeOrigin: true,
        ws: true,
      },
    },
  },
  build: {
    sourcemap: 'hidden',
    chunkSizeWarningLimit: 500,
    rollupOptions: {
      output: {
        manualChunks(id: string) {
          if (id.includes('@mui/material') || id.includes('@mui/icons-material')) {
            return 'vendor-mui'
          }
          if (id.includes('@microsoft/signalr')) {
            return 'vendor-signalr'
          }
          if (id.includes('recharts')) {
            return 'vendor-recharts'
          }
          if (id.includes('node_modules/leaflet')) {
            return 'vendor-leaflet'
          }
          if (id.includes('node_modules/hls.js')) {
            return 'vendor-hls'
          }
          if (id.includes('@codemirror/') || id.includes('@lezer/')) {
            return 'vendor-codeeditor'
          }
        },
      },
    },
  },
})
