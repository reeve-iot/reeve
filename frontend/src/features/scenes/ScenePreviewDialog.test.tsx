import { screen, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { ScenePreviewDialog } from './ScenePreviewDialog'
import { CapabilityKind, CanonicalDeviceType } from '../../contracts/capabilityAvailability'
import type { SceneResponse } from '../../contracts/generated/automations'

const sceneId = '33333333-3333-4333-8333-333333333333'
const lightId = '44444444-4444-4444-8444-444444444444'
const socketId = '55555555-5555-4555-8555-555555555555'
const stateOnlyId = '66666666-6666-4666-8666-666666666666'

function deviceDetail(overrides: Record<string, unknown>) {
  const id = overrides.id as string
  return {
    id,
    sourceId: `src-${id}`,
    friendlyName: 'Device',
    deviceType: 'Light',
    availability: 'Online',
    roomId: null,
    roomName: null,
    capturedAtUtc: '2026-07-21T10:00:00Z',
    lastSeenAtUtc: '2026-07-21T10:00:00Z',
    freshness: 'Fresh',
    isControllable: true,
    effectiveAccess: {
      deviceId: id,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    unmappedProperties: [],
    capabilities: [],
    recentCommands: [],
    state: null,
    ...overrides,
  }
}

function lightDetail() {
  return deviceDetail({
    id: lightId,
    friendlyName: 'Living Room Light',
    deviceType: 'Light',
    state: { state: 'ON', brightness: 102 },
    availabilityDescriptor: {
      deviceType: CanonicalDeviceType.Light,
      capabilities: [
        { key: 'light.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Power' },
        {
          key: 'light.brightness',
          kind: CapabilityKind.Number,
          controllable: true,
          label: 'Brightness',
          unit: 'percent',
          min: 0,
          max: 100,
        },
      ],
    },
    canonicalState: {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.brightness': { kind: CapabilityKind.Number, number: 40 },
    },
  })
}

function socketDetail() {
  return deviceDetail({
    id: socketId,
    friendlyName: 'Bench Socket',
    deviceType: 'Outlet',
    state: { state_l1: 'OFF', state_l2: 'ON' },
    availabilityDescriptor: {
      deviceType: CanonicalDeviceType.Outlet,
      capabilities: [
        {
          key: 'outlet.channels',
          kind: CapabilityKind.Channel,
          controllable: true,
          label: 'Channels',
          channels: [
            { number: 1, sourceId: null, label: 'State' , controllable: true },
            { number: 2, sourceId: null, label: 'State' , controllable: true },
          ],
        },
      ],
    },
    canonicalState: {
      'outlet.channels[1].isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'outlet.channels[2].isOn': { kind: CapabilityKind.Toggle, toggle: true },
    },
  })
}

function stateOnlyDetail() {
  return deviceDetail({
    id: stateOnlyId,
    friendlyName: 'State-only Plug',
    deviceType: 'Outlet',
    state: { state: 'ON' },
  })
}

function scene(actions: SceneResponse['actions']): SceneResponse {
  return {
    id: sceneId,
    name: 'Evening',
    description: null,
    icon: null,
    color: null,
    isEnabled: true,
    lastActivatedAtUtc: null,
    actions,
  }
}

function toggleAction(id: string, deviceId: string, deviceFriendlyName: string, key: string, value: boolean) {
  return {
    id,
    deviceId,
    deviceFriendlyName,
    capabilityKey: key,
    targetValueJson: JSON.stringify({ key, kind: CapabilityKind.Toggle, boolValue: value }),
  }
}

const vacuumId = '77777777-7777-4777-8777-777777777777'

function vacuumDetail(selected: string[]) {
  return deviceDetail({
    id: vacuumId,
    friendlyName: 'Dreame X50',
    deviceType: 'Vacuum',
    availabilityDescriptor: {
      deviceType: 'Vacuum',
      capabilities: [{
        key: 'vacuum.selectedAreas',
        kind: CapabilityKind.TokenSet,
        controllable: true,
        label: 'Selected areas',
        allowedTokens: ['Kuchnia', 'Salon'],
        isCritical: false,
      }],
    },
    canonicalState: {
      'vacuum.selectedAreas': { kind: CapabilityKind.TokenSet, tokens: selected },
    },
  })
}

function tokenSetAction(id: string, tokens: string[]) {
  const key = 'vacuum.selectedAreas'
  return {
    id,
    deviceId: vacuumId,
    deviceFriendlyName: 'Dreame X50',
    capabilityKey: key,
    targetValueJson: JSON.stringify({ key, kind: CapabilityKind.TokenSet, tokensValue: tokens }),
  }
}

function serveDevices(details: unknown[]) {
  server.use(http.get('/api/devices/bulk', () => HttpResponse.json(details)))
}

async function rowFor(capabilityKey: string) {
  const cell = await screen.findByText(capabilityKey)
  const row = cell.closest('tr')
  expect(row).not.toBeNull()
  const cells = within(row as HTMLElement).getAllByRole('cell')
  return {
    device: cells[0].textContent,
    capability: cells[1].textContent,
    current: cells[2].textContent,
    target: cells[3].textContent,
    status: cells[4].textContent,
  }
}

describe('ScenePreviewDialog (canonical current-vs-target)', () => {
  it('marks a Toggle action as no-op when the canonical current value already equals the target', async () => {
    serveDevices([lightDetail()])
    render(
      <ScenePreviewDialog
        open
        scene={scene([toggleAction('a1', lightId, 'Living Room Light', 'light.isOn', true)])}
        onClose={() => {}}
      />,
    )

    const row = await rowFor('light.isOn')
    expect(row.current).toBe('On')
    expect(row.target).toBe('On')
    expect(row.status).toBe('no-op')
  })

  it('marks a Toggle action as a change when the canonical current value differs from the target', async () => {
    serveDevices([lightDetail()])
    render(
      <ScenePreviewDialog
        open
        scene={scene([toggleAction('a1', lightId, 'Living Room Light', 'light.isOn', false)])}
        onClose={() => {}}
      />,
    )

    const row = await rowFor('light.isOn')
    expect(row.current).toBe('On')
    expect(row.target).toBe('Off')
    expect(row.status).toBe('change')
  })

  it('resolves a Number action from the canonical surface (never the raw vendor payload)', async () => {
    serveDevices([lightDetail()])
    render(
      <ScenePreviewDialog
        open
        scene={scene([
          {
            id: 'a1',
            deviceId: lightId,
            deviceFriendlyName: 'Living Room Light',
            capabilityKey: 'light.brightness',
            targetValueJson: JSON.stringify({
              key: 'light.brightness',
              kind: CapabilityKind.Number,
              numberValue: 40,
            }),
          },
        ])}
        onClose={() => {}}
      />,
    )

    const row = await rowFor('light.brightness')
    expect(row.current).toBe('40')
    expect(row.target).toBe('40')
    expect(row.status).toBe('no-op')
  })

  it('resolves per-gang outlet.channels[i].isOn actions on a 1-based multi-gang socket', async () => {
    serveDevices([socketDetail()])
    render(
      <ScenePreviewDialog
        open
        scene={scene([
          toggleAction('a1', socketId, 'Bench Socket', 'outlet.channels[1].isOn', true),
          toggleAction('a2', socketId, 'Bench Socket', 'outlet.channels[2].isOn', true),
        ])}
        onClose={() => {}}
      />,
    )

    const gang1 = await rowFor('outlet.channels[1].isOn')
    expect(gang1.current).toBe('Off')
    expect(gang1.target).toBe('On')
    expect(gang1.status).toBe('change')

    const gang2 = await rowFor('outlet.channels[2].isOn')
    expect(gang2.current).toBe('On')
    expect(gang2.target).toBe('On')
    expect(gang2.status).toBe('no-op')
  })

  it('reads the device state payload for an action whose key has no canonical state', async () => {
    serveDevices([stateOnlyDetail()])
    render(
      <ScenePreviewDialog
        open
        scene={scene([
          {
            id: 'a1',
            deviceId: stateOnlyId,
            deviceFriendlyName: 'State-only Plug',
            capabilityKey: 'state',
            targetValueJson: JSON.stringify('ON'),
          },
        ])}
        onClose={() => {}}
      />,
    )

    const row = await rowFor('state')
    expect(row.current).toBe('ON')
    expect(row.target).toBe('ON')
    expect(row.status).toBe('no-op')
  })

  it('names the rooms a scene will clean instead of reporting "Not set" on both sides', async () => {
    serveDevices([vacuumDetail(['Kuchnia'])])
    render(
      <ScenePreviewDialog open scene={scene([tokenSetAction('a1', ['Kuchnia', 'Salon'])])} onClose={() => {}} />,
    )

    const row = await rowFor('vacuum.selectedAreas')
    expect(row.current).toBe('Kuchnia')
    expect(row.target).toBe('Kuchnia, Salon')
    expect(row.status).toBe('change')
  })

  it('names a room by what an administrator called it, in both columns, and still compares the device tokens', async () => {
    serveDevices([vacuumDetail(['Kuchnia'])])
    server.use(http.get(`/api/devices/${vacuumId}/area-labels`, () => HttpResponse.json({ labels: { Kuchnia: 'Galley' } })))
    render(
      <ScenePreviewDialog open scene={scene([tokenSetAction('a1', ['Kuchnia', 'Salon'])])} onClose={() => {}} />,
    )

    await screen.findByText('Galley, Salon')
    const row = await rowFor('vacuum.selectedAreas')
    expect(row.current).toBe('Galley')
    expect(row.target).toBe('Galley, Salon')
    expect(row.status).toBe('change')
  })

  it('reads a whole-home scene action as a change from a narrower current selection', async () => {
    serveDevices([vacuumDetail(['Kuchnia'])])
    render(<ScenePreviewDialog open scene={scene([tokenSetAction('a1', [])])} onClose={() => {}} />)

    const row = await rowFor('vacuum.selectedAreas')
    expect(row.current).toBe('Kuchnia')
    expect(row.target).toBe('All')
    expect(row.status).toBe('change')
  })

  it('calls the same set of rooms a no-op whatever order the two sides list them in', async () => {
    serveDevices([vacuumDetail(['Salon', 'Kuchnia'])])
    render(
      <ScenePreviewDialog open scene={scene([tokenSetAction('a1', ['Kuchnia', 'Salon'])])} onClose={() => {}} />,
    )

    const row = await rowFor('vacuum.selectedAreas')
    expect(row.status).toBe('no-op')
  })

  it('does not mistake a room named like the joined text for the set it renders as', async () => {
    serveDevices([vacuumDetail(['Kuchnia, Salon'])])
    render(
      <ScenePreviewDialog open scene={scene([tokenSetAction('a1', ['Kuchnia', 'Salon'])])} onClose={() => {}} />,
    )

    const row = await rowFor('vacuum.selectedAreas')
    expect(row.status).toBe('change')
  })

  it('renders "Not set" when the canonical key has no value, and never calls that a no-op', async () => {
    serveDevices([
      deviceDetail({
        id: lightId,
        friendlyName: 'Living Room Light',
        deviceType: 'Light',
        state: null,
        availabilityDescriptor: {
          deviceType: CanonicalDeviceType.Light,
          capabilities: [
            { key: 'light.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Power' },
          ],
        },
        canonicalState: { 'light.isOn': null },
      }),
    ])
    render(
      <ScenePreviewDialog
        open
        scene={scene([toggleAction('a1', lightId, 'Living Room Light', 'light.isOn', true)])}
        onClose={() => {}}
      />,
    )

    const row = await rowFor('light.isOn')
    expect(row.current).toBe('Not set')
    expect(row.status).toBe('change')
  })
})

describe('ScenePreviewDialog (actions on removed devices)', () => {
  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('lists every action of a scene whose devices were all removed as skipped, and reads nothing for them', async () => {
    const bulk = vi.spyOn(apiClient.devices, 'getTypedDevicesBulk')
    const areaLabels = vi.spyOn(apiClient.devices, 'getAreaLabels')
    render(
      <ScenePreviewDialog
        open
        scene={scene([
          { ...toggleAction('a1', lightId, 'Living Room Light', 'light.isOn', true), deviceMissing: true },
          { ...tokenSetAction('a2', ['Kuchnia']), deviceMissing: true },
        ])}
        onClose={() => {}}
      />,
    )

    const light = await rowFor('light.isOn')
    expect(light.device).toBe('Removed device')
    expect(light.status).toBe('Skipped: device removed')
    expect((await rowFor('vacuum.selectedAreas')).status).toBe('Skipped: device removed')
    expect(bulk).not.toHaveBeenCalled()
    expect(areaLabels).not.toHaveBeenCalled()
  })

  it('previews the rest of the scene as before', async () => {
    serveDevices([lightDetail()])
    render(
      <ScenePreviewDialog
        open
        scene={scene([
          toggleAction('a1', lightId, 'Living Room Light', 'light.isOn', false),
          { ...tokenSetAction('a2', ['Kuchnia']), deviceMissing: true },
        ])}
        onClose={() => {}}
      />,
    )

    expect((await rowFor('light.isOn')).status).toBe('change')
    expect((await rowFor('vacuum.selectedAreas')).status).toBe('Skipped: device removed')
  })
})
