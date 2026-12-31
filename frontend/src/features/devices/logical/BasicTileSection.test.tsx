import { act, cleanup, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { useQuery } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'

import type { TypedDeviceDetail } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  type CanonicalCapabilityStateValue,
  type CapabilityAvailability,
} from '../../../contracts/capabilityAvailability'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import { render, renderWithDataRouter } from '../../../test/render'
import { server } from '../../../test/server'
import { BasicTileSection } from './BasicTileSection'

const DEVICE_ID = '11111111-1111-4111-8111-111111111111'
const MINUTES_AGO = new Date(Date.now() - 3 * 60 * 1000).toISOString()

type Prefs = NonNullable<TypedDeviceDetail['basicTilePreferences']>

const toggleState = (toggle: boolean): CanonicalCapabilityStateValue => ({ kind: CapabilityKind.Toggle, toggle })
const numberState = (number: number): CanonicalCapabilityStateValue => ({ kind: CapabilityKind.Number, number })

function number(key: string, label: string, controllable: boolean, ranged: boolean): CapabilityAvailability {
  return {
    key,
    kind: CapabilityKind.Number,
    controllable,
    label,
    isCritical: false,
    unit: null,
    min: ranged ? 0 : null,
    max: ranged ? 100 : null,
    step: null,
  } as CapabilityAvailability
}

