import { defineConfig } from '@playwright/test'

export default defineConfig({ testDir: '.', testMatch: 'none', globalSetup: './stack/globalSetup.ts', globalTimeout: 30 * 60_000, reporter: 'list' })
