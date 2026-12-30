import { act, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, it, expect, vi } from 'vitest'
import { render } from '../../../test/render'
import { buildUser, roomsFixture, testIds } from '../../../test/fixtures'
import { server } from '../../../test/server'
import { http, HttpResponse } from 'msw'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { useAuthStore } from '../../auth/authStore'
import type { RoomSummaryWidget as RoomSummaryWidgetType } from '../types'
import { BASIC_AVAILABILITY_REFETCH_MS } from '../../devices/typedDevicesQuery'
import { RoomSummaryWidget } from './RoomSummaryWidget'

describe('RoomSummaryWidget', () => {
  const widget: RoomSummaryWidgetType = {
    id: 'test-room',
    type: 'room',
    label: null,
    roomId: testIds.kitchenRoom,
  }

  it('renders room devices', async () => {
    render(<RoomSummaryWidget widget={widget} />)
    expect(await screen.findByText(/Kitchen Light/i)).toBeInTheDocument()
  })

  it('renders each device with its control inline (no light-only gate)', async () => {
    render(<RoomSummaryWidget widget={widget} />)
    expect(await screen.findByTestId('light-control-compact')).toBeInTheDocument()
  })

  it('shows the lights rollup tile', async () => {
    render(<RoomSummaryWidget widget={widget} />)
    expect(await screen.findByText(/^Lights$/i)).toBeInTheDocument()
  })

  it('shows loading state initially', () => {
    render(<RoomSummaryWidget widget={widget} />)
    expect(screen.getByRole('progressbar')).toBeInTheDocument()
  })

  it('shows empty state when no devices in room', async () => {
    const attic = { id: '33333333-3333-4333-8333-333333333333', name: 'Attic', sortOrder: 3, icon: null, deviceCount: 0 }
    server.use(http.get('/api/rooms', () => HttpResponse.json([...roomsFixture, attic])))
    render(<RoomSummaryWidget widget={{ ...widget, roomId: attic.id }} />)
    expect(await screen.findByText(/No devices/i)).toBeInTheDocument()
  })

  it('says the room was deleted when the household no longer has it', async () => {
    render(<RoomSummaryWidget widget={{ ...widget, roomId: '44444444-4444-4444-8444-444444444444' }} />)
    expect(await screen.findByText(/This room was deleted/)).toBeInTheDocument()
    expect(screen.queryByText(/No devices/i)).not.toBeInTheDocument()
  })

  it('says a widget with no room picked is not set up, not that its room was deleted', async () => {
    render(<RoomSummaryWidget widget={{ ...widget, roomId: '' }} />)
    expect(await screen.findByText('This widget is not set up yet. Edit the dashboard to pick a room.')).toBeInTheDocument()
    await waitFor(() => expect(queryClient.getQueryState(queryKeys.rooms)?.status).toBe('success'))
    expect(screen.queryByText(/This room was deleted/)).not.toBeInTheDocument()
  })

  describe('scenes', () => {
    afterEach(() => vi.restoreAllMocks())

    it('are listed for a role that may run them', async () => {
      useAuthStore.setState({ user: buildUser(['devices.view', 'scenes.control']), status: 'authenticated' })
      const listSpy = vi.spyOn(apiClient.scenes, 'list')
      render(<RoomSummaryWidget widget={widget} />)
      await screen.findByText(/Kitchen Light/i)
      expect(listSpy).toHaveBeenCalled()
    })

    it('report a scene that did not fully apply instead of passing it off as done', async () => {
      useAuthStore.setState({ user: buildUser(['devices.view', 'scenes.control']), status: 'authenticated' })
      const sceneId = '99999999-9999-4999-8999-999999999999'
      const sceneSummary = { id: sceneId, name: 'Dinner', icon: null, color: null, isEnabled: true }
      vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([sceneSummary] as never)
      vi.spyOn(apiClient.scenes, 'get').mockResolvedValue({
        ...sceneSummary,
        actions: [{ deviceId: testIds.kitchenLight, capabilityKey: 'light.isOn', targetValueJson: '{}' }],
      } as never)
      vi.spyOn(apiClient.scenes, 'activate').mockResolvedValue({
        dispatchedActionCount: 1,
        skippedActions: [{ deviceId: testIds.kitchenLight, capabilityKey: 'light.isOn', reason: 'DeviceOffline', detail: 'offline' }],
      })
      const notices: Array<{ title?: string; message: string; level: string }> = []
      const listener = (event: Event) => notices.push((event as CustomEvent<{ title?: string; message: string; level: string }>).detail)
      window.addEventListener('reeve:notification', listener)
      try {
        render(<RoomSummaryWidget widget={widget} />)
        await setupUser().click(await screen.findByRole('button', { name: /Dinner/ }))

        await vi.waitFor(() => expect(notices).toContainEqual(expect.objectContaining({
          title: 'Scene', message: 'Scene partly activated — 1 device offline', level: 'warning',
        })))
      } finally {
        window.removeEventListener('reeve:notification', listener)
      }
    })

    it('are not requested for a role that may not run them', async () => {
      useAuthStore.setState({ user: buildUser(['devices.view']), status: 'authenticated' })
      const listSpy = vi.spyOn(apiClient.scenes, 'list')
      render(<RoomSummaryWidget widget={widget} />)
      await screen.findByText(/Kitchen Light/i)
      expect(listSpy).not.toHaveBeenCalled()
    })
  })

  describe('a safety sensor that stops answering', () => {
    const leakKey = 'sensor.leakDetected'
    const leakState = (toggle: boolean) => ({ [leakKey]: { kind: CapabilityKind.Toggle, toggle } })

    function leakSensor(overrides: Partial<TypedDeviceSummary> = {}): TypedDeviceSummary {
      const id = '55555555-5555-4555-8555-555555555555'
      return {
        id,
        deviceType: 'Sensor',
        sourceId: 'leak-1',
        friendlyName: 'Sink leak sensor',
        roomId: testIds.kitchenRoom,
        roomName: 'Kitchen',
        availability: 'Online',
        capturedAtUtc: '2026-03-31T18:00:00Z',
        lastSeenAtUtc: '2026-03-31T18:00:00Z',
        freshness: 'fresh',
        silent: false,
        isControllable: false,
        effectiveAccess: { deviceId: id, canView: true, canControl: false, resolutionSource: 'RolePermissions', overrideMode: null },
        unmappedProperties: [],
        availabilityDescriptor: {
          deviceType: 'Sensor',
          capabilities: [{ key: leakKey, kind: CapabilityKind.Toggle, controllable: false, label: 'Leak' }],
        },
        canonicalState: leakState(false),
        ...overrides,
      } as TypedDeviceSummary
    }

    const statusBand = () => within(screen.getByLabelText('Room status'))
    const patchSensor = (patch: Partial<TypedDeviceSummary>) =>
      act(() => {
        queryClient.setQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) => current?.map((device) => ({ ...device, ...patch }) as TypedDeviceSummary))
      })

    afterEach(() => vi.restoreAllMocks())

    it('loses "All clear" when it goes offline on an open page', async () => {
      vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([leakSensor()])
      render(<RoomSummaryWidget widget={widget} />)
      expect(await screen.findByText('All clear')).toBeInTheDocument()

      patchSensor({ availability: 'Offline' })

      expect(await screen.findByText('1 sensor unavailable')).toBeInTheDocument()
      expect(statusBand().queryByText('All clear')).not.toBeInTheDocument()
      expect(statusBand().queryByText('All online')).not.toBeInTheDocument()
      expect(statusBand().getByText('1 unavailable')).toBeInTheDocument()
    })

    it.each([
      { name: 'silent', sensor: leakSensor({ silent: true, freshness: 'stale' }) },
      { name: 'online but never reported', sensor: leakSensor({ canonicalState: null, capturedAtUtc: null, lastSeenAtUtc: null }) },
    ])('stays in the Safety tile as unavailable: $name', async ({ sensor }) => {
      vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([sensor])
      render(<RoomSummaryWidget widget={widget} />)

      expect(await screen.findByText('1 sensor unavailable')).toBeInTheDocument()
      expect(statusBand().queryByText('All clear')).not.toBeInTheDocument()
    })

    const offlineInTheList = () => leakSensor({ availability: 'Offline', freshness: 'offline', availabilityDescriptor: null, canonicalState: null })
    const leakDetail = () => ({
      ...offlineInTheList(),
      capabilities: [{ capabilityKey: leakKey, displayName: 'Leak', friendlyName: null, isControllable: false, unit: null, allowedValues: null }],
    }) as TypedDeviceDetail

    it('stays in the Safety tile when it is offline as the page loads and the list no longer describes it', async () => {
      vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([offlineInTheList()])
      const details = vi.spyOn(apiClient.devices, 'getTypedDevicesBulk').mockResolvedValue([leakDetail()])
      render(<RoomSummaryWidget widget={widget} />)

      expect(await screen.findByText('1 sensor unavailable')).toBeInTheDocument()
      expect(details).toHaveBeenCalledExactlyOnceWith([leakSensor().id])
    })

    it('reads no details for a room whose sensors are all described', async () => {
      vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([leakSensor()])
      const details = vi.spyOn(apiClient.devices, 'getTypedDevicesBulk')
      render(<RoomSummaryWidget widget={widget} />)

      expect(await screen.findByText('All clear')).toBeInTheDocument()
      expect(details).not.toHaveBeenCalled()
    })

    it('keeps showing the alarm it raised before it died', async () => {
      vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([leakSensor({ canonicalState: leakState(true) })])
      render(<RoomSummaryWidget widget={widget} />)
      expect(await screen.findByText('Alarm')).toBeInTheDocument()

      patchSensor({ availability: 'Offline' })

      expect(await screen.findByText('1 unavailable')).toBeInTheDocument()
      expect(statusBand().getByText('Alarm')).toBeInTheDocument()
    })

    it('says a quiet but healthy room is online', async () => {
      vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([leakSensor({ freshness: 'stale' })])
      render(<RoomSummaryWidget widget={widget} />)
      expect(await screen.findByText('All clear')).toBeInTheDocument()
      expect(statusBand().getByText('All online')).toBeInTheDocument()
    })

    describe('while nobody touches the page', () => {
      beforeEach(() => {
        vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval'], shouldAdvanceTime: true })
      })
      afterEach(() => vi.useRealTimers())

      it('is found in the details once a read of them that failed is repeated', async () => {
        vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([offlineInTheList()])
        const details = vi.spyOn(apiClient.devices, 'getTypedDevicesBulk').mockRejectedValue(new Error('unreachable'))
        render(<RoomSummaryWidget widget={widget} />)
        expect(await screen.findByText('1 unavailable')).toBeInTheDocument()
        await waitFor(() => expect(queryClient.getQueryState(queryKeys.typedDevicesBulk([leakSensor().id]))?.status).toBe('error'))
        expect(screen.queryByText('1 sensor unavailable')).not.toBeInTheDocument()

        details.mockResolvedValue([leakDetail()])
        await act(() => vi.advanceTimersByTimeAsync(BASIC_AVAILABILITY_REFETCH_MS + 1_000))

        expect(await screen.findByText('1 sensor unavailable')).toBeInTheDocument()
      })

      it('is shown as unavailable once a periodic re-read of the list says it went silent', async () => {
        const list = vi.spyOn(apiClient.devices, 'getTypedDevices')
          .mockResolvedValueOnce([leakSensor()])
          .mockResolvedValueOnce([leakSensor({ silent: true })])
        render(<RoomSummaryWidget widget={widget} />)
        expect(await screen.findByText('All clear')).toBeInTheDocument()

        await act(() => vi.advanceTimersByTimeAsync(BASIC_AVAILABILITY_REFETCH_MS + 1_000))

        await waitFor(() => expect(list).toHaveBeenCalledTimes(2))
        expect(await screen.findByText('1 sensor unavailable')).toBeInTheDocument()
      })
    })
  })

  describe('on a phone', () => {
    const named = { ...widget, label: 'Kitchen' }
    function stubPhone() {
      vi.stubGlobal('matchMedia', (query: string) => ({
        matches: true,
        media: query,
        addEventListener: () => {},
        removeEventListener: () => {},
        addListener: () => {},
        removeListener: () => {},
      }))
    }
    afterEach(() => vi.unstubAllGlobals())

    it('keeps the device list behind a toggle that names the room, and opens it on a tap', async () => {
      stubPhone()
      const user = setupUser()
      render(<RoomSummaryWidget widget={named} />)

      const toggle = await screen.findByRole('button', { name: /^Show Kitchen devices \(\d+\)$/ })
      expect(toggle).toHaveAttribute('aria-expanded', 'false')
      expect(screen.queryByText(/Kitchen Light/i)).not.toBeInTheDocument()

      await user.click(toggle)

      const open = await screen.findByRole('button', { name: 'Hide Kitchen devices' })
      expect(open).toHaveAttribute('aria-expanded', 'true')
      expect(document.getElementById(open.getAttribute('aria-controls')!)).toContainElement(await screen.findByText(/Kitchen Light/i))
    })

    it('shows the devices straight away, with no toggle, on a wider screen', async () => {
      render(<RoomSummaryWidget widget={named} />)
      expect(await screen.findByText(/Kitchen Light/i)).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: /devices/i })).not.toBeInTheDocument()
    })
  })
})
