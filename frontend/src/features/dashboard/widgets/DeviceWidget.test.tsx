import { screen, waitFor } from '@testing-library/react'
import { DeviceWidget } from './DeviceWidget'
import { testIds } from '../../../test/fixtures'
import { setupUser } from '../../../test/userEvent'
import { render } from '../../../test/render'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import type { DeviceWidget as DeviceWidgetType } from '../types'
import { afterEach, describe, it, expect, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import * as media from '../../devices/camera/useCameraMedia'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { theme } from '../../../lib/theme'
import { MemoryRouter } from 'react-router-dom'
import { render as rtlRender } from '@testing-library/react'
import { ApiError } from '../../../lib/apiErrors'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import type { TypedDeviceDetail } from '../../../contracts/typedDeviceContracts'

function renderWithNoRetry(ui: React.ReactElement) {
  const queryClient = new QueryClient({
    defaultOptions: {
      queries: {
        retry: false,
      },
    },
  })
  return rtlRender(
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={queryClient}>
        <MemoryRouter>{ui}</MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>,
  )
}

describe('DeviceWidget', () => {
  const mockWidget: DeviceWidgetType = {
    id: 'widget-1',
    type: 'device',
    deviceId: testIds.kitchenLight,
    label: 'Kitchen Light Widget',
    hiddenCapabilities: [],
  }

  it('renders device name and control panel when device found in cache', async () => {
    renderWithNoRetry(<DeviceWidget widget={mockWidget} />)

    await waitFor(() => {
      expect(screen.queryByRole('progressbar')).not.toBeInTheDocument()
    }, { timeout: 2000 })

    expect(screen.getByTestId('LightbulbOutlinedIcon')).toBeInTheDocument()
    expect(screen.getByText(/Kitchen Light/)).toBeInTheDocument()
    expect(screen.getAllByText(/221 %/).length).toBeGreaterThan(0)
  })

  it('sends two commands in a row without a push and waits for no read between them', async () => {
    const detail = {
      id: testIds.kitchenLight,
      deviceType: 'Light',
      friendlyName: 'Kitchen Light',
      availability: 'Online',
      freshness: 'fresh',
      effectiveAccess: { deviceId: testIds.kitchenLight, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
      availabilityDescriptor: {
        deviceType: 'Light',
        capabilities: [{ key: 'light.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Power' }],
      },
      canonicalState: { 'light.isOn': { kind: CapabilityKind.Toggle, toggle: false } },
      capabilities: [],
      unmappedProperties: [],
    } as unknown as TypedDeviceDetail
    vi.spyOn(apiClient.devices, 'getTypedDevicesBulk')
      .mockResolvedValueOnce([detail])
      .mockReturnValue(new Promise(() => {}))
    const send = vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue({} as never)
    const user = setupUser()
    queryClient.clear()
    render(<DeviceWidget widget={mockWidget} />)
    const toggle = await screen.findByTestId('device-toggle-input')
    const invalidated = () => queryClient.getQueryState(queryKeys.typedDevice(testIds.kitchenLight))?.isInvalidated

    await user.click(toggle)
    await waitFor(() => expect(send).toHaveBeenCalledTimes(1))
    await waitFor(() => expect(invalidated()).toBe(true))
    await waitFor(() => expect(toggle).toBeEnabled())
    await user.click(toggle)

    await waitFor(() => expect(send).toHaveBeenCalledTimes(2))
    vi.restoreAllMocks()
  })

  it('holds a camera back until Show live, whatever the view mode', async () => {
    const cameraId = '9c1f0a52-3b7d-4a1e-8d63-4e5f6a7b8c90'
    const spy = vi.spyOn(media, 'useCameraMedia')
    vi.spyOn(apiClient.devices, 'getTypedDevicesBulk').mockResolvedValue([{
      id: cameraId,
      deviceType: 'Camera',
      friendlyName: 'Porch Camera',
      availability: 'Online',
      effectiveAccess: { deviceId: cameraId, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
      availabilityDescriptor: { deviceType: 'Camera', capabilities: [] },
      canonicalState: {},
      capabilities: [],
      unmappedProperties: [],
    }] as never)

    renderWithNoRetry(<DeviceWidget widget={{ ...mockWidget, deviceId: cameraId }} />)

    expect(await screen.findByRole('button', { name: 'Show live view of Porch Camera' })).toBeInTheDocument()
    expect(spy).not.toHaveBeenCalled()
    spy.mockRestore()
    vi.restoreAllMocks()
  })

  it('keeps a load failure apart from a removal', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevicesBulk').mockRejectedValue(new ApiError('Server error', 500))

    renderWithNoRetry(<DeviceWidget widget={mockWidget} />)

    expect(await screen.findByText(/Error loading device/i)).toBeInTheDocument()
    expect(screen.queryByText('Device removed')).not.toBeInTheDocument()
    vi.restoreAllMocks()
  })
})

describe('DeviceWidget of a leak sensor', () => {
  const sensorId = '5d0c7a36-7f0f-4b8e-9d1c-2f3a4b5c6d7e'
  const widget: DeviceWidgetType = { id: 'widget-2', type: 'device', deviceId: sensorId, label: 'Sink', hiddenCapabilities: [] }

  function detail(wet: boolean): TypedDeviceDetail {
    return {
      id: sensorId,
      deviceType: 'Sensor',
      friendlyName: 'Sink leak sensor',
      availability: 'Online',
      freshness: 'stale',
      effectiveAccess: { deviceId: sensorId, canView: true, canControl: false, resolutionSource: 'RolePermissions', overrideMode: null },
      availabilityDescriptor: {
        deviceType: 'Sensor',
        capabilities: [{ key: 'sensor.leakDetected', kind: CapabilityKind.Toggle, controllable: false, label: 'Leak' }],
      },
      canonicalState: { 'sensor.leakDetected': { kind: CapabilityKind.Toggle, toggle: wet } },
      capabilities: [],
      unmappedProperties: [],
    } as unknown as TypedDeviceDetail
  }
  const leakTile = () => screen.findByTestId('sensor-leakDetected')

  function answer(device: TypedDeviceDetail) {
    return vi.spyOn(apiClient.devices, 'getTypedDevicesBulk').mockResolvedValue([device])
  }

  afterEach(() => vi.restoreAllMocks())

  it('says Dry for a sensor that still reports, and asks for no device list', async () => {
    const listRead = vi.spyOn(apiClient.devices, 'getTypedDevices')
    answer(detail(false))
    renderWithNoRetry(<DeviceWidget widget={widget} />)

    expect(await screen.findByText('Dry')).toBeInTheDocument()
    expect(listRead).not.toHaveBeenCalled()
  })

  it('never says Dry for a silent sensor', async () => {
    answer({ ...detail(false), silent: true })
    renderWithNoRetry(<DeviceWidget widget={widget} />)

    expect(await leakTile()).toHaveTextContent('Unknown')
    expect(screen.queryByText('Dry')).not.toBeInTheDocument()
  })

  it('keeps the leak a silent sensor reported last', async () => {
    answer({ ...detail(true), silent: true })
    renderWithNoRetry(<DeviceWidget widget={widget} />)

    expect(await leakTile()).toHaveTextContent('Wet')
  })
})
