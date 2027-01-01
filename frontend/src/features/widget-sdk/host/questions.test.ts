import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { signInWith } from '../../../test/widgetWatch'
import { resetAuthStore } from '../../auth/authStore'
import { widgetHostFor } from './widgetHost'

const DEVICE = '55555555-5555-4555-8555-555555555555'
const series = [{ deviceId: DEVICE, metricName: 'temperature' }]

const chart = { fromUtc: '2026-10-26T12:00:00Z', toUtc: '2026-10-27T12:00:00Z', bucketInterval: '1 hour', series: [] }

const host = () => widgetHostFor(queryClient)

afterEach(() => {
  vi.restoreAllMocks()
  resetAuthStore()
})

describe('host.query', () => {
  it('answers an equal question from one read, whatever else its series carry', async () => {
    const get = vi.spyOn(apiClient.analytics, 'getChartData').mockResolvedValue(chart)
    const decorated = [{ ...series[0], id: 'series-of-another-widget', color: '#112233' }]

    const first = await host().query({ kind: 'chart', lastHours: 24, series })
    const second = await host().query({ kind: 'chart', lastHours: 24, series: decorated })

    expect(second).toEqual(first)
    expect(get).toHaveBeenCalledTimes(1)
    await host().query({ kind: 'chart', lastHours: 48, series })
    expect(get).toHaveBeenCalledTimes(2)
  })

  it('reads the history of a device again every time', async () => {
    const get = vi
      .spyOn(apiClient.devices, 'getHistory')
      .mockResolvedValue({ deviceId: DEVICE, capability: 'temperature', points: [] } as never)
    const question = { kind: 'history', deviceId: DEVICE, key: 'temperature', range: { limit: 5 } } as const

    await host().query(question)
    await host().query(question)

    expect(get).toHaveBeenCalledTimes(2)
    expect(get).toHaveBeenCalledWith(DEVICE, 'temperature', { limit: 5 })
  })

  it('answers tariffs and a plan from the reads the utility pages share, with only what a widget uses', async () => {
    const plan = { id: 'plan-1', name: 'G11', utilityType: 'Electricity', currency: 'PLN', mode: 'SimpleComponents' }
    vi.spyOn(apiClient.utility.tariffs, 'list').mockResolvedValue([plan] as never)
    vi.spyOn(apiClient.utility.tariffs, 'get').mockResolvedValue({ ...plan, billingPeriodStartDay: 15 } as never)

    expect(await host().query({ kind: 'tariffs' })).toEqual([{ id: 'plan-1', name: 'G11', currency: 'PLN' }])
    expect(await host().query({ kind: 'tariffPlan', planId: 'plan-1' })).toEqual({ billingPeriodStartDay: 15 })
    expect(queryClient.getQueryData(queryKeys.utility.tariffs)).toEqual([plan])
    expect(queryClient.getQueryData(queryKeys.utility.tariff('plan-1'))).toHaveProperty('name', 'G11')
  })

  it('answers positions and trails by what the signed-in viewer may see', async () => {
    const fix = (userId: string) => ({ userId, latitude: 1, longitude: 2, altitude: 3, deviceKind: 'Phone' })
    vi.spyOn(apiClient.admin, 'getUsers').mockResolvedValue([{ id: 'other', displayName: 'Olga' }] as never)
    vi.spyOn(apiClient.locations, 'getUsersLatest').mockResolvedValue([fix('other')] as never)
    vi.spyOn(apiClient.locations, 'getUserHistory').mockResolvedValue([fix('other')] as never)
    signInWith('home.manage')

    const latest = await host().query({ kind: 'locations' })
    expect(latest.household).toBe(true)
    expect(latest.fixes).toMatchObject([{ userId: 'other', personName: 'Olga' }])
    expect(latest.fixes[0]).not.toHaveProperty('altitude')
    expect(await host().query({ kind: 'locationHistory', lastHours: 24 })).toMatchObject([{ userId: 'other' }])
  })

  it('answers geofences from the read the map pages share', async () => {
    const fence = { id: 'g1', name: 'Home', latitude: 1, longitude: 2, radiusMeters: 50, createdAtUtc: '2026-01-01T00:00:00Z' }
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue([fence] as never)

    expect(await host().query({ kind: 'geofences' })).toEqual([
      { id: 'g1', name: 'Home', latitude: 1, longitude: 2, radiusMeters: 50 },
    ])
    expect(queryClient.getQueryData(queryKeys.geofences)).toEqual([fence])
  })

  it('rejects with the error of the read', async () => {
    vi.spyOn(apiClient.analytics, 'getStatistics').mockRejectedValue(new Error('down'))

    await expect(host().query({ kind: 'statistics', lastHours: 24, series, metrics: ['min'] })).rejects.toThrow('down')
  })
})
