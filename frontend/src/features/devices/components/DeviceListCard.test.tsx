import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { useLocation } from 'react-router-dom'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { render } from '../../../test/render'
import { typedDevicesFixture } from '../../../test/fixtures'
import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { DeviceListCard } from './DeviceListCard'
import type { DeviceListCardModel } from './deviceListCardModel'

afterEach(() => vi.restoreAllMocks())

function Where() {
  return <div data-testid="where">{useLocation().pathname}</div>
}

function camera(): TypedDeviceSummary {
  return {
    id: 'cam-1',
    deviceType: 'Camera',
    friendlyName: 'Porch',
    availability: 'Online',
    isControllable: true,
    effectiveAccess: { deviceId: 'cam-1', canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    availabilityDescriptor: { deviceType: 'Camera', capabilities: [] },
    canonicalState: {},
    unmappedProperties: [],
  } as unknown as TypedDeviceSummary
}

function modelFor(controlDevice: TypedDeviceSummary | null, overrides: Partial<DeviceListCardModel> = {}): DeviceListCardModel {
  return {
    testId: 'card',
    name: 'Kitchen Light',
    deviceType: controlDevice?.deviceType ?? 'Light',
    isRetired: false,
    detailPath: '/detail-page',
    roomName: 'Kitchen',
    externalId: null,
    freshness: null,
    health: null,
    favouriteDeviceId: null,
    lastSeenAtUtc: null,
    canControl: true,
    controlDevice,
    commandLayer: 'logical',
    logicalDeviceId: 'logical-1',
    ...overrides,
  }
}

function renderCard(model: DeviceListCardModel) {
  render(
    <>
      <DeviceListCard model={model} />
      <Where />
    </>,
  )
  return screen.getByTestId('card')
}

describe('DeviceListCard click target', () => {
  it('has exactly one link, named after the device, and no control nested in it', () => {
    const card = renderCard(modelFor(camera()))

    const links = within(card).getAllByRole('link')
    expect(links).toHaveLength(1)
    expect(links[0]).toHaveAccessibleName('Open Kitchen Light detail')
    expect(within(links[0]).queryAllByRole('button')).toHaveLength(0)
  })

  it('navigates when the link is activated and keeps the route when a camera button is pressed', async () => {
    const user = setupUser()
    const card = renderCard(modelFor(camera()))

    await user.click(within(card).getByRole('button', { name: /^Show preview of / }))
    expect(within(card).getByRole('button', { name: /^Hide preview of / })).toBeInTheDocument()
    expect(screen.getByTestId('where').textContent).toBe('/')

    await user.click(within(card).getByRole('link', { name: 'Open Kitchen Light detail' }))
    expect(screen.getByTestId('where').textContent).toBe('/detail-page')
  })

  it('runs a light toggle without navigating', async () => {
    const user = setupUser()
    const send = vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
    const card = renderCard(modelFor(typedDevicesFixture[0]))

    await user.click(within(card).getByTestId('light-control-compact').firstElementChild as HTMLElement)

    await waitFor(() => expect(send).toHaveBeenCalled())
    expect(screen.getByTestId('where').textContent).toBe('/')
  })
})

describe('DeviceListCard status', () => {
  it('says Offline once, on the status line, and keeps the explanation under it', () => {
    const offline = { ...typedDevicesFixture[0], availability: 'Offline' } as TypedDeviceSummary
    const card = renderCard(modelFor(offline, { health: 'Offline', freshness: 'offline', lastSeenAtUtc: '2026-10-28T08:00:00Z' }))

    expect(within(card).getByTestId('device-status')).toHaveTextContent(/^Offline · last seen /)
    expect(within(card).queryByTestId('offline-badge')).not.toBeInTheDocument()
    expect(within(card).getByText('Last state shown — device is unreachable')).toBeInTheDocument()
  })
})

describe('DeviceListCard external id', () => {
  it('names the whole id in a tooltip, however long the id is', async () => {
    const user = setupUser()
    const id = `presence-${'a1b2c3d4'.repeat(8)}`
    const card = renderCard(modelFor(camera(), { externalId: id }))

    await user.hover(within(card).getByText(id))

    expect(await screen.findByRole('tooltip')).toHaveTextContent(`External id: ${id}`)
  })

  it('shows the whole id when the chip takes keyboard focus', async () => {
    const user = setupUser()
    const id = `presence-${'a1b2c3d4'.repeat(8)}`
    const card = renderCard(modelFor(camera(), { externalId: id }))

    await user.tab()
    while (document.activeElement !== within(card).getByText(id)) await user.tab()

    expect(await screen.findByRole('tooltip')).toHaveTextContent(`External id: ${id}`)
  })

  it('shows no id chip when the row has none', () => {
    const card = renderCard(modelFor(camera(), { externalId: null }))

    expect(within(card).queryByText(/presence-/)).not.toBeInTheDocument()
  })
})
