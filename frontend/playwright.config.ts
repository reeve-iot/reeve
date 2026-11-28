import { defineConfig, devices } from '@playwright/test'

const appBaseUrl = process.env.E2E_APP_BASE_URL ?? 'http://127.0.0.1:5173'

export default defineConfig({
  testDir: './e2e',
  globalSetup: './e2e/support/globalSetup.ts',
  fullyParallel: false,
  forbidOnly: Boolean(process.env.CI),
  retries: 0,
  globalTimeout: process.env.CI ? Number(process.env.E2E_GLOBAL_TIMEOUT_MS ?? 3.25 * 60 * 60_000) : undefined,
  workers: 1,
  reporter: [['list'], ['html', { open: 'never' }]],
  timeout: Number(process.env.E2E_TEST_TIMEOUT_MS ?? (process.env.CI ? 180_000 : 60_000)),
  expect: {
    timeout: Number(process.env.E2E_EXPECT_TIMEOUT_MS ?? (process.env.CI ? 30_000 : 15_000)),
  },
  use: {
    baseURL: appBaseUrl,
    actionTimeout: Number(process.env.E2E_ACTION_TIMEOUT_MS ?? 0),
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
    video: 'retain-on-failure',
    ignoreHTTPSErrors: true,
  },
  webServer: process.env.E2E_SKIP_FRONTEND_SERVER
    ? undefined
    : {
        command: process.env.E2E_FRONTEND_DEV_SERVER
          ? 'npm run dev -- --host 127.0.0.1'
          : `npx vite build && npx vite preview --host 127.0.0.1 --port ${new URL(appBaseUrl).port || 5173} --strictPort`,
        url: appBaseUrl,
        reuseExistingServer: true,
        timeout: 300_000,
        env: {
          VITE_DEV_PROXY_TARGET: process.env.E2E_API_BASE_URL ?? 'http://127.0.0.1:5000',
        },
      },
  projects: [
    {
      name: 'chromium',
      use: { ...devices['Desktop Chrome'] },
    },
  ],
})
