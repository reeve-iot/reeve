import { randomUUID } from 'node:crypto'
import { expect, test, type APIRequestContext, type Page } from '@playwright/test'
import { newApiContext } from './support/api'
import { removeLabelledPoolContainers, startPoolContainer, stopPoolContainer } from './support/pool-container'
import { skipWithoutAdminPassword } from './support/prerequisites'
import { resetDatabase } from './support/seed'
import { loginThroughUi } from './support/ui'

const POOLS_PATH = '/app/admin/plugin-pools'
const POOLED_TYPE = 'virtual-devices'
const DEFAULT_POOL = 'default'
const POOL_API = '/api/plugins/pools'
const POLL_TIMEOUT_MS = 60_000
const TEST_TIMEOUT_MS = 300_000
const DIALOG_TIMEOUT_MS = 15_000

interface PoolView {
  id: string
  connected: boolean
  isDefault: boolean
  types: Array<{ pluginTypeId: string; instances: Array<{ runningPoolId: string | null }> }> | null
}

test.use({ trace: 'off', screenshot: 'off', video: 'off' })

test.describe('extra plugin pools', () => {
  test.describe.configure({ timeout: TEST_TIMEOUT_MS })
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run the plugin pool E2E tests.')

  let api: APIRequestContext

  test.beforeEach(async () => {
    api = await newApiContext()
    removeLabelledPoolContainers()
    await resetDatabase(api)
    await removePoolsOtherThanDefault(api)
    await expect.poll(async () => (await readPools(api)).map((pool) => pool.id)).toEqual([DEFAULT_POOL])
    await expect
      .poll(async () => runningPoolOfPooledType(await readPools(api)), { timeout: POLL_TIMEOUT_MS })
      .toBe(DEFAULT_POOL)
  })

  test.afterEach(async ({ page }) => {
    try {
      await page.goto('about:blank')
    } finally {
      try {
        removeLabelledPoolContainers()
      } finally {
        await api?.dispose()
      }
    }
  })

  test('a pool created in the panel runs a type, refuses its delete while it holds it and is deleted once empty', async ({ page }) => {
    const poolId = newPoolId()
    await loginThroughUi(page)
    await page.goto(POOLS_PATH)

    const token = await createPoolInPanel(page, api, poolId)
    startPoolContainer(poolId, token)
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

    stopPoolContainer(poolId)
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
  })

  test('a pool made the default places nothing already placed and is deleted empty without leaving a default', async ({ page }) => {
    const poolId = newPoolId()
    await loginThroughUi(page)
    await page.goto(POOLS_PATH)

    const token = await createPoolInPanel(page, api, poolId)
    startPoolContainer(poolId, token)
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

    const token = await createPoolInPanel(page, api, poolId)
    startPoolContainer(poolId, token)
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
    .poll(async () => (await readPools(api)).find((pool) => pool.id === poolId)?.connected, { timeout: POLL_TIMEOUT_MS })
    .toBe(connected)
}

async function expectPooledTypeRunsIn(api: APIRequestContext, poolId: string) {
  await expect
    .poll(async () => runningPoolOfPooledType(await readPools(api)), { timeout: POLL_TIMEOUT_MS })
    .toBe(poolId)
}

async function createPoolInPanel(page: Page, api: APIRequestContext, poolId: string) {
  await page.getByRole('button', { name: 'Add pool' }).click()
  const addDialog = page.getByRole('dialog')
  await addDialog.getByLabel('Pool id').fill(poolId)
  await addDialog.getByLabel('Pool name').fill(`E2E pool ${poolId}`)

  const secretDialog = page.getByRole('dialog', { name: `Pool ${poolId} created` })
  try {
    await addDialog.getByRole('button', { name: 'Add', exact: true }).click({ timeout: DIALOG_TIMEOUT_MS })
    await secretDialog.waitFor({ state: 'visible', timeout: DIALOG_TIMEOUT_MS })
    const token = await secretDialog.getByTestId('pool-token').inputValue({ timeout: DIALOG_TIMEOUT_MS })
    if (token === '') {
      throw new Error('The dialog of the new pool showed an empty token.')
    }
    await secretDialog.getByLabel('I have saved the token').check({ timeout: DIALOG_TIMEOUT_MS })
    await secretDialog.getByRole('button', { name: 'Done' }).click({ timeout: DIALOG_TIMEOUT_MS })
    await secretDialog.waitFor({ state: 'detached', timeout: DIALOG_TIMEOUT_MS })
    return token
  } catch (error) {
    await page.goto('about:blank').catch(() => undefined)
    const failure = withoutTokens(error)
    const outcome = await removalOutcome(api, poolId)
    if (outcome !== null) {
      test.info().annotations.push({ type: 'pool cleanup failed', description: `${poolId}: ${outcome}` })
    }
    throw failure
  }
}

async function removalOutcome(api: APIRequestContext, poolId: string) {
  try {
    const removal = await api.delete(`${POOL_API}/${poolId}`)
    return removal.status() === 204 || removal.status() === 404 ? null : `status ${removal.status()}`
  } catch (error) {
    return `error ${error instanceof Error ? error.name : 'unknown'}`
  }
}

function withoutTokens(error: unknown) {
  const original = error instanceof Error ? error : new Error(String(error))
  const redacted = new Error(redactTokens(original.message))
  redacted.name = original.name
  redacted.stack = redactTokens(original.stack ?? redacted.message)
  return redacted
}

function redactTokens(text: string) {
  return text.replace(/rpt_[A-Za-z0-9_-]+/g, 'rpt_[redacted]')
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
