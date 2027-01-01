import { act, fireEvent, render as renderBare, screen, waitFor } from '@testing-library/react'
import { QueryClientProvider } from '@tanstack/react-query'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, it, expect, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { render } from '../../../../test/render'
import { server } from '../../../../test/server'
import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import { RoomDeviceCard } from './RoomDeviceCard'
import * as media from '../../../devices/camera/useCameraMedia'
import { useCriticalConfirmationStore } from '../../../devices/critical/criticalConfirmation'
import { queryClient } from '../../../../lib/queryClient'
import { queryKeys } from '../../../../lib/queryKeys'
import { RemovedTargetReportContext } from '../../../widget-sdk/react/removedTargetReport'
import { settleQueries } from '../../../../test/settle'

function coverDevice(canControl = true): TypedDeviceSummary {
  return {
    id: 'curtain-1',
    deviceType: 'Cover',
    friendlyName: 'Bedroom Curtains',
    availability: 'Online',
    roomId: 'r1',
    freshness: 'fresh',
    lastSeenAtUtc: '2026-06-19T00:00:00Z',
    effectiveAccess: { deviceId: 'curtain-1', canView: true, canControl, resolutionSource: 'RolePermissions', overrideMode: null },
    availabilityDescriptor: {
      capabilities: [
        { key: 'cover.position', kind: 'Number', controllable: true, label: 'Position', min: 0, max: 100 },
        { key: 'cover.state', kind: 'Enum', controllable: true, label: 'State', allowedTokens: ['open', 'close', 'stop'] },
      ],
    },
    canonicalState: { 'cover.position': { kind: 'Number', number: 100 }, 'cover.state': { kind: 'Enum', text: 'open' } },
  } as unknown as TypedDeviceSummary
}

