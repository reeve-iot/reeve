import { expect, test } from '@playwright/test'
import { json, newApiContext, newVirtualDevicesContext, waitFor } from '../support/api'
import { RUN_ID } from '../support/env'
import { resetDatabase } from '../support/seed'
import { loginThroughUi } from '../support/ui'
import {
  createVirtualDevice,
  ensureVirtualDevicesPlugin,
  resetVirtualDevices,
  waitForDeviceBySourceId,
} from '../support/virtual-devices'

interface UtilityAggregationRow {
  groupKey: string
  usage: number
  estimatedTotalCost: number
}

interface UtilityAggregationResponse {
  rows: UtilityAggregationRow[]
}

test.describe('Utility Meter Cost Calculation', () => {
  test.setTimeout(120_000)

  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    const virtual = await newVirtualDevicesContext(request)
    await resetDatabase(api)
    await resetVirtualDevices(virtual)
    await api.dispose()
    await virtual.dispose()
  })

  test('records meter readings and shows calculated tariff cost in API and UI', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const virtual = await newVirtualDevicesContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-utility-cost`
    const sourceId = `e2e-utility-energy-${suffix}`
    const meterName = `Energy Meter ${suffix}`
    const tariffName = `Flat Tariff ${suffix}`
    const dashboardName = `Utility Cost Dashboard ${suffix}`

    await createVirtualDevice(virtual, sourceId, meterName, 'Outlet', {
      state: 'OFF',
      power: 0,
      voltage: 230,
      current: 0,
      energy: 10,
    })
    await ensureVirtualDevicesPlugin(api)
    const device = await waitForDeviceBySourceId(api, sourceId)

    const meter = await json<{ id: string; name: string }>(
      await api.post('/api/utility/meters', {
        data: {
          name: meterName,
          utilityType: 'Electricity',
          sourceDeviceId: device.id,
          sourceProperty: 'outlet.power.energy',
          unit: 'Wh',
          measurementKind: 'DeltaUsage',
          includeInCalculations: true,
          locationId: null,
          parentMeterId: null,
          description: 'E2E utility meter cost calculation',
        },
      }),
      'create utility meter',
    )

    const tariff = await json<{ id: string; name: string }>(
      await api.post('/api/utility/tariffs', {
        data: {
          name: tariffName,
          utilityType: 'Electricity',
          currency: 'USD',
          validFrom: null,
          validTo: null,
          billingPeriodStartDay: 1,
          mode: 'SimpleComponents',
        },
      }),
      'create tariff plan',
    )

    await json(
      await api.put(`/api/utility/tariffs/${tariff.id}/variables`, {
        data: {
          name: 'EnergyUsage',
          kind: 'MeasuredUsage',
          unit: 'kWh',
          constantValue: null,
          mappingConfigJson: JSON.stringify({ meterId: meter.id }),
        },
      }),
      'create measured usage variable',
    )

    await json(
      await api.post(`/api/utility/tariffs/${tariff.id}/components`, {
        data: {
          name: 'Consumption Charge',
          componentType: 'PerUsage',
          usageVariableName: 'EnergyUsage',
          rateVariableName: null,
          fixedValue: 0.15,
          unit: 'USD/kWh',
        },
      }),
      'create usage component',
    )

    const now = new Date()
    const readingStart = new Date(now.getTime() - 10 * 60 * 1000)
    const readingEnd = new Date(now.getTime() + 60 * 1000)

    const aggregation = await waitFor(
      'utility aggregation with expected usage and cost',
      async () => {
        const response = await api.post('/api/utility/aggregation', {
          data: {
            utilityTypes: ['Electricity'],
            meterIds: [meter.id],
            deviceIds: null,
            locationIds: null,
            tariffPlanId: tariff.id,
            fromUtc: readingStart.toISOString(),
            toUtc: readingEnd.toISOString(),
            granularity: 'None',
            groupBy: 'Meter',
            includeFixedCosts: false,
          },
        })

        if (!response.ok()) {
          return null
        }

        const body = await response.json() as UtilityAggregationResponse
        const row = body.rows.find((item) => item.groupKey === meter.id)
        if (!row) {
          return null
        }

        const usageMatches = Math.abs(row.usage - 10) < 0.0001
        const costMatches = Math.abs(row.estimatedTotalCost - 1.5) < 0.0001
        return usageMatches && costMatches ? body : null
      },
      30_000,
      1_000,
    )

    const meterRow = aggregation.rows.find((item) => item.groupKey === meter.id)
    expect(meterRow).toBeDefined()
    expect(meterRow!.usage).toBeCloseTo(10, 6)
    expect(meterRow!.estimatedTotalCost).toBeCloseTo(1.5, 6)

    const meters = await json<Array<{ id: string; name: string }>>(
      await api.get('/api/utility/meters'),
      'get utility meters',
    )
    expect(meters.some((item) => item.id === meter.id && item.name === meterName)).toBe(true)

    const tariffs = await json<Array<{ id: string; name: string }>>(
      await api.get('/api/utility/tariffs'),
      'get utility tariffs',
    )
    expect(tariffs.some((item) => item.id === tariff.id && item.name === tariffName)).toBe(true)

    await loginThroughUi(page)
    await page.goto('/app/utility/meters')
    const meterListRow = page.getByRole('row').filter({ hasText: meterName })
    await expect(meterListRow).toBeVisible({ timeout: 10_000 })
    await expect(meterListRow.getByText('Wh', { exact: true })).toBeVisible()
    await expect(meterListRow.getByText('Usage per report', { exact: true })).toBeVisible()

    await page.goto('/app/utility/tariffs')
    await expect(page.getByText(tariffName).first()).toBeVisible({ timeout: 10_000 })

    void dashboardName
    await virtual.dispose()
    await api.dispose()
  })
})
