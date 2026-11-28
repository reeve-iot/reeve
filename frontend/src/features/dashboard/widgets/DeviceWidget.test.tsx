import { screen, waitFor } from '@testing-library/react'
import { DeviceWidget } from './DeviceWidget'
import { testIds } from '../../../test/fixtures'
import type { DeviceWidget as DeviceWidgetType } from '../types'
import { describe, it, expect, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import * as media from '../../devices/camera/useCameraMedia'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { theme } from '../../../lib/theme'
import { MemoryRouter } from 'react-router-dom'
import { render as rtlRender } from '@testing-library/react'
import { ApiError } from '../../../lib/apiErrors'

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

  it('holds a camera back until Show live, whatever the view mode', async () => {
    const cameraId = '9c1f0a52-3b7d-4a1e-8d63-4e5f6a7b8c90'
    const spy = vi.spyOn(media, 'useCameraMedia')
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue({
      id: cameraId,
      deviceType: 'Camera',
      friendlyName: 'Porch Camera',
      availability: 'Online',
      effectiveAccess: { deviceId: cameraId, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
      availabilityDescriptor: { deviceType: 'Camera', capabilities: [] },
      canonicalState: {},
      capabilities: [],
      unmappedProperties: [],
    } as never)

    renderWithNoRetry(<DeviceWidget widget={{ ...mockWidget, deviceId: cameraId }} />)

    expect(await screen.findByRole('button', { name: 'Show live view of Porch Camera' })).toBeInTheDocument()
    expect(spy).not.toHaveBeenCalled()
    spy.mockRestore()
    vi.restoreAllMocks()
  })

  it('keeps a load failure apart from a removal', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevice').mockRejectedValue(new ApiError('Server error', 500))

    renderWithNoRetry(<DeviceWidget widget={mockWidget} />)

    expect(await screen.findByText(/Error loading device/i)).toBeInTheDocument()
    expect(screen.queryByText('Device removed')).not.toBeInTheDocument()
    vi.restoreAllMocks()
  })
})
