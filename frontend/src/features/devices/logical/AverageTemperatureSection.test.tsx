import { cleanup, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { useQuery } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it } from 'vitest'

import type { TypedDeviceDetail, TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { CapabilityKind, type CapabilityAvailability } from '../../../contracts/capabilityAvailability'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { AverageTemperatureSection } from './AverageTemperatureSection'

const DEVICE_ID = '22222222-2222-4222-8222-222222222222'
const SWITCH_LABEL = 'Do not include in the average temperature'

function capability(key: string, kind: string): CapabilityAvailability {
  return { key, kind, controllable: false, label: key, isCritical: false, unit: null, min: null, max: null, step: null } as unknown as CapabilityAvailability
}

function device(deviceType: string, capabilities: CapabilityAvailability[], excludeFromAverageTemperature?: boolean): TypedDeviceDetail {
  return {
    id: DEVICE_ID,
    deviceType,
    friendlyName: 'Bojler',
    availabilityDescriptor: { deviceType, capabilities },
    canonicalState: {},
    excludeFromAverageTemperature,
  } as unknown as TypedDeviceDetail
}

const waterHeater = (exclude?: boolean) =>
  device('WaterHeater', [capability('waterheater.currentTemperature', CapabilityKind.Number)], exclude)

function Harness({ typed, canManage }: { typed: TypedDeviceDetail; canManage: boolean }) {
  const { data } = useQuery({
    queryKey: queryKeys.typedDevice(DEVICE_ID),
    queryFn: () => Promise.resolve(typed),
    staleTime: Infinity,
  })
  return data === undefined ? null : <AverageTemperatureSection typed={data} canManage={canManage} />
}

function recordPuts(response: () => Response = () => new HttpResponse(null, { status: 204 })) {
  const bodies: unknown[] = []
  server.use(
    http.put('/api/logical-devices/:id/average-temperature-exclusion', async ({ request }) => {
      bodies.push(await request.json())
      return response()
    }),
  )
  return bodies
}

afterEach(() => {
  cleanup()
  queryClient.clear()
})

describe('AverageTemperatureSection', () => {
  it('saves the exclusion and writes it into the typed list the averages read', async () => {
    const user = setupUser()
    const puts = recordPuts()
    queryClient.setQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices, [
      { id: DEVICE_ID } as TypedDeviceSummary,
    ])
    render(<Harness typed={waterHeater()} canManage />)

    const toggle = await screen.findByRole('switch', { name: SWITCH_LABEL })
    expect(toggle).not.toBeChecked()
    await user.click(toggle)

    await waitFor(() => expect(puts).toEqual([{ exclude: true }]))
    await waitFor(() => expect(screen.getByRole('switch', { name: SWITCH_LABEL })).toBeChecked())
    expect(queryClient.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)?.[0].excludeFromAverageTemperature).toBe(true)
  })

  it('puts an excluded device back into the average', async () => {
    const user = setupUser()
    const puts = recordPuts()
    render(<Harness typed={waterHeater(true)} canManage />)

    await user.click(await screen.findByRole('switch', { name: SWITCH_LABEL }))

    await waitFor(() => expect(puts).toEqual([{ exclude: false }]))
  })

  it('is not offered for a device that reads no temperature', async () => {
    render(
      <Harness
        typed={device('Light', [capability('light.colorTemperature', CapabilityKind.Number), capability('light.isOn', CapabilityKind.Toggle)])}
        canManage
      />,
    )

    await waitFor(() => expect(queryClient.getQueryData(queryKeys.typedDevice(DEVICE_ID))).toBeDefined())
    expect(screen.queryByRole('switch', { name: SWITCH_LABEL })).not.toBeInTheDocument()
  })

  it('is read-only without devices.manage', async () => {
    render(<Harness typed={waterHeater(true)} canManage={false} />)

    const toggle = await screen.findByRole('switch', { name: SWITCH_LABEL })
    expect(toggle).toBeChecked()
    expect(toggle).toBeDisabled()
  })

  it('shows the server’s refusal and keeps the stored value', async () => {
    const user = setupUser()
    recordPuts(() => HttpResponse.json({ title: 'Forbidden', status: 403, detail: 'Not allowed.' }, { status: 403 }))
    render(<Harness typed={waterHeater()} canManage />)

    await user.click(await screen.findByRole('switch', { name: SWITCH_LABEL }))

    expect(await screen.findByRole('alert')).toBeInTheDocument()
    expect(screen.getByRole('switch', { name: SWITCH_LABEL })).not.toBeChecked()
  })
})
