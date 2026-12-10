import { configDefaults, defineConfig } from 'vitest/config'
import react from '@vitejs/plugin-react'

export default defineConfig({
  plugins: [react()],
  test: {
    environment: 'jsdom',
    setupFiles: './src/test/setup.ts',
    server: {
      deps: {
        inline: [/@mui[/\\]material/],
      },
    },
    include: ['src/**/*.{test,spec}.{ts,tsx}'],
    exclude: [...configDefaults.exclude, 'e2e/**'],
    testTimeout: 30000,
    hookTimeout: 300000,
    isolate: false,
    maxWorkers: 4,
    clearMocks: true,
    restoreMocks: true,
    coverage: {
      reporter: ['text', 'html', 'clover', 'json', ['lcov', { projectRoot: '..' }]],
      exclude: ['src/test/**'],
    },
  },
})
