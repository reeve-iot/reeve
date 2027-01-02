import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, render, screen } from '@testing-library/react'
import type React from 'react'
import { afterEach, describe, expect, it } from 'vitest'

import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../contracts/capabilityAvailability'
import { AppThemeProvider } from '../../lib/theme-provider'
import { DeviceControlPanel } from './DeviceControlPanel'

afterEach(cleanup)

const DEVICE_ID = '11111111-2222-3333-4444-555555555555'

const lightIsOnCap: CapabilityAvailability = {
  key: 'light.isOn',
  kind: CapabilityKind.Toggle,
  controllable: true,
  label: 'On',
}

const lightState: Record<string, CanonicalCapabilityStateValue | null> = {
  'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
}

function makeOfflineDevice(): TypedDeviceSummary {
  return {
    id: DEVICE_ID,
    deviceType: 'Light',
    friendlyName: 'Kitchen light',
    availability: 'Offline',
    isControllable: true,
    effectiveAccess: {
      deviceId: DEVICE_ID,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    availabilityDescriptor: { deviceType: 'Light', capabilities: [lightIsOnCap] },
    canonicalState: lightState,
    unmappedProperties: [],
  } as unknown as TypedDeviceSummary
}

function renderPanel(ui: React.ReactElement) {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <QueryClientProvider client={client}>
      <AppThemeProvider>{ui}</AppThemeProvider>
    </QueryClientProvider>,
  )
}

describe('offline chrome', () => {
  it('renders the chrome by default, so Advanced surfaces are unchanged', () => {
    renderPanel(<DeviceControlPanel device={makeOfflineDevice()} />)

    expect(screen.getByTestId('offline-badge')).toHaveTextContent('Offline')
    expect(screen.getByText('Last state shown — device is unreachable')).toBeInTheDocument()
  })

  it('suppresses the chrome when the caller opts out', () => {
    renderPanel(<DeviceControlPanel device={makeOfflineDevice()} showAvailabilityChrome={false} />)

    expect(screen.queryByTestId('offline-badge')).not.toBeInTheDocument()
    const rendered = `${document.body.textContent ?? ''} ${document.body.innerHTML}`
    for (const token of ['Offline', 'offline', 'Last state shown', 'unreachable']) {
      expect(rendered, `offline chrome survived the opt-out: ${token}`).not.toContain(token)
    }
  })

  it('keeps the offline dimming when the chrome is suppressed', () => {
    const { container } = renderPanel(
      <DeviceControlPanel device={makeOfflineDevice()} showAvailabilityChrome={false} />,
    )

    const wrapper = container.firstElementChild?.firstElementChild
    expect(wrapper, 'the panel rendered no wrapper around the control subtree').not.toBeNull()
    const computed = getComputedStyle(wrapper as Element)
    expect(computed.pointerEvents, 'the opt-out must gate the chrome only, never the inert wrapper').toBe('none')
  })

  it('says Unavailable and draws no control for an offline device that has no values', () => {
    renderPanel(<DeviceControlPanel device={{ ...makeOfflineDevice(), canonicalState: null }} />)

    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
    expect(screen.getByText('Unavailable')).toBeInTheDocument()
    expect(screen.queryByText('Last state shown — device is unreachable')).not.toBeInTheDocument()
  })

  it('shows the last values of an offline device with its controls disabled, until it is back', () => {
    const client = new QueryClient()
    const panel = (availability: string) => (
      <QueryClientProvider client={client}>
        <AppThemeProvider>
          <DeviceControlPanel device={{ ...makeOfflineDevice(), availability }} />
        </AppThemeProvider>
      </QueryClientProvider>
    )
    const { rerender } = render(panel('Offline'))

    expect(screen.getByRole('switch')).toBeChecked()
    expect(screen.getByRole('switch')).toBeDisabled()

    rerender(panel('Online'))

    expect(screen.getByRole('switch')).toBeEnabled()
  })

  it('renders no chrome for an online device either way', () => {
    renderPanel(
      <DeviceControlPanel
        device={{ ...makeOfflineDevice(), availability: 'Online' } as TypedDeviceSummary}
      />,
    )

    expect(screen.queryByTestId('offline-badge')).not.toBeInTheDocument()
  })
})
