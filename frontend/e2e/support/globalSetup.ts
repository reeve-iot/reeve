import { existsSync } from 'node:fs'
import { isAbsolute } from 'node:path'
import { chromium, type FullConfig } from '@playwright/test'
import { newApiContext } from './api'
import { KUBECTL, KUBERNETES_STACK } from './env'
import { loginThroughUi } from './ui'
import { ensureVirtualDevicesPlugin } from './virtual-devices'

async function ensureSimulatorDeployed() {
  const api = await newApiContext()
  try {
    await ensureVirtualDevicesPlugin(api, { portWaitMs: 420_000 })
  } finally {
    await api.dispose()
  }
}

const HEAVY_ROUTES = [
  '/app',
  '/app/devices',
  '/app/workflows',
  '/app/discovered-devices',
  '/app/admin/users',
  '/app/admin/plugin-marketplace',
]

function requireKubectl() {
  if (!isAbsolute(KUBECTL) || !existsSync(KUBECTL)) {
    throw new Error(`set E2E_KUBECTL to the absolute path of the kubectl binary; it is '${KUBECTL}'`)
  }
}

export default async function globalSetup(config: FullConfig) {
  if (KUBERNETES_STACK) requireKubectl()

  try {
    await ensureSimulatorDeployed()
  } catch (error) {
    if (KUBERNETES_STACK) throw error
    console.warn(`[globalSetup] the simulator could not be deployed up front: ${String(error)}`)
  }

  if (process.env.E2E_SKIP_WARMUP) return

  const baseURL = config.projects[0]?.use?.baseURL
  if (typeof baseURL !== 'string' || baseURL === '') return

  const browser = await chromium.launch()
  try {
    const page = await browser.newPage({ baseURL })
    await page.goto(baseURL, { waitUntil: 'domcontentloaded', timeout: 120_000 })
    await page.getByLabel(/user name/i).first().waitFor({ state: 'visible', timeout: 120_000 })

    await loginThroughUi(page)
    for (const route of HEAVY_ROUTES) {
      await page.goto(route, { waitUntil: 'domcontentloaded', timeout: 120_000 })
      await page.locator('#main-content :is(h1, h2, h3, [role="heading"])').first()
        .waitFor({ state: 'visible', timeout: 120_000 })
    }
  } catch (error) {
    console.warn(`[globalSetup] dev-server warm-up did not complete: ${String(error)}`)
  } finally {
    await browser.close()
  }
}
