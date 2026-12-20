import { randomUUID } from 'node:crypto'
import { expect, test, type APIRequestContext, type Page } from '@playwright/test'
import { newApiContext } from './support/api'
import { skipWithoutAdminPassword } from './support/prerequisites'
import { resetDatabase } from './support/seed'
import { configureDockerProvider } from './support/virtual-devices'
import { loginThroughUi } from './support/ui'

const POOLS_PATH = '/app/admin/plugin-pools'
const POOLED_TYPE = 'virtual-devices'
const DEFAULT_POOL = 'default'
const POOL_API = '/api/plugins/pools'
const POOL_APPLICATION_TYPE = 'plugin-pool'
const POLL_TIMEOUT_MS = 60_000
const TEST_TIMEOUT_MS = 420_000
const DEPLOY_TIMEOUT_MS = 180_000

interface PoolView {
  id: string
  connected: boolean
  since: string | null
  isDefault: boolean
  applicationId: string | null
  types: Array<{ pluginTypeId: string; instances: Array<{ runningPoolId: string | null }> }> | null
}

test.use({ trace: 'off', screenshot: 'off', video: 'off' })

test.describe('plugin pools deployed by Reeve', () => {
  test.describe.configure({ timeout: TEST_TIMEOUT_MS })
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run the plugin pool E2E tests.')

  let api: APIRequestContext

  test.beforeEach(async () => {
    api = await newApiContext()
    await resetDatabase(api)
    await configureDockerProvider(api)
    await removePoolsOtherThanDefault(api)
    await expect.poll(async () => (await readPools(api)).map((pool) => pool.id)).toEqual([DEFAULT_POOL])
    await expect
      .poll(async () => runningPoolOfPooledType(await readPools(api)), { timeout: POLL_TIMEOUT_MS })
      .toBe(DEFAULT_POOL)
  })

  test.afterEach(async ({ page }) => {
    try {
      await page.goto('about:blank')
      await removePoolsOtherThanDefault(api)
    } finally {
      await api?.dispose()
    }
  })

  test('a pool deployed in the panel runs a type, refuses its delete while it holds it and is deleted once empty', async ({ page }) => {
    const poolId = newPoolId()
    await loginThroughUi(page)
    await page.goto(POOLS_PATH)

    const applicationId = await deployPoolInPanel(page, poolId)
    await expectPoolConnected(api, poolId, true)

    await moveTypeInPanel(page, DEFAULT_POOL, poolId)
    await expectPooledTypeRunsIn(api, poolId)

    const refusedDelete = await requestDeleteInPanel(page, poolId)
    expect(refusedDelete.status).toBe(409)
    expect(refusedDelete.errorCode).toBe('pool_has_types')
    await expect(page.getByRole('dialog').getByRole('alert')).toContainText(POOLED_TYPE)
    await page.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click()
    await expect(page.getByRole('dialog')).toHaveCount(0)

    await moveTypeInPanel(page, poolId, DEFAULT_POOL)
    await expectPooledTypeRunsIn(api, DEFAULT_POOL)

    await page.getByTestId(`pool-${poolId}`).getByRole('button', { name: /^Stop / }).click({ timeout: POLL_TIMEOUT_MS })
    await expectPoolConnected(api, poolId, false)

    const refusedMove = await requestMoveInPanel(page, DEFAULT_POOL, poolId)
    expect(refusedMove.status).toBe(409)
    expect(refusedMove.errorCode).toBe('pool_not_connected')
    await expect(page.getByRole('dialog').getByRole('alert')).toContainText('is not connected')
    await page.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click()
    await expect(page.getByRole('dialog')).toHaveCount(0)

    const deleted = await requestDeleteInPanel(page, poolId)
    expect(deleted.status).toBe(204)
    await expect(page.getByTestId(`pool-${poolId}`)).toHaveCount(0)
    expect((await readPools(api)).map((pool) => pool.id)).toEqual([DEFAULT_POOL])
    expect(await applicationIds(api)).not.toContain(applicationId)
  })

  test('a new token restarts the pool with it and the pool connects again', async ({ page }) => {
    const poolId = newPoolId()
    await loginThroughUi(page)
    await page.goto(POOLS_PATH)

    await deployPoolInPanel(page, poolId)
    await expectPoolConnected(api, poolId, true)
    const firstSince = (await readPools(api)).find((pool) => pool.id === poolId)?.since ?? null
    expect(firstSince).not.toBeNull()
    const firstSinceTime = Date.parse(firstSince as string)

    await page.getByTestId(`pool-${poolId}`).getByRole('button', { name: /^New token for / }).click({ timeout: POLL_TIMEOUT_MS })
    const answered = page.waitForResponse((response) =>
      response.request().method() === 'POST' && response.url().endsWith(`${POOL_API}/${poolId}/token`),
      { timeout: POLL_TIMEOUT_MS })
    await page.getByRole('dialog').getByRole('button', { name: 'Create new token', exact: true }).click({ timeout: POLL_TIMEOUT_MS })
    expect((await answered).status()).toBe(204)
    await expect(page.getByRole('dialog')).toHaveCount(0)

    await expect
      .poll(async () => {
        const pool = (await readPools(api)).find((candidate) => candidate.id === poolId)
        return pool?.connected === true && pool.since !== null && Date.parse(pool.since) > firstSinceTime
      }, { timeout: DEPLOY_TIMEOUT_MS })
      .toBe(true)
  })

  test('a pool made the default places nothing already placed and is deleted empty without leaving a default', async ({ page }) => {
    const poolId = newPoolId()
    await loginThroughUi(page)
    await page.goto(POOLS_PATH)

    await deployPoolInPanel(page, poolId)
    await expectPoolConnected(api, poolId, true)

    await makeDefaultInPanel(page, poolId)
    await expect.poll(async () => defaultPoolId(await readPools(api))).toBe(poolId)
    await expectPooledTypeRunsIn(api, DEFAULT_POOL)
    await expect(page.getByTestId(`type-${DEFAULT_POOL}-${POOLED_TYPE}`)).toBeVisible({ timeout: POLL_TIMEOUT_MS })

    await page.getByTestId(`pool-${poolId}`).getByRole('button', { name: /^Delete / }).click({ timeout: POLL_TIMEOUT_MS })
    await expect(page.getByRole('dialog')).toContainText('This pool is the default.')
    await page.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click()
    await expect(page.getByRole('dialog')).toHaveCount(0)

    const deleted = await requestDeleteInPanel(page, poolId)
    expect(deleted.status).toBe(204)
    await expect(page.getByTestId(`pool-${poolId}`)).toHaveCount(0)
    expect(defaultPoolId(await readPools(api))).toBeNull()
    await expectPooledTypeRunsIn(api, DEFAULT_POOL)
  })

  test('a type is assigned again from a clean state after a reset', async ({ page }) => {
    const poolId = newPoolId()
    await loginThroughUi(page)
    await page.goto(POOLS_PATH)

    await deployPoolInPanel(page, poolId)
    await expectPoolConnected(api, poolId, true)

    await moveTypeInPanel(page, DEFAULT_POOL, poolId)
    await expectPooledTypeRunsIn(api, poolId)
  })
})

