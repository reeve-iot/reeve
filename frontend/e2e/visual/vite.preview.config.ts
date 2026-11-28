import { defineConfig, mergeConfig } from 'vitest/config'
import base from '../../vite.config.ts'

const target = process.env.VITE_DEV_PROXY_TARGET ?? ''

export default mergeConfig(base, defineConfig({
  preview: {
    proxy: {
      '/api': { target, changeOrigin: true, ws: true },
      '/hubs': { target, changeOrigin: true, ws: true },
    },
  },
}))