function lightDevice(): TypedDeviceSummary {
  return {
    id: 'lamp-1',
    deviceType: 'Light',
    friendlyName: 'Bedside Lamp',
    availability: 'Online',
    roomId: 'r1',
    freshness: 'fresh',
    lastSeenAtUtc: '2026-06-19T00:00:00Z',
    effectiveAccess: { deviceId: 'lamp-1', canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    availabilityDescriptor: {
      capabilities: [
        { key: 'light.isOn', kind: 'Toggle', controllable: true, label: 'Power' },
        { key: 'light.brightness', kind: 'Number', controllable: true, label: 'Brightness', min: 0, max: 100, unit: 'percent' },
      ],
    },
    canonicalState: { 'light.isOn': { kind: 'Toggle', toggle: true }, 'light.brightness': { kind: 'Number', number: 80 } },
  } as unknown as TypedDeviceSummary
}

describe('RoomDeviceCard', () => {
  it('renders the device name and an enabled control for a non-light device (no light-only gate)', () => {
    render(<RoomDeviceCard device={coverDevice(true)} />)
    expect(screen.getByText('Bedroom Curtains')).toBeInTheDocument()
    const expand = screen.getByRole('button', { name: /expand details/i })
    expect(expand).toBeInTheDocument()
    expect(screen.getByText('100 % open')).toBeInTheDocument()
  })

  it('disables the control when the user cannot control the device (canControl passthrough)', async () => {
    render(<RoomDeviceCard device={coverDevice(false)} />)
    await userEvent.click(screen.getByRole('button', { name: /expand details/i }))
    expect(await screen.findByRole('button', { name: /open/i })).toBeDisabled()
  })

  it('holds a camera back until asked, in the row and in the expanded panel', async () => {
    const spy = vi.spyOn(media, 'useCameraMedia')
    const camera = {
      id: 'cam-1',
      deviceType: 'Camera',
      friendlyName: 'Porch Camera',
      availability: 'Online',
      roomId: 'r1',
      freshness: 'fresh',
      lastSeenAtUtc: '2026-06-19T00:00:00Z',
      effectiveAccess: { deviceId: 'cam-1', canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
      availabilityDescriptor: { deviceType: 'Camera', capabilities: [] },
      canonicalState: {},
    } as unknown as TypedDeviceSummary

    const { container } = render(<RoomDeviceCard device={camera} />)

    expect(screen.getByRole('button', { name: 'Show preview of Porch Camera' })).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: /expand details/i }))
    expect(await screen.findByRole('button', { name: 'Show live view of Porch Camera' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^Show preview of / })).not.toBeInTheDocument()
    expect(container.querySelector('img, video')).toBeNull()
    expect(spy).not.toHaveBeenCalled()
  })

  it('shows the compact primary control when collapsed (light → compact, no full switch yet)', () => {
    render(<RoomDeviceCard device={lightDevice()} />)
    expect(screen.getByTestId('light-control-compact')).toBeInTheDocument()
    expect(screen.queryByRole('switch')).toBeNull()
  })

  it('says nothing beside its freshness chip about an offline lamp with no values', async () => {
    const offline = { ...lightDevice(), availability: 'Offline', freshness: 'offline', canonicalState: null } as TypedDeviceSummary

    render(<RoomDeviceCard device={offline} />)
    await userEvent.click(screen.getByRole('button', { name: /expand details/i }))

    expect(screen.getByText('offline')).toBeInTheDocument()
    expect(screen.queryByText('Unavailable')).not.toBeInTheDocument()
    expect(screen.queryByTestId('offline-badge')).not.toBeInTheDocument()
    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
  })

  it('reveals the full control on expand', async () => {
    render(<RoomDeviceCard device={lightDevice()} />)
    const expand = screen.getByRole('button', { name: /expand details/i })
    expect(expand).toHaveAttribute('aria-expanded', 'false')
    await userEvent.click(expand)
    expect(expand).toHaveAttribute('aria-expanded', 'true')
    expect(await screen.findByRole('switch')).toBeInTheDocument()
  })

  it('shows the raw vendor properties from the device detail once expanded, since the list item carries none', async () => {
    const lampId = '5b0e3f0a-6c1d-4e7a-9a52-2f7a8c3d9e11'
    const listItem = { ...lightDevice(), id: lampId, sourceId: 'lamp-src', roomId: null, unmappedProperties: [] } as TypedDeviceSummary
    server.use(
      http.get('/api/devices/bulk', () =>
        HttpResponse.json([{
          ...listItem,
          availabilityDescriptor: null,
          canonicalState: null,
          effectiveAccess: { ...listItem.effectiveAccess, deviceId: lampId },
          isControllable: true,
          state: null,
          capabilities: [],
          recentCommands: [],
          unmappedProperties: [
            { key: 'vendor_mode', displayName: 'Vendor mode', valueType: 'String', currentValue: 'eco', allowedValues: null, minValue: null, maxValue: null, isReadOnly: true, unit: null, description: null },
          ],
        }])),
    )

    render(<RoomDeviceCard device={listItem} />)
    expect(screen.queryByText(/Unmapped properties/)).toBeNull()
    await userEvent.click(screen.getByRole('button', { name: /expand details/i }))

    expect(await screen.findByText('Advanced / Unmapped properties (1)')).toBeInTheDocument()
  })

  describe('the raw properties of a card that was expanded', () => {
    const header = 'Advanced / Unmapped properties (1)'

    async function expandedThenClosing() {
      const id = '5b0e3f0a-6c1d-4e7a-9a52-2f7a8c3d9e13'
      const lamp = lightDevice()
      const device = { ...lamp, id, effectiveAccess: { ...lamp.effectiveAccess, deviceId: id }, sourceId: 'lamp-src', roomId: null, unmappedProperties: [] } as TypedDeviceSummary
      server.use(
        http.get('/api/devices/bulk', () =>
          HttpResponse.json([{
            ...device,
            availabilityDescriptor: null,
            canonicalState: null,
            isControllable: true,
            state: null,
            capabilities: [],
            recentCommands: [],
            unmappedProperties: [
              { key: 'vendor_mode', displayName: 'Vendor mode', valueType: 'String', currentValue: 'eco', allowedValues: null, minValue: null, maxValue: null, isReadOnly: true, unit: null, description: null },
            ],
          }])),
      )
      render(<RoomDeviceCard device={device} />)
      await userEvent.click(screen.getByRole('button', { name: /expand details/i }))
      await screen.findByText(header)
      fireEvent.click(screen.getByRole('button', { name: /collapse details/i }))
      return device
    }

    it('stay while the card closes', async () => {
      await expandedThenClosing()

      expect(screen.getByText(header)).toBeInTheDocument()
      await waitFor(() => expect(screen.queryByText(header)).not.toBeInTheDocument())
    })

    it('are there at once on reopening after the detail left the cache', async () => {
      const device = await expandedThenClosing()
      await waitFor(() => expect(screen.queryByText(header)).not.toBeInTheDocument())
      await settleQueries(queryClient)
      queryClient.removeQueries({ queryKey: queryKeys.typedDevice(device.id) })

      fireEvent.click(screen.getByRole('button', { name: /expand details/i }))

      expect(screen.getByText(header)).toBeInTheDocument()
      await settleQueries(queryClient)
    })
  })

  it('sends two commands in a row from the collapsed card without a push or a read', async () => {
    const lamp = lightDevice()
    let reads = 0
    let commands = 0
    server.use(
      http.get('/api/devices/bulk', () => {
        reads += 1
        return new HttpResponse(null, { status: 500 })
      }),
      http.post('/api/devices/:id/canonical-commands', () => {
        commands += 1
        return HttpResponse.json({
          commandLogId: '00000000-0000-4000-8000-000000000500',
          deviceId: lamp.id,
          commandName: 'canonical',
          status: 'Pending',
          failureReason: null,
          createdAtUtc: '2026-05-21T10:00:00Z',
          completedAtUtc: null,
        })
      }),
    )
    queryClient.setQueryData(queryKeys.typedDevices, [lamp])
    const user = userEvent.setup()
    render(<RoomDeviceCard device={lamp} />)
    const control = screen.getByTestId('light-control-compact').firstElementChild as HTMLElement

    await user.click(control)
    await waitFor(() => expect(commands).toBe(1))
    await settleQueries(queryClient)
    await user.click(control)

    await waitFor(() => expect(commands).toBe(2))
    expect(reads).toBe(0)
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('keeps a value being typed when a later read fails, but never for another device', async () => {
    const listItem = { ...lightDevice(), id: '5b0e3f0a-6c1d-4e7a-9a52-2f7a8c3d9e11', sourceId: 'lamp-src', roomId: null, unmappedProperties: [] } as TypedDeviceSummary
    const otherItem = { ...listItem, id: '5b0e3f0a-6c1d-4e7a-9a52-2f7a8c3d9e12' }
    let failing = false
    server.use(
      http.get('/api/devices/bulk', () =>
        failing
          ? new HttpResponse(null, { status: 500 })
          : HttpResponse.json([{
              ...listItem,
              availabilityDescriptor: null,
              canonicalState: null,
              effectiveAccess: { ...listItem.effectiveAccess, deviceId: listItem.id },
              isControllable: true,
              state: null,
              capabilities: [],
              recentCommands: [],
              unmappedProperties: [
                { key: 'vendor_name', displayName: 'Vendor name', valueType: 'String', currentValue: 'eco', allowedValues: null, minValue: null, maxValue: null, isReadOnly: false, unit: null, description: null },
              ],
            }])),
    )
    const user = userEvent.setup()
    const Card = ({ device }: { device: TypedDeviceSummary }) => (
      <QueryClientProvider client={queryClient}>
        <RoomDeviceCard device={device} />
      </QueryClientProvider>
    )
    const view = renderBare(<Card device={listItem} />)
    await user.click(screen.getByRole('button', { name: /expand details/i }))
    await user.click(await screen.findByText('Advanced / Unmapped properties (1)'))
    await user.type(screen.getByDisplayValue('eco'), ' mode')

    failing = true
    await act(async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.typedDevice(listItem.id) })
    })
    await settleQueries(queryClient)

    expect(queryClient.getQueryState(queryKeys.typedDevice(listItem.id))?.status).toBe('error')
    expect(screen.getByDisplayValue('eco mode')).toBeInTheDocument()

    view.rerender(<Card device={otherItem} />)
    await waitFor(
      () => expect(queryClient.getQueryState(queryKeys.typedDevice(otherItem.id))?.status).toBe('error'),
      { timeout: 5_000 },
    )
    await settleQueries(queryClient)

    expect(screen.queryByText(/Unmapped properties/)).not.toBeInTheDocument()
  })

  describe('a critical command', () => {
    const commands: unknown[] = []
    let dialogs = 0
    let stopCounting = () => {}

    function criticalLamp(): TypedDeviceSummary {
      const lamp = lightDevice()
      return {
        ...lamp,
        availabilityDescriptor: {
          deviceType: 'Light',
          capabilities: [{ key: 'light.isOn', kind: 'Toggle', controllable: true, label: 'Power', isCritical: true }],
        },
        canonicalState: { 'light.isOn': { kind: 'Toggle', toggle: false } },
      } as TypedDeviceSummary
    }

    beforeEach(() => {
      commands.length = 0
      dialogs = 0
      const seen = new Set<unknown>()
      stopCounting = useCriticalConfirmationStore.subscribe((state) => {
        for (const entry of state.queue) {
          if (seen.has(entry)) continue
          seen.add(entry)
          dialogs += 1
        }
      })
      server.use(
        http.get('/api/devices/bulk', () =>
          HttpResponse.json([{ ...criticalLamp(), sourceId: 'lamp', isControllable: true, state: null, capabilities: [], recentCommands: [], unmappedProperties: [] }])),
        http.post('/api/devices/:id/canonical-commands', async ({ request }) => {
          commands.push(await request.json())
          return HttpResponse.json({
            commandLogId: '00000000-0000-4000-8000-000000000500',
            deviceId: 'lamp-1',
            commandName: 'canonical',
            status: 'Pending',
            failureReason: null,
            createdAtUtc: '2026-05-21T10:00:00Z',
            completedAtUtc: null,
          })
        }),
      )
    })
    afterEach(() => stopCounting())

    it.each(['collapsed', 'expanded'] as const)('is asked about once and sent once from the %s card', async (state) => {
      const user = userEvent.setup()
      render(<RoomDeviceCard device={criticalLamp()} />)
      if (state === 'expanded') await user.click(screen.getByRole('button', { name: /expand details/i }))
      const control = state === 'expanded'
        ? await screen.findByTestId('device-toggle-input')
        : (screen.getByTestId('light-control-compact').firstElementChild as HTMLElement)

      await user.click(control)
      expect(commands).toEqual([])
      await user.click(await screen.findByRole('button', { name: 'Send' }))

      await waitFor(() => expect(commands).toHaveLength(1))
      await settleQueries(queryClient)
      expect(commands).toHaveLength(1)
      expect(dialogs).toBe(1)
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })

    it('is not sent after a decline', async () => {
      const user = userEvent.setup()
      render(<RoomDeviceCard device={criticalLamp()} />)
      await user.click(screen.getByRole('button', { name: /expand details/i }))
      await user.click(await screen.findByTestId('device-toggle-input'))
      await user.click(await screen.findByRole('button', { name: 'Cancel' }))

      await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
      await settleQueries(queryClient)
      expect(commands).toEqual([])
    })
  })

  describe('a device that is gone when the card is expanded', () => {
    it('is not reported to the widget slot, which would offer to remove the whole room widget', async () => {
      const report = vi.fn(() => () => {})
      server.use(http.get('/api/devices/bulk', () => HttpResponse.json([])))
      render(
        <RemovedTargetReportContext.Provider value={report}>
          <RoomDeviceCard device={lightDevice()} />
        </RemovedTargetReportContext.Provider>,
      )

      await userEvent.click(screen.getByRole('button', { name: /expand details/i }))
      await waitFor(() => expect(queryClient.getQueryState(queryKeys.typedDevice('lamp-1'))?.status).toBe('error'))
      await settleQueries(queryClient)

      expect(report).not.toHaveBeenCalled()
    })
  })
})