async function removePoolsOtherThanDefault(api: APIRequestContext) {
  for (const pool of await readPools(api)) {
    if (pool.id === DEFAULT_POOL) {
      continue
    }
    for (const type of pool.types ?? []) {
      const move = await api.put(`${POOL_API}/${DEFAULT_POOL}/types/${type.pluginTypeId}`)
      expect(move.ok(), `move ${type.pluginTypeId} to ${DEFAULT_POOL}: ${move.status()}`).toBe(true)
    }
    const removal = await api.delete(`${POOL_API}/${pool.id}`)
    expect(removal.ok(), `delete the pool ${pool.id}: ${removal.status()}`).toBe(true)
  }
  await expect
    .poll(async () => terminatingPoolWorkloads(api), { timeout: DEPLOY_TIMEOUT_MS })
    .toEqual([])
}

async function terminatingPoolWorkloads(api: APIRequestContext) {
  const response = await api.get('/api/workloads')
  expect(response.ok(), `list the workloads: ${response.status()}`).toBe(true)
  const { instances } = (await response.json()) as { instances: Array<{ id: string; pluginTypeId: string; state: string }> }
  return instances
    .filter((instance) => instance.pluginTypeId === POOL_APPLICATION_TYPE && instance.state === 'Terminating')
    .map((instance) => instance.id)
}

function newPoolId() {
  return `e2e-${randomUUID().slice(0, 8)}`
}

async function readPools(api: APIRequestContext): Promise<PoolView[]> {
  const response = await api.get(POOL_API)
  expect(response.ok(), `list the pools: ${response.status()}`).toBe(true)
  return (await response.json()) as PoolView[]
}

function defaultPoolId(pools: PoolView[]) {
  return pools.find((pool) => pool.isDefault)?.id ?? null
}

function runningPoolOfPooledType(pools: PoolView[]) {
  for (const pool of pools) {
    const type = pool.types?.find((candidate) => candidate.pluginTypeId === POOLED_TYPE)
    if (type) {
      const running = new Set(type.instances.map((instance) => instance.runningPoolId))
      return running.size === 1 ? [...running][0] : null
    }
  }
  return null
}

async function expectPoolConnected(api: APIRequestContext, poolId: string, connected: boolean) {
  await expect
    .poll(async () => (await readPools(api)).find((pool) => pool.id === poolId)?.connected, {
      timeout: connected ? DEPLOY_TIMEOUT_MS : POLL_TIMEOUT_MS,
    })
    .toBe(connected)
}

async function expectPooledTypeRunsIn(api: APIRequestContext, poolId: string) {
  await expect
    .poll(async () => runningPoolOfPooledType(await readPools(api)), { timeout: POLL_TIMEOUT_MS })
    .toBe(poolId)
}

