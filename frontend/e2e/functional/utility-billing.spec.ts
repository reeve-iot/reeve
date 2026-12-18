import { test, expect, type APIRequestContext } from '@playwright/test'
import { newApiContext, newVirtualDevicesContext, resetDatabase, json, getDevice, waitFor } from '../support/api'
import { ensureVirtualDevicesPlugin, createVirtualDevice, patchVirtualState, waitForDeviceBySourceId, resetVirtualDevices } from '../support/virtual-devices'
import { RUN_ID } from '../support/env'

test.describe('Utility Billing @smoke', () => {
  let apiContext: APIRequestContext
  let virtualApiContext: APIRequestContext

  test.setTimeout(120_000)

  test.beforeAll(async ({ request }) => {
    apiContext = await newApiContext(request)
    virtualApiContext = await newVirtualDevicesContext(request)
  })

  test.beforeEach(async () => {
    await resetDatabase(apiContext)
    await resetVirtualDevices(virtualApiContext)
    await ensureVirtualDevicesPlugin(apiContext)
  })

  test('utility meter reading to cost calculation flow', async ({ page }, testInfo) => {
    const suffix = `${RUN_ID}-r${testInfo.retry}-util`
    const energyMeterSourceId = `e2e-energy-${suffix}`
    const energyMeterName = `Energy Meter ${suffix}`
    const tariffName = `Tariff ${suffix}`

    await createVirtualDevice(virtualApiContext, energyMeterSourceId, energyMeterName, 'Sensor', {
      energy: 90.0
    })

    const device = await waitForDeviceBySourceId(apiContext, energyMeterSourceId)
    expect(device).toBeDefined()
    const waitForEnergy = (energy: number) =>
      waitFor(
        `energy meter ${energyMeterSourceId} to report ${energy}`,
        async () => (await getDevice(apiContext, device!.id)).state?.energy === energy,
      )

    const meter = await json<{ id: string }>(
      await apiContext.post('/api/utility/meters', {
        data: {
          name: energyMeterName,
          utilityType: 'Electricity',
          sourceDeviceId: device!.id,
          sourceProperty: 'sensor.energy',
          unit: 'Wh',
          measurementKind: 'CumulativeCounter',
          includeInCalculations: true,
          locationId: null,
          parentMeterId: null,
          description: 'E2E test meter'
        }
      }),
      'create meter'
    )

    const tariff = await json<{ id: string }>(
      await apiContext.post('/api/utility/tariffs', {
        data: {
          name: tariffName,
          utilityType: 'Electricity',
          currency: 'USD',
          validFrom: null,
          validTo: null,
          billingPeriodStartDay: 1,
          mode: 'SimpleComponents'
        }
      }),
      'create tariff'
    )

    await apiContext.put(`/api/utility/tariffs/${tariff.id}/variables`, {
        data: {
            name: 'EnergyUsage',
            kind: 'MeasuredUsage',
            unit: 'kWh',
            constantValue: null,
            mappingConfigJson: JSON.stringify({ MeterId: meter.id })
        }
    })

    await apiContext.post(`/api/utility/tariffs/${tariff.id}/components`, {
        data: {
            name: 'Consumption Charge',
            componentType: 'PerUsage',
            usageVariableName: 'EnergyUsage',
            rateVariableName: null,
            fixedValue: 0.15,
            unit: 'USD/kWh'
        }
    })

    const t1 = new Date('2026-05-14T10:00:00Z')
    await apiContext.post('/api/test/clock', { data: { nowUtc: t1.toISOString() } })
    await patchVirtualState(virtualApiContext, energyMeterSourceId, { energy: 100.0 })
    await waitForEnergy(100)

    const t2 = new Date('2026-05-14T11:00:00Z')
    await apiContext.post('/api/test/clock', { data: { nowUtc: t2.toISOString() } })
    await patchVirtualState(virtualApiContext, energyMeterSourceId, { energy: 110.0 })
    await waitForEnergy(110)

    let row: { groupKey: string; usage: number; estimatedTotalCost: number } | undefined
    const aggDeadline = Date.now() + 20_000
    while (Date.now() < aggDeadline) {
      const aggregation = await json<{ rows: Array<{ groupKey: string; usage: number; estimatedTotalCost: number }> }>(
        await apiContext.post('/api/utility/aggregation', {
          data: {
            utilityTypes: ['Electricity'],
            meterIds: [meter.id],
            deviceIds: null,
            locationIds: null,
            tariffPlanId: tariff.id,
            fromUtc: t1.toISOString(),
            toUtc: t2.toISOString(),
            granularity: 'None',
            groupBy: 'Meter',
            includeFixedCosts: false,
          },
        }),
        'get aggregation',
      )
      row = aggregation.rows.find((r) => r.groupKey === meter.id)
      if (row && row.usage === 10) break
      await new Promise((res) => setTimeout(res, 500))
    }

    expect(row, 'Meter row not found in aggregation results').toBeDefined()
    expect(row!.usage).toBe(10)
    expect(row!.estimatedTotalCost).toBe(1.5)

    const { loginThroughUi } = await import('../support/ui')
    await loginThroughUi(page)
    await page.goto('/app/utility/meters')
    const meterRow = page.getByRole('row').filter({ hasText: energyMeterName })
    await expect(meterRow).toBeVisible({ timeout: 10_000 })
    await expect(meterRow.getByText('Electricity', { exact: true })).toBeVisible()
    await expect(meterRow.getByText('Wh', { exact: true })).toBeVisible()
    await expect(meterRow.getByText('Total counter', { exact: true })).toBeVisible()
    await expect(
      meterRow.locator('.MuiChip-root').filter({ hasText: 'Active' }),
      'meter is marked Active because includeInCalculations=true',
    ).toBeVisible()
  })
})
