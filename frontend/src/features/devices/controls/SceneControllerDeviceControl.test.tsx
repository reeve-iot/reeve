import { screen, act } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { render } from '../../../test/render'
import { describe, it, expect, beforeEach } from 'vitest'
import { queryClient } from '../../../lib/queryClient'
import { server } from '../../../test/server'
import { settleQueries } from '../../../test/settle'
import { SceneControllerDeviceControl } from './SceneControllerDeviceControl'
import type { TypedSceneControllerDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { canonicalCapabilityCatalog, sceneControllerDeviceSchema } from '../../../contracts/generated/canonicalDevices'

const mockDevice: TypedSceneControllerDevice = {
  id: 'test-scene',
  deviceType: 'SceneController',
  sourceId: 'src-1',
  friendlyName: 'Bedroom Remote',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-07-20T18:00:00Z',
  lastSeenAtUtc: '2026-07-20T18:00:00Z',
  freshness: 'Fresh',
  isControllable: false,
  effectiveAccess: {
    deviceId: 'test-scene',
    canView: true,
    canControl: false,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [],
}

const batteryLevelCap: CapabilityAvailability = {
  key: 'scenecontroller.batteryLevel',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'Battery level',
  unit: 'percent',
  min: 0,
  max: 100,
}
const batteryLowCap: CapabilityAvailability = {
  key: 'scenecontroller.batteryLow',
  kind: CapabilityKind.Toggle,
  controllable: false,
  label: 'Battery low',
}
function channelsCap(channelLabels: { index: number; label: string }[]): CapabilityAvailability {
  return {
    key: 'scenecontroller.channels',
    kind: CapabilityKind.Channel,
    controllable: false,
    label: 'Buttons',
    channels: channelLabels.map(({ index, label }) => ({
      number: index, sourceId: null, label, controllable: false,
    })),
  }
}

function sceneDevice(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null> = {},
): TypedSceneControllerDevice {
  return {
    ...mockDevice,
    availabilityDescriptor: { deviceType: 'SceneController', capabilities },
    canonicalState,
  }
}

describe('SceneController capability catalog', () => {
  it('is no longer empty — exposes battery + per-button channel capabilities', () => {
    const keys = canonicalCapabilityCatalog.SceneController.map((c) => c.key)
    expect(canonicalCapabilityCatalog.SceneController.length).toBeGreaterThan(0)
    expect(keys).toEqual(
      expect.arrayContaining([
        'scenecontroller.batteryLevel',
        'scenecontroller.batteryLow',
        'scenecontroller.channels',
      ]),
    )
  })

  it('declares scenecontroller.batteryLevel as a percent Number and scenecontroller.channels as a Channel', () => {
    const battery = canonicalCapabilityCatalog.SceneController.find((c) => c.key === 'scenecontroller.batteryLevel')
    const channels = canonicalCapabilityCatalog.SceneController.find((c) => c.key === 'scenecontroller.channels')
    expect(battery?.kind).toBe(CapabilityKind.Number)
    expect(battery && 'unit' in battery ? battery.unit : undefined).toBe('percent')
    expect(channels?.kind).toBe(CapabilityKind.Channel)
  })
})

describe('sceneControllerDeviceSchema', () => {
  it('accepts a device carrying battery + button-channel fields', () => {
    const parsed = sceneControllerDeviceSchema.safeParse({
      id: '11111111-1111-1111-1111-111111111111',
      sourceId: 'node-323:0',
      friendlyName: 'Bedroom Remote',
      type: 'SceneController',
      online: true,
      lastUpdateUtc: '2026-07-20T18:00:00Z',
      batteryLevel: 88,
      batteryLow: false,
      buttons: [
        { index: 0, label: 'Top' },
        { index: 1, label: 'Bottom' },
      ],
    })
    expect(parsed.success).toBe(true)
  })
})

let storedEvents: Record<string, unknown>[] = []
let requestedEventsUrl: URL | null = null
let requestedRotations: (string | null)[] = []

function storedPress(buttonIndex: number | null, eventType: string, occurredAtUtc: string, id: string) {
  return { id, deviceId: '22222222-2222-4222-8222-222222222222', eventType, buttonIndex, occurredAtUtc }
}

describe('SceneControllerDeviceControl', () => {
  beforeEach(() => {
    storedEvents = []
    requestedEventsUrl = null
    requestedRotations = []
    server.use(
      http.get('/api/events', ({ request }) => {
        requestedEventsUrl = new URL(request.url)
        const rotations = requestedEventsUrl.searchParams.get('rotations')
        requestedRotations.push(rotations)
        return HttpResponse.json(storedEvents.filter((row) =>
          rotations === null || (row.eventType === 'dial.rotated') === (rotations === 'latestPerButton')))
      }),
    )
  })

  describe('battery chip', () => {
    it('renders the battery percentage chip from scenecontroller.batteryLevel', () => {
      render(
        <SceneControllerDeviceControl
          device={sceneDevice([batteryLevelCap], {
            'scenecontroller.batteryLevel': { kind: CapabilityKind.Number, number: 42 },
          })}
        />,
      )
      expect(screen.getByText('Battery 42 %')).toBeInTheDocument()
    })

    it('rounds the battery percentage to a whole number', () => {
      render(
        <SceneControllerDeviceControl
          device={sceneDevice([batteryLevelCap], {
            'scenecontroller.batteryLevel': { kind: CapabilityKind.Number, number: 87.6 },
          })}
        />,
      )
      expect(screen.getByText('Battery 88 %')).toBeInTheDocument()
    })

    it('uses the error color when scenecontroller.batteryLow is set', () => {
      const { container } = render(
        <SceneControllerDeviceControl
          device={sceneDevice([batteryLevelCap, batteryLowCap], {
            'scenecontroller.batteryLevel': { kind: CapabilityKind.Number, number: 5 },
            'scenecontroller.batteryLow': { kind: CapabilityKind.Toggle, toggle: true },
          })}
        />,
      )
      expect(screen.getByText('Battery 5 %')).toBeInTheDocument()
      expect(container.querySelector('.MuiChip-colorError')).toBeInTheDocument()
    })

    it('does NOT render a battery chip when the descriptor omits battery', () => {
      render(
        <SceneControllerDeviceControl
          device={sceneDevice([channelsCap([{ index: 0, label: 'Top' }])])}
        />,
      )
      expect(screen.queryByLabelText(/^Battery:/)).toBeNull()
    })

    it('renders a low-only chip when only scenecontroller.batteryLow is present and true', () => {
      render(
        <SceneControllerDeviceControl
          device={sceneDevice([batteryLowCap], {
            'scenecontroller.batteryLow': { kind: CapabilityKind.Toggle, toggle: true },
          })}
        />,
      )
      expect(screen.getByLabelText('Battery low')).toBeInTheDocument()
    })
  })

  describe('dial', () => {
    const rotate = (steps: number) =>
      act(() => {
        window.dispatchEvent(
          new CustomEvent(`reeve:deviceEvent:${mockDevice.id}`, {
            detail: {
              deviceId: mockDevice.id,
              eventType: 'dial.rotated',
              payload: { buttonIndex: 2, steps },
              occurredAtUtc: new Date().toISOString(),
            },
          }),
        )
      })

    it('says how far the dial turned under its own channel', () => {
      render(<SceneControllerDeviceControl device={sceneDevice([channelsCap([{ index: 2, label: 'Dial 1' }])])} />)

      rotate(3)

      expect(screen.getByText('Dial 1')).toBeInTheDocument()
      expect(screen.getByText('Rotated +3')).toBeInTheDocument()
    })

    it('names the dial by its channel label where no row carries it', () => {
      render(<SceneControllerDeviceControl compact device={sceneDevice([channelsCap([{ index: 2, label: 'Dial 1' }])])} />)

      rotate(-2)

      expect(screen.getByText('Dial 1 · Rotated -2')).toBeInTheDocument()
    })

    it('shows the last rotation of the device', () => {
      render(
        <SceneControllerDeviceControl
          compact
          device={{
            ...sceneDevice([channelsCap([{ index: 2, label: 'Dial 1' }])]),
            lastRotation: { occurredAtUtc: '2026-07-20T18:00:00Z', buttonIndex: 2, steps: 4 },
          }}
        />,
      )

      expect(screen.getByText('Dial 1 · Rotated +4')).toBeInTheDocument()
    })

    it('reads presses and each button\'s newest rotation apart and shows both', async () => {
      storedEvents = [
        storedPress(0, 'button.hold', '2026-07-20T16:00:00Z', '33333333-3333-4333-8333-333333333331'),
        { ...storedPress(2, 'dial.rotated', '2026-07-20T18:00:00Z', '33333333-3333-4333-8333-333333333332'), steps: -1 },
      ]
      render(
        <SceneControllerDeviceControl
          device={sceneDevice([channelsCap([{ index: 0, label: 'Top' }, { index: 2, label: 'Dial 1' }])])}
        />,
      )

      expect(await screen.findByText('Hold')).toBeInTheDocument()
      expect(await screen.findByText('Rotated -1')).toBeInTheDocument()
      expect([...requestedRotations].sort()).toEqual(['exclude', 'latestPerButton'])
    })

    it('shows the dial last used when the remote reports it', () => {
      render(
        <SceneControllerDeviceControl
          device={sceneDevice(
            [{ key: 'scenecontroller.lastUsedDial', kind: CapabilityKind.Number, controllable: false, label: 'Last used dial' }],
            { 'scenecontroller.lastUsedDial': { kind: CapabilityKind.Number, number: 2 } },
          )}
        />,
      )

      expect(screen.getByText('Last used dial: 2')).toBeInTheDocument()
    })
  })

  describe('per-button tiles (scenecontroller.channels)', () => {
    it('renders channelLabels declarations without channels', () => {
      render(<SceneControllerDeviceControl device={sceneDevice([{
        key: 'scenecontroller.channels', kind: CapabilityKind.Channel, controllable: false, label: 'Buttons',
        channelLabels: [{ index: 7, label: 'Top' }],
      }])} />)
      expect(screen.getByText('Top')).toBeInTheDocument()
    })

    it('renders one tile per button using the channelLabels labels', async () => {
      render(
        <SceneControllerDeviceControl
          device={sceneDevice([
            channelsCap([
              { index: 0, label: 'Top' },
              { index: 1, label: 'Bottom' },
            ]),
          ])}
        />,
      )
      expect(screen.getByText('Top')).toBeInTheDocument()
      expect(screen.getByText('Bottom')).toBeInTheDocument()
      expect(await screen.findAllByText('No recent events')).toHaveLength(2)
    })

    it('seeds each button from its newest stored press, not from the device-wide latest', async () => {
      storedEvents = [
        storedPress(1, 'button.doubleClick', '2026-07-20T17:00:00Z', '33333333-3333-4333-8333-333333333331'),
        storedPress(0, 'button.hold', '2026-07-20T16:00:00Z', '33333333-3333-4333-8333-333333333332'),
        storedPress(1, 'button.singleClick', '2026-07-20T15:00:00Z', '33333333-3333-4333-8333-333333333333'),
      ]
      render(
        <SceneControllerDeviceControl
          device={sceneDevice([channelsCap([{ index: 0, label: 'Top' }, { index: 1, label: 'Bottom' }])])}
        />,
      )

      expect(await screen.findByText('Double click')).toBeInTheDocument()
      expect(screen.getByText('Hold')).toBeInTheDocument()
      expect(screen.queryByText('Single click')).toBeNull()
      expect(screen.queryByText('No recent events')).toBeNull()
      expect(requestedEventsUrl?.searchParams.get('deviceId')).toBe(mockDevice.id)
    })

    it('does not call a dial rotation a press', async () => {
      storedEvents = [storedPress(0, 'dial.rotated', '2026-07-20T16:00:00Z', '33333333-3333-4333-8333-333333333331')]
      render(
        <SceneControllerDeviceControl
          showExtraInfo={false}
          device={sceneDevice([channelsCap([{ index: 0, label: 'Top' }])])}
        />,
      )

      expect(await screen.findByText('Dial rotated')).toBeInTheDocument()
    })

    it('lets a live press replace the stored one for its button', async () => {
      storedEvents = [storedPress(0, 'button.hold', '2026-07-20T16:00:00Z', '33333333-3333-4333-8333-333333333331')]
      render(<SceneControllerDeviceControl device={sceneDevice([channelsCap([{ index: 0, label: 'Top' }])])} />)
      expect(await screen.findByText('Hold')).toBeInTheDocument()

      act(() => {
        window.dispatchEvent(
          new CustomEvent(`reeve:deviceEvent:${mockDevice.id}`, {
            detail: {
              deviceId: mockDevice.id,
              eventType: 'button.tripleClick',
              payload: { buttonIndex: 0 },
              occurredAtUtc: new Date().toISOString(),
            },
          }),
        )
      })

      expect(screen.getByText('Triple click')).toBeInTheDocument()
      expect(screen.queryByText('Hold')).toBeNull()
    })

    it('uses the channel capability label as the group header', () => {
      render(
        <SceneControllerDeviceControl
          device={sceneDevice([channelsCap([{ index: 0, label: 'Top' }])])}
        />,
      )
      expect(screen.getByText('Buttons')).toBeInTheDocument()
    })

    it('falls back to `Button N` when a channel label is blank', () => {
      render(
        <SceneControllerDeviceControl
          device={sceneDevice([
            channelsCap([
              { index: 0, label: '' },
              { index: 2, label: '' },
            ]),
          ])}
        />,
      )
      expect(screen.getByText('Button 1')).toBeInTheDocument()
      expect(screen.getByText('Button 3')).toBeInTheDocument()
    })

    it('renders the button-less fallback tile when scenecontroller.channels is absent', () => {
      render(<SceneControllerDeviceControl device={sceneDevice([batteryLevelCap], {
        'scenecontroller.batteryLevel': { kind: CapabilityKind.Number, number: 42 },
      })} />)
      expect(screen.getByText('Scene controller')).toBeInTheDocument()
      expect(screen.getByText('Waiting for events…')).toBeInTheDocument()
    })
  })

  describe('compact view', () => {
    it('shows the battery chip alongside the latest-event label', async () => {
      render(
        <SceneControllerDeviceControl
          compact
          device={sceneDevice([batteryLevelCap], {
            'scenecontroller.batteryLevel': { kind: CapabilityKind.Number, number: 42 },
          })}
        />,
      )
      expect(screen.getByText('Battery 42 %')).toBeInTheDocument()
      expect(await screen.findByText('No recent events')).toBeInTheDocument()
    })

    it('names the newest press from the device summary without reading the event history', async () => {
      render(
        <SceneControllerDeviceControl
          compact
          device={{ ...sceneDevice([]), lastEvent: { occurredAtUtc: '2026-07-20T17:00:00Z', buttonIndex: 1 } }}
        />,
      )

      expect(await screen.findByText('Button 2 pressed')).toBeInTheDocument()
      await settleQueries(queryClient)
      expect(requestedEventsUrl).toBeNull()
    })
  })

  describe('unrecognised events are resident-safe when showExtraInfo is false', () => {
    const RAW_TOKEN_PATTERN = /\b\w+\.\w+\b/
    const RAW_PRODUCER_PAYLOAD = '{"action":"button_3_hold"}'

    function dispatchEvent(eventType: string, payload: Record<string, unknown>) {
      act(() => {
        window.dispatchEvent(
          new CustomEvent(`reeve:deviceEvent:${mockDevice.id}`, {
            detail: {
              deviceId: mockDevice.id,
              eventType,
              payload,
              occurredAtUtc: new Date().toISOString(),
            },
          }),
        )
      })
    }

    it('shows a neutral phrase instead of the producer payload for a `raw` event', () => {
      const { container } = render(
        <SceneControllerDeviceControl
          showExtraInfo={false}
          device={sceneDevice([channelsCap([{ index: 0, label: 'Top' }])])}
        />,
      )
      dispatchEvent('raw', { buttonIndex: 0, raw: RAW_PRODUCER_PAYLOAD })

      expect(container.textContent).not.toContain(RAW_PRODUCER_PAYLOAD)
      expect(container.textContent).not.toContain('Raw:')
      expect(container.textContent).not.toMatch(RAW_TOKEN_PATTERN)
      expect(screen.getByText('Button pressed')).toBeInTheDocument()
    })

    it('shows a neutral phrase instead of the canonical token for an unrecognised eventType', () => {
      const { container } = render(
        <SceneControllerDeviceControl
          showExtraInfo={false}
          device={sceneDevice([channelsCap([{ index: 0, label: 'Top' }])])}
        />,
      )
      dispatchEvent('vendor.somethingNew', { buttonIndex: 0 })

      expect(container.textContent).not.toContain('vendor.somethingNew')
      expect(container.textContent).not.toMatch(RAW_TOKEN_PATTERN)
      expect(screen.getByText('Button pressed')).toBeInTheDocument()
    })

    it('names the button in the whole-device chip when no per-button tile carries it', () => {
      const { container } = render(<SceneControllerDeviceControl showExtraInfo={false} device={sceneDevice([])} />)
      dispatchEvent('raw', { buttonIndex: 2, raw: RAW_PRODUCER_PAYLOAD })

      expect(container.textContent).not.toContain(RAW_PRODUCER_PAYLOAD)
      expect(screen.getByText('Button 3 pressed')).toBeInTheDocument()
    })

    it('falls back to a button-less neutral phrase when the payload carries no buttonIndex', () => {
      const { container } = render(<SceneControllerDeviceControl showExtraInfo={false} device={sceneDevice([])} />)
      dispatchEvent('raw', { raw: RAW_PRODUCER_PAYLOAD })

      expect(container.textContent).not.toContain(RAW_PRODUCER_PAYLOAD)
      expect(screen.getByText('Activity reported')).toBeInTheDocument()
    })

    it('is neutral on the compact resident surface too (dashboard / room widgets)', () => {
      const { container } = render(
        <SceneControllerDeviceControl compact showExtraInfo={false} device={sceneDevice([])} />,
      )
      dispatchEvent('raw', { buttonIndex: 1, raw: RAW_PRODUCER_PAYLOAD })

      expect(container.textContent).not.toContain(RAW_PRODUCER_PAYLOAD)
      expect(screen.getByText('Button 2 pressed')).toBeInTheDocument()
    })

    it('still shows the raw producer payload on the operator surface (showExtraInfo defaults to true)', () => {
      render(<SceneControllerDeviceControl device={sceneDevice([])} />)
      dispatchEvent('raw', { buttonIndex: 0, raw: RAW_PRODUCER_PAYLOAD })

      expect(screen.getByText(`Raw: ${RAW_PRODUCER_PAYLOAD}`)).toBeInTheDocument()
    })

    it('leaves the recognised token arms unchanged on a resident surface', () => {
      render(<SceneControllerDeviceControl showExtraInfo={false} device={sceneDevice([])} />)
      dispatchEvent('button.doubleClick', { buttonIndex: 1 })

      expect(screen.getByText('Double click (button 2)')).toBeInTheDocument()
    })
  })
})
