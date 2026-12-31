import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, cleanup, renderHook } from '@testing-library/react'
import type { ReactNode } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { CapabilityKind } from '../../contracts/capabilityAvailability'
import type { MainMeterDevicesResponse } from '../../contracts/generated/dashboards'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { apiClient } from '../../lib/api'
import { summariseCurrentDraw } from './energyOverviewModel'
import { useMainMeters } from './useMainMeters'

const NONE: ReadonlySet<string> = new Set()

function device(id: string, watts: number): TypedDeviceSummary {
  return {
    id,
    friendlyName: id,
    canonicalState: { 'sensor.power': { kind: CapabilityKind.Number, number: watts } },
  } as unknown as TypedDeviceSummary
}

function answer(counted: string): MainMeterDevicesResponse {
  return {
    mains: [{ deviceId: 'mains', sourceProperty: 'sensor.energy', subMeterDeviceIds: ['plug'] }],
    draw: {
      basis: counted === 'mains' ? 'MainMeters' : 'SubMeters',
      readings: [{ deviceId: counted, deviceName: counted, property: 'sensor.power' }],
      silentMains: [],
      loneMeters: [],
    },
    use: null,
  }
}

const elapse = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms))

beforeEach(() => {
  vi.useFakeTimers()
})

afterEach(() => {
  cleanup()
  vi.useRealTimers()
  vi.restoreAllMocks()
})

describe('useMainMeters', () => {
  it('asks again when a main meter starts exporting and when it draws again, after the reading is stored and a few seconds apart', async () => {
    let mainsWatts = 1500
    const asked = vi
      .spyOn(apiClient.utility.meters, 'mainDevices')
      .mockImplementation(async () => answer(mainsWatts >= 0 ? 'mains' : 'plug'))
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    )
    const view = renderHook(
      ({ devices }) => {
        const { draw, mains } = useMainMeters(devices, NONE)
        return summariseCurrentDraw(devices, NONE, draw, mains).totalWatts
      },
      { wrapper, initialProps: { devices: [device('mains', 1500), device('plug', 96)] } },
    )
    const reports = async (watts: number) => {
      mainsWatts = watts
      view.rerender({ devices: [device('mains', watts), device('plug', 96)] })
      await elapse(10)
    }
    await elapse(10)
    expect(view.result.current).toBe(1500)

    await reports(-300)
    await elapse(900)
    expect(asked).toHaveBeenCalledTimes(1)
    await elapse(100)
    expect(asked).toHaveBeenCalledTimes(2)
    expect(view.result.current).toBe(96)

    await reports(1500)
    await reports(-20)
    await reports(1400)
    expect(asked).toHaveBeenCalledTimes(2)

    await elapse(3_900)
    expect(asked).toHaveBeenCalledTimes(2)
    await elapse(1_100)
    expect(asked).toHaveBeenCalledTimes(3)
    expect(view.result.current).toBe(1400)

    await reports(1300)
    await elapse(10_000)
    expect(asked).toHaveBeenCalledTimes(3)

    await reports(-300)
    await elapse(900)
    await reports(1500)
    await elapse(100)
    expect(asked).toHaveBeenCalledTimes(4)
    await elapse(5_000)
    expect(asked).toHaveBeenCalledTimes(5)
  })
})