function balcony(basicTilePreferences: Prefs | null = null): TypedDeviceDetail {
  return {
    id: DEVICE_ID,
    deviceType: 'Outlet',
    sourceId: 'balkon',
    friendlyName: 'Gniazdko Balkon',
    availability: 'Online',
    roomId: null,
    roomName: null,
    capturedAtUtc: MINUTES_AGO,
    lastSeenAtUtc: MINUTES_AGO,
    freshness: 'Fresh',
    isControllable: true,
    effectiveAccess: {
      deviceId: DEVICE_ID,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    unmappedProperties: [],
    availabilityDescriptor: {
      deviceType: 'Outlet',
      capabilities: [
        {
          key: 'outlet.channels',
          kind: CapabilityKind.Channel,
          controllable: true,
          label: 'State',
          isCritical: false,
          channels: [
            { number: 1, sourceId: null, label: 'Lampki balkon', controllable: true },
            { number: 2, sourceId: null, label: 'Choinka', controllable: true },
          ],
        },
        number('outlet.power.power', 'Power draw', false, false),
        number('outlet.dimmer', 'Dimmer', true, true),
        number('outlet.countdown', 'Countdown', true, false),
        { key: 'outlet.childLock', kind: CapabilityKind.Toggle, controllable: true, label: 'Child lock', isCritical: false },
        { key: 'outlet.indicator', kind: CapabilityKind.Toggle, controllable: false, label: 'Indicator', isCritical: false },
      ],
    },
    canonicalState: {
      'outlet.channels[1].isOn': toggleState(true),
      'outlet.channels[2].isOn': toggleState(false),
      'outlet.power.power': numberState(12),
      'outlet.dimmer': numberState(40),
      'outlet.countdown': numberState(0),
      'outlet.childLock': toggleState(false),
      'outlet.indicator': toggleState(true),
    },
    basicTilePreferences,
  } as unknown as TypedDeviceDetail
}

function Harness({ typed, canManage }: { typed: TypedDeviceDetail; canManage: boolean }) {
  const { data } = useQuery({
    queryKey: queryKeys.typedDevice(DEVICE_ID),
    queryFn: () => Promise.resolve(typed),
    staleTime: Infinity,
  })
  return data === undefined ? null : <BasicTileSection typed={data} canManage={canManage} />
}

function renderSection(typed = balcony(), canManage = true) {
  return render(<Harness typed={typed} canManage={canManage} />)
}

function recordPuts(response: () => Response = () => new HttpResponse(null, { status: 204 })) {
  const bodies: unknown[] = []
  server.use(
    http.put('/api/logical-devices/:id/basic-tile', async ({ request }) => {
      bodies.push(await request.json())
      return response()
    }),
  )
  return bodies
}

const optionLabels = (select: HTMLElement) =>
  within(select).getAllByRole('option').map((option) => option.textContent)

afterEach(() => {
  cleanup()
  queryClient.clear()
})

describe('BasicTileSection', () => {
  it('offers only the capabilities the tile would draw, labelled as the controls label them', async () => {
    renderSection()

    const quickAction = await screen.findByLabelText('Quick action')
    expect(optionLabels(quickAction)).toEqual(['Automatic', 'None', 'Lampki balkon', 'Choinka', 'Dimmer'])

    const readings = optionLabels(screen.getByLabelText('State line, first reading'))
    expect(readings).toEqual(['Automatic', 'Power draw', 'Dimmer', 'Countdown'])
  })

  it('offers no channel member the server would refuse, only the power of each channel', async () => {
    const typed = balcony()
    const [channels, ...rest] = typed.availabilityDescriptor?.capabilities ?? []
    const dimmable = {
      ...channels,
      channels: [1, 2].map((channel) => ({
        number: channel,
        sourceId: null,
        label: `Gang ${channel}`,
        controllable: true,
        members: [
          { member: 'isOn', kind: CapabilityKind.Toggle, controllable: true },
          { member: 'brightness', kind: CapabilityKind.Number, controllable: true, unit: 'percent', min: 0, max: 100, step: 1 },
        ],
      })),
    } as CapabilityAvailability
    renderSection({
      ...typed,
      availabilityDescriptor: { deviceType: 'Outlet', capabilities: [dimmable, ...rest] },
    } as TypedDeviceDetail)

    const quickAction = await screen.findByLabelText('Quick action')
    expect(within(quickAction).getAllByRole('option').map((option) => (option as HTMLOptionElement).value)).toEqual([
      'auto',
      'none',
      'outlet.channels[1].isOn',
      'outlet.channels[2].isOn',
      'outlet.dimmer',
    ])
    const reading = screen.getByLabelText('State line, first reading')
    expect(within(reading).getAllByRole('option').map((option) => (option as HTMLOptionElement).value)).toEqual([
      'auto',
      'outlet.power.power',
      'outlet.dimmer',
      'outlet.countdown',
    ])
  })

  it('previews the tile with the unsaved choice, and sends nothing until saved', async () => {
    const user = setupUser()
    const puts = recordPuts()
    renderSection()

    const preview = await screen.findByTestId('basic-tile-preview')
    expect(within(preview).getByRole('switch', { name: /all channels/, hidden: true })).toBeInTheDocument()

    await user.selectOptions(screen.getByLabelText('Quick action'), 'Choinka')

    expect(await within(preview).findByRole('switch', { name: /Choinka/, hidden: true })).toBeInTheDocument()
    expect(within(preview).queryByRole('switch', { name: /all channels/, hidden: true })).not.toBeInTheDocument()
    expect(puts).toEqual([])
  })

  it('cannot actuate the device from the preview', async () => {
    const user = setupUser()
    const command = vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
    renderSection(balcony({ quickAction: 'outlet.channels[2].isOn', stateLine: 'auto', visibility: 'auto' }))

    const preview = await screen.findByTestId('basic-tile-preview')
    const gang = await within(preview).findByRole('switch', { name: /Choinka/, hidden: true })
    await expect(user.click(gang)).rejects.toThrow(/pointer-events/)
    expect(command).not.toHaveBeenCalled()
    command.mockRestore()
  })

  it('names a gang of a multi-gang device on the preview tile, as it will read on Start', async () => {
    renderSection(balcony({ quickAction: 'outlet.channels[2].isOn', stateLine: 'auto', visibility: 'auto' }))

    const preview = await screen.findByTestId('basic-tile-preview')
    expect(within(preview).getByTestId('basic-device-control-slot')).toHaveTextContent('Choinka')
  })

  it('says when Automatic keeps the tile off Start, as it does for an unknown device', async () => {
    renderSection({ ...balcony(), deviceType: 'Unknown' } as TypedDeviceDetail)

    expect(await screen.findByText('This tile is not shown on Start.')).toBeInTheDocument()
  })

  it('says nothing about Start for a tile that is on it, and says so again once hidden', async () => {
    const user = setupUser()
    renderSection()

    await screen.findByLabelText('Show on Start')
    expect(screen.queryByText('This tile is not shown on Start.')).not.toBeInTheDocument()
    await user.selectOptions(screen.getByLabelText('Show on Start'), 'Hidden')
    expect(screen.getByText('This tile is not shown on Start.')).toBeInTheDocument()
  })

  it('names a sensor reading as Advanced does, by the shared label', async () => {
    const device = balcony()
    device.availabilityDescriptor = {
      ...device.availabilityDescriptor!,
      capabilities: [
        ...device.availabilityDescriptor!.capabilities,
        number('sensor.co2', 'Carbon dioxide level', false, false),
      ],
    }
    device.canonicalState = { ...device.canonicalState, 'sensor.co2': numberState(600) }
    renderSection(device)

    const readings = optionLabels(await screen.findByLabelText('State line, first reading'))
    expect(readings).toContain('CO₂')
    expect(readings).not.toContain('Carbon dioxide level')
  })

  it('scrolls to the section once per navigation, not on every later render', async () => {
    const user = setupUser()
    const scroll = vi.fn()
    Element.prototype.scrollIntoView = scroll
    try {
      renderWithDataRouter(<Harness typed={balcony()} canManage />, { path: '/device#basic-tile' })

      await screen.findByLabelText('Quick action')
      await waitFor(() => expect(scroll).toHaveBeenCalledTimes(1))

      await user.selectOptions(screen.getByLabelText('Quick action'), 'None')
      act(() => {
        queryClient.setQueryData(queryKeys.typedDevice(DEVICE_ID), { ...balcony(), friendlyName: 'Gniazdko Taras' })
      })
      await screen.findAllByText('Gniazdko Taras')

      expect(scroll).toHaveBeenCalledTimes(1)
    } finally {
      delete (Element.prototype as Partial<Element>).scrollIntoView
    }
  })

  it('does not scroll when the address carries no fragment for the section', async () => {
    const scroll = vi.fn()
    Element.prototype.scrollIntoView = scroll
    try {
      renderWithDataRouter(<Harness typed={balcony()} canManage />, { path: '/device' })
      await screen.findByLabelText('Quick action')
      expect(scroll).not.toHaveBeenCalled()
    } finally {
      delete (Element.prototype as Partial<Element>).scrollIntoView
    }
  })

  it('saves the whole choice as one body, then holds it as the saved value', async () => {
    const user = setupUser()
    const puts = recordPuts()
    renderSection()

    await user.selectOptions(await screen.findByLabelText('Quick action'), 'Choinka')
    await user.selectOptions(screen.getByLabelText('State line, first reading'), 'Power draw')
    await user.selectOptions(screen.getByLabelText('State line, second reading'), 'Dimmer')
    await user.selectOptions(screen.getByLabelText('Show on Start'), 'Always shown')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(puts).toHaveLength(1))
    expect(puts[0]).toEqual({
      quickAction: 'outlet.channels[2].isOn',
      stateLine: ['outlet.power.power', 'outlet.dimmer'],
      visibility: 'shown',
      presentsAs: 'auto',
    })
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled())
    expect(queryClient.getQueryData<TypedDeviceDetail>(queryKeys.typedDevice(DEVICE_ID))?.basicTilePreferences)
      .toMatchObject({ quickAction: 'outlet.channels[2].isOn', visibility: 'shown' })
  })

  it('lets the household say an outlet shows as a light, and saves it', async () => {
    const user = setupUser()
    const puts = recordPuts()
    renderSection()

    const shows = await screen.findByLabelText('Shows as')
    expect(optionLabels(shows)).toEqual(['Outlet', 'Light'])
    await user.selectOptions(shows, 'Light')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(puts).toHaveLength(1))
    expect(puts[0]).toMatchObject({ presentsAs: 'light' })
    expect(queryClient.getQueryData<TypedDeviceDetail>(queryKeys.typedDevice(DEVICE_ID))?.basicTilePreferences)
      .toMatchObject({ presentsAs: 'light' })
  })

  it('offers a switch Switch, Light and Outlet, and saves an outlet choice', async () => {
    const user = setupUser()
    const puts = recordPuts()
    renderSection({ ...balcony(), deviceType: 'Switch' } as TypedDeviceDetail)

    const shows = await screen.findByLabelText('Shows as')
    expect(optionLabels(shows)).toEqual(['Switch', 'Light', 'Outlet'])
    await user.selectOptions(shows, 'Outlet')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(puts).toHaveLength(1))
    expect(puts[0]).toMatchObject({ presentsAs: 'outlet' })
  })

  it('does not let a stored outlet choice on a device that is not a switch block saving the rest', async () => {
    const user = setupUser()
    const puts = recordPuts()
    renderSection(balcony({ quickAction: 'auto', stateLine: 'auto', visibility: 'auto', presentsAs: 'outlet' }))

    expect(await screen.findByLabelText('Shows as')).toHaveValue('auto')
    await user.selectOptions(await screen.findByLabelText('Show on Start'), 'Hidden')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(puts).toHaveLength(1))
    expect(puts[0]).toMatchObject({ visibility: 'hidden', presentsAs: 'auto' })
  })

  it('does not offer the choice for a device that cannot drive a light', async () => {
    renderSection({ ...balcony(), deviceType: 'Climate' } as TypedDeviceDetail)

    await screen.findByLabelText('Quick action')
    expect(screen.queryByLabelText('Shows as')).toBeNull()
  })

  it('does not let a stored light choice on a device that can no longer be one block saving the rest', async () => {
    const user = setupUser()
    const puts = recordPuts()
    renderSection({
      ...balcony({ quickAction: 'auto', stateLine: 'auto', visibility: 'auto', presentsAs: 'light' }),
      deviceType: 'Climate',
    } as TypedDeviceDetail)

    await user.selectOptions(await screen.findByLabelText('Show on Start'), 'Hidden')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(puts).toHaveLength(1))
    expect(puts[0]).toMatchObject({ visibility: 'hidden', presentsAs: 'auto' })
  })

  it('returns every field to automatic with Reset to default', async () => {
    const user = setupUser()
    const puts = recordPuts()
    renderSection(balcony({ quickAction: 'none', stateLine: ['outlet.power.power'], visibility: 'hidden' }))

    expect(await screen.findByLabelText('Quick action')).toHaveValue('none')
    await user.click(screen.getByRole('button', { name: 'Reset to default' }))

    await waitFor(() => expect(puts).toEqual([{ quickAction: 'auto', stateLine: 'auto', visibility: 'auto', presentsAs: 'auto' }]))
    await waitFor(() => expect(screen.getByLabelText('Quick action')).toHaveValue('auto'))
    expect(screen.getByLabelText('Show on Start')).toHaveValue('auto')
    expect(queryClient.getQueryData<TypedDeviceDetail>(queryKeys.typedDevice(DEVICE_ID))?.basicTilePreferences)
      .toBeNull()
  })

  it('sends nothing on Reset to default when no override is saved, and drops the draft instead', async () => {
    const user = setupUser()
    const puts = recordPuts()
    renderSection()

    const reset = await screen.findByRole('button', { name: 'Reset to default' })
    expect(reset).toBeDisabled()
    await user.selectOptions(screen.getByLabelText('Quick action'), 'None')
    await user.click(reset)

    expect(screen.getByLabelText('Quick action')).toHaveValue('auto')
    expect(puts).toEqual([])
  })

  it('tells a key that is on the device but no longer eligible from one the device lost', async () => {
    renderSection(balcony({ quickAction: 'outlet.childLock', stateLine: 'auto', visibility: 'auto' }))

    const quickAction = await screen.findByLabelText('Quick action')
    expect(optionLabels(quickAction)).toContain('Child lock (not available for this setting)')
  })

  it('keeps a saved key the device no longer has visible instead of showing a value it is not holding', async () => {
    renderSection(balcony({ quickAction: 'outlet.channels[9].isOn', stateLine: 'auto', visibility: 'auto' }))

    const quickAction = await screen.findByLabelText('Quick action')
    expect(quickAction).toHaveValue('outlet.channels[9].isOn')
    expect(optionLabels(quickAction)).toContain('outlet.channels[9].isOn (not on this device)')
  })

  it('is read-only without devices.manage', async () => {
    renderSection(balcony({ quickAction: 'none', stateLine: 'auto', visibility: 'auto' }), false)

    const quickAction = await screen.findByLabelText('Quick action')
    expect(quickAction).toHaveValue('none')
    for (const label of ['Quick action', 'State line, first reading', 'State line, second reading', 'Show on Start']) {
      expect(screen.getByLabelText(label)).toBeDisabled()
    }
    expect(screen.queryByRole('button', { name: 'Save' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Reset to default' })).not.toBeInTheDocument()
    expect(screen.getByTestId('basic-tile-preview')).toBeInTheDocument()
  })

  it('shows the server’s refusal as an error and keeps the form as it was', async () => {
    const user = setupUser()
    recordPuts(() =>
      HttpResponse.json(
        { title: 'Bad Request', status: 400, detail: 'Quick action capability is not declared by this device.' },
        { status: 400 },
      ),
    )
    renderSection()

    await user.selectOptions(await screen.findByLabelText('Quick action'), 'None')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Quick action capability is not declared by this device.')
    expect(screen.getByLabelText('Quick action')).toHaveValue('none')
    expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled()
  })
})
