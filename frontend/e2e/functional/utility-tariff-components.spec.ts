import { test, expect, type APIRequestContext, type Page } from '@playwright/test'
import { newApiContext, resetDatabase, json } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { RUN_ID } from '../support/env'

interface StoredComponent {
  id: string
  name: string
  componentType: string
  usageVariableName: string | null
  rateVariableName: string | null
}

interface StoredPlan {
  components: StoredComponent[]
  variables: { name: string; rules: unknown[] }[]
}

async function storedPlan(api: APIRequestContext, planId: string): Promise<StoredPlan> {
  return json<StoredPlan>(await api.get(`/api/utility/tariffs/${planId}`), 'read tariff plan')
}

async function choose(page: Page, combobox: string, option: string) {
  await page.getByRole('combobox', { name: combobox }).click()
  await page.getByRole('option', { name: option, exact: true }).click()
}

test.describe('Tariff plan in simple-components mode @smoke', () => {
  let api: APIRequestContext

  test.setTimeout(120_000)

  test.beforeAll(async () => {
    api = await newApiContext()
  })

  test.beforeEach(async () => {
    await resetDatabase(api)
  })

  test('adds, edits and removes a component and adds a time-of-day rule through the dialogs', async ({ page }, testInfo) => {
    const planName = `Simple tariff ${RUN_ID}-r${testInfo.retry}`
    const plan = await json<{ id: string }>(
      await api.post('/api/utility/tariffs', {
        data: {
          name: planName,
          utilityType: 'Electricity',
          currency: 'PLN',
          validFrom: null,
          validTo: null,
          billingPeriodStartDay: 1,
          mode: 'SimpleComponents',
        },
      }),
      'create tariff plan',
    )
    for (const variable of [
      { name: 'usage_kwh', kind: 'MeasuredUsage', unit: 'kWh', constantValue: null },
      { name: 'energy_rate', kind: 'Constant', unit: 'PLN/kWh', constantValue: 1.1 },
      { name: 'night_rate', kind: 'ScheduledCoefficient', unit: 'PLN/kWh', constantValue: 0.8 },
    ]) {
      await json(
        await api.put(`/api/utility/tariffs/${plan.id}/variables`, { data: { ...variable, mappingConfigJson: null } }),
        `create variable ${variable.name}`,
      )
    }

    await loginThroughUi(page)
    await page.goto(`/app/utility/tariffs/${plan.id}`)
    await expect(page.getByRole('heading', { name: planName })).toBeVisible({ timeout: 15_000 })

    await page.getByRole('button', { name: 'Add component' }).click()
    const addDialog = page.getByRole('dialog', { name: 'Add component', exact: true })
    await addDialog.getByRole('textbox', { name: /component name/i }).fill('Energy')
    await choose(page, 'Usage variable', 'usage_kwh')
    await choose(page, 'Rate variable', 'energy_rate')
    await addDialog.getByRole('button', { name: 'Save' }).click()
    await expect(addDialog).toBeHidden()

    await expect
      .poll(async () => (await storedPlan(api, plan.id)).components.map((c) => [c.name, c.usageVariableName, c.rateVariableName]))
      .toEqual([['Energy', 'usage_kwh', 'energy_rate']])

    await page.getByRole('button', { name: 'Edit component Energy' }).click()
    const editDialog = page.getByRole('dialog', { name: 'Edit component', exact: true })
    await editDialog.getByRole('textbox', { name: /component name/i }).fill('Night energy')
    await choose(page, 'Component type', 'Per unit used, by time of day')
    await choose(page, 'Rate variable', 'night_rate')
    await editDialog.getByRole('button', { name: 'Save' }).click()
    await expect(editDialog).toBeHidden()

    await expect
      .poll(async () => (await storedPlan(api, plan.id)).components.map((c) => [c.name, c.componentType, c.rateVariableName]))
      .toEqual([['Night energy', 'PerScheduledUsage', 'night_rate']])

    await page.getByRole('button', { name: 'Delete component Night energy' }).click()
    await page.getByRole('dialog').getByRole('button', { name: 'Delete', exact: true }).click()

    await expect.poll(async () => (await storedPlan(api, plan.id)).components).toEqual([])
    await expect(page.getByText('No cost components defined.')).toBeVisible()

    await page.getByRole('tab', { name: 'Variables' }).click()
    await page.getByRole('button', { name: 'Manage rules' }).click()
    await page.getByRole('button', { name: 'Add rule' }).click()
    const ruleDialog = page.getByRole('dialog', { name: 'Add rule', exact: true })
    await ruleDialog.getByRole('button', { name: 'Save' }).click()
    await expect(ruleDialog).toBeHidden()

    await expect
      .poll(async () => (await storedPlan(api, plan.id)).variables.find((v) => v.name === 'night_rate')?.rules.length)
      .toBe(1)
  })
})