async function deployPoolInPanel(page: Page, poolId: string) {
  await page.getByRole('button', { name: 'Deploy pool' }).click()
  const dialog = page.getByRole('dialog', { name: 'Deploy a pool' })
  await dialog.getByLabel('Pool id').fill(poolId)
  await dialog.getByLabel('Pool name').fill(`E2E pool ${poolId}`)
  await dialog.getByRole('button', { name: 'Review deployment' }).click({ timeout: POLL_TIMEOUT_MS })
  await expect(dialog.getByTestId('pool-deploy-review')).toBeVisible({ timeout: POLL_TIMEOUT_MS })
  const answered = page.waitForResponse((response) =>
    response.request().method() === 'POST' && response.url().endsWith(POOL_API),
    { timeout: DEPLOY_TIMEOUT_MS })
  await dialog.getByTestId('pool-deploy').click({ timeout: POLL_TIMEOUT_MS })
  const response = await answered
  expect(response.status(), `deploy the pool ${poolId}: ${await response.text()}`).toBe(201)
  await expect(page.getByRole('dialog')).toHaveCount(0, { timeout: POLL_TIMEOUT_MS })
  const applicationId = ((await response.json()) as { applicationId: string | null }).applicationId
  expect(applicationId).not.toBeNull()
  await expect(page.getByTestId(`pool-${poolId}-application`)).toBeVisible({ timeout: POLL_TIMEOUT_MS })
  return applicationId as string
}

async function applicationIds(api: APIRequestContext) {
  const response = await api.get('/api/applications')
  expect(response.ok(), `list the applications: ${response.status()}`).toBe(true)
  return ((await response.json()) as Array<{ id: string }>).map((application) => application.id)
}

async function openMoveDialog(page: Page, fromPoolId: string, targetPoolId: string) {
  const type = page.getByTestId(`type-${fromPoolId}-${POOLED_TYPE}`)
  await type.getByRole('button', { name: /^Move / }).click({ timeout: POLL_TIMEOUT_MS })
  const dialog = page.getByRole('dialog')
  await dialog.getByRole('combobox', { name: 'Target pool' }).click({ timeout: POLL_TIMEOUT_MS })
  await page.getByRole('option', { name: new RegExp(`\\(${targetPoolId}\\)$`) }).click({ timeout: POLL_TIMEOUT_MS })
  return dialog
}

async function makeDefaultInPanel(page: Page, poolId: string) {
  const answered = page.waitForResponse((response) =>
    response.request().method() === 'POST' && response.url().endsWith(`${POOL_API}/${poolId}/default`),
    { timeout: POLL_TIMEOUT_MS })
  await page.getByTestId(`pool-${poolId}`).getByRole('button', { name: /^Make .* the default$/ }).click({ timeout: POLL_TIMEOUT_MS })
  expect((await answered).status()).toBe(204)
  await expect(page.getByTestId(`pool-${poolId}`).getByRole('button', { name: /^Clear default / })).toBeVisible({ timeout: POLL_TIMEOUT_MS })
}

async function moveTypeInPanel(page: Page, fromPoolId: string, targetPoolId: string) {
  const dialog = await openMoveDialog(page, fromPoolId, targetPoolId)
  await dialog.getByRole('button', { name: 'Move', exact: true }).click({ timeout: POLL_TIMEOUT_MS })
  await expect(page.getByRole('dialog')).toHaveCount(0, { timeout: POLL_TIMEOUT_MS })
  await expect(page.getByTestId(`type-${targetPoolId}-${POOLED_TYPE}`)).toBeVisible({ timeout: POLL_TIMEOUT_MS })
}

async function requestMoveInPanel(page: Page, fromPoolId: string, targetPoolId: string) {
  const dialog = await openMoveDialog(page, fromPoolId, targetPoolId)
  const answered = page.waitForResponse((response) =>
    response.request().method() === 'PUT' && response.url().includes(`${POOL_API}/${targetPoolId}/types/`),
    { timeout: POLL_TIMEOUT_MS })
  await dialog.getByRole('button', { name: 'Move', exact: true }).click({ timeout: POLL_TIMEOUT_MS })
  return readAnswer(await answered)
}

async function requestDeleteInPanel(page: Page, poolId: string) {
  await page.getByTestId(`pool-${poolId}`).getByRole('button', { name: /^Delete / }).click({ timeout: POLL_TIMEOUT_MS })
  const answered = page.waitForResponse((response) =>
    response.request().method() === 'DELETE' && response.url().endsWith(`${POOL_API}/${poolId}`),
    { timeout: POLL_TIMEOUT_MS })
  await page.getByRole('dialog').getByRole('button', { name: 'Delete', exact: true }).click({ timeout: POLL_TIMEOUT_MS })
  return readAnswer(await answered)
}

async function readAnswer(response: { status: () => number; json: () => Promise<unknown> }) {
  const status = response.status()
  if (status === 204) {
    return { status, errorCode: null }
  }
  const body = (await response.json()) as { errorCode?: string }
  return { status, errorCode: body.errorCode ?? null }
}
