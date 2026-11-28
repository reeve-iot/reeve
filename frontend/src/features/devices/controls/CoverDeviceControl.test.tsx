import { render, screen, waitFor, fireEvent } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { CoverDeviceControl } from './CoverDeviceControl'
import type { TypedCoverDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'

import { apiClient } from '../../../lib/api'

const mockDevice: TypedCoverDevice = {
  id: 'test-cover',
  deviceType: 'Cover',
  sourceId: 'src-1',
  friendlyName: 'Test Cover',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-03-31T18:00:00Z',
  lastSeenAtUtc: '2026-03-31T18:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-cover',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [],
}

function createWrapper() {
  const qc = new QueryClient({
    defaultOptions: { mutations: { retry: false } },
  })
  return function Wrapper({ children }: { children: React.ReactNode }) {
    return <QueryClientProvider client={qc}>{children}</QueryClientProvider>
  }
}

function renderControl(
  overrides: { position?: number | null; state?: string | null; moving?: boolean | null } = {},
  props: { canControl?: boolean; compact?: boolean } = {},
) {
  const position = overrides.position === undefined ? 50 : overrides.position
  const state = overrides.state === undefined ? 'stop' : overrides.state
  const moving = overrides.moving === undefined ? false : overrides.moving

  const capabilities: CapabilityAvailability[] = [
    { key: 'cover.position', kind: CapabilityKind.Number, controllable: true, label: 'Position', unit: 'percent', min: 0, max: 100 },
    { key: 'cover.state', kind: CapabilityKind.Enum, controllable: true, label: 'State', allowedTokens: ['open', 'close', 'stop'] },
    { key: 'cover.moving', kind: CapabilityKind.Toggle, controllable: false, label: 'Moving' },
  ]
  const canonicalState: Record<string, CanonicalCapabilityStateValue | null> = {
    'cover.position': position === null ? null : { kind: CapabilityKind.Number, number: position },
    'cover.state': state === null ? null : { kind: CapabilityKind.Enum, text: state },
    'cover.moving': moving === null ? null : { kind: CapabilityKind.Toggle, toggle: moving },
  }

  const device: TypedCoverDevice = {
    ...mockDevice,
    availabilityDescriptor: { deviceType: 'Cover', capabilities },
    canonicalState,
  }
  return render(
    <CoverDeviceControl
      device={device}
      canControl={props.canControl ?? true}
      compact={props.compact}
    />,
    { wrapper: createWrapper() },
  )
}

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

describe('CoverDeviceControl', () => {
  describe('compact view', () => {
    it('renders position percentage', () => {
      renderControl({ position: 75 }, { compact: true })
      expect(screen.getByText('75 %')).toBeInTheDocument()
    })

    it('shows opening status when moving and state is not closing', () => {
      renderControl({ moving: true, state: 'open' }, { compact: true })
      expect(screen.getByText('Opening...')).toBeInTheDocument()
    })

    it('shows closing status when moving and state is closing', () => {
      renderControl({ moving: true, state: 'closing' }, { compact: true })
      expect(screen.getByText('Closing...')).toBeInTheDocument()
    })

    it('shows opening status when state token is opening (transitional)', () => {
      renderControl({ moving: false, state: 'opening' }, { compact: true })
      expect(screen.getByText('Opening...')).toBeInTheDocument()
    })

    it('shows openness, not the last command, when the cover is at rest', () => {
      const { container } = renderControl({ moving: false, state: 'stop', position: 30 }, { compact: true })
      expect(screen.getByText('30 % open')).toBeInTheDocument()
      expect(container.textContent).not.toMatch(/stop/i)
    })

    it('does not claim motion from a command echo while the moving toggle is off', () => {
      renderControl({ moving: false, state: 'close', position: 0 }, { compact: true })
      expect(screen.queryByText('Closing...')).not.toBeInTheDocument()
      expect(screen.getByText('0 % open')).toBeInTheDocument()
    })

    it.each([
      ['open', 'Open'],
      ['close', 'Closed'],
      ['stop', 'Idle'],
    ])('reads a cover with no position value from a %s echo', (state, expected) => {
      renderControl({ moving: false, state, position: null }, { compact: true })
      expect(screen.getByText(expected)).toBeInTheDocument()
    })

    it('shows neither a percentage nor a bar for a cover that declares no position', () => {
      const device = canonicalCover([stateCap], {
        'cover.state': { kind: CapabilityKind.Enum, text: 'open' },
      })
      render(<CoverDeviceControl device={device} canControl compact />, { wrapper: createWrapper() })
      expect(screen.getByText('Open')).toBeInTheDocument()
      expect(screen.queryByText(/%/)).toBeNull()
      expect(screen.queryByRole('progressbar')).toBeNull()
    })

    it('shows neither a percentage nor a bar while a declared position is unreported', () => {
      renderControl({ moving: false, state: 'open', position: null }, { compact: true })
      expect(screen.queryByText(/%/)).toBeNull()
      expect(screen.queryByRole('progressbar')).toBeNull()
    })

    it('keeps the percentage and the bar for a cover reporting a position', () => {
      renderControl({ moving: false, state: 'stop', position: 30 }, { compact: true })
      expect(screen.getByText('30 %')).toBeInTheDocument()
      expect(screen.getByRole('progressbar')).toHaveAttribute('aria-valuenow', '30')
    })

    it('says Moving when the toggle is on and no direction is known', () => {
      renderControl({ moving: true, state: 'stop' }, { compact: true })
      expect(screen.getByText('Moving...')).toBeInTheDocument()
    })
  })

  describe('full view', () => {
    it('renders position text', () => {
      renderControl({ position: 42 })
      expect(screen.getByText('42 % open')).toBeInTheDocument()
    })

    it('shows slider', () => {
      renderControl()
      expect(screen.getByRole('slider')).toBeInTheDocument()
      expect(screen.getByRole('slider')).toHaveValue('50')
    })

    it('sends a canonical cover.state `stop` token when clicking Stop button', async () => {
      const user = setupUser()
      renderControl()

      await user.click(screen.getByRole('button', { name: /stop/i }))

      await waitFor(() => {
        expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-cover', {
          deviceType: CanonicalDeviceType.Cover,
          values: [{ key: 'cover.state', kind: CapabilityKind.Enum, tokenValue: 'stop' }],
        })
      })
    })

    it('sends a canonical cover.state `close` token when clicking Close button', async () => {
      const user = setupUser()
      renderControl()

      await user.click(screen.getByRole('button', { name: /close/i }))

      await waitFor(() => {
        expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-cover', {
          deviceType: CanonicalDeviceType.Cover,
          values: [{ key: 'cover.state', kind: CapabilityKind.Enum, tokenValue: 'close' }],
        })
      })
    })

    it('disables buttons when canControl is false', () => {
      renderControl({}, { canControl: false })

      expect(screen.getByRole('button', { name: /open/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /stop/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /close/i })).toBeDisabled()
      expect(screen.getByRole('slider')).toBeDisabled()
    })
  })
})

const positionCap: CapabilityAvailability = {
  key: 'cover.position',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Position',
  unit: 'percent',
  min: 0,
  max: 100,
}
const stateCap: CapabilityAvailability = {
  key: 'cover.state',
  kind: CapabilityKind.Enum,
  controllable: true,
  label: 'State',
  allowedTokens: ['open', 'close', 'stop'],
}

function canonicalCover(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedCoverDevice {
  return { ...mockDevice, availabilityDescriptor: { deviceType: 'Cover', capabilities }, canonicalState }
}

describe('CoverDeviceControl (canonical descriptor rendering)', () => {
  it('drives the position slider value from the canonical percent value (no conversion)', () => {
    const device = canonicalCover([positionCap, stateCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 30 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('slider')).toHaveValue('30')
    expect(screen.getByText('30 % open')).toBeInTheDocument()
  })

  it('absence: the position slider is NOT in the DOM when the descriptor omits cover.position', () => {
    const device = canonicalCover([stateCap], {
      'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByRole('slider')).toBeNull()
  })

  it('controllability: cover.state controllable:false disables the directional buttons even with canControl true', () => {
    const device = canonicalCover([positionCap, { ...stateCap, controllable: false }], {
      'cover.position': { kind: CapabilityKind.Number, number: 50 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('button', { name: /open/i })).toBeDisabled()
    expect(screen.getByRole('slider')).not.toBeDisabled()
  })

  it('interaction: the position slider commits a canonical cover.position percent Number', async () => {
    const user = setupUser()
    const device = canonicalCover([positionCap, stateCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 50 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const slider = screen.getByRole('slider')
    slider.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-cover', {
        deviceType: CanonicalDeviceType.Cover,
        values: [{ key: 'cover.position', kind: CapabilityKind.Number, numberValue: 51 }],
      })
    })
  })

  it('drag: onChange updates the thumb locally WITHOUT sending a command (commit happens on release)', () => {
    const device = canonicalCover([positionCap, stateCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 50 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const slider = screen.getByRole('slider')
    fireEvent.change(slider, { target: { value: '80' } })

    expect(slider).toHaveValue('80')
    expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).not.toHaveBeenCalled()
  })

  it('interaction: clicking Open commits the canonical cover.state token `open` (NOT vendor OPEN)', async () => {
    const user = setupUser()
    const device = canonicalCover([positionCap, stateCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 50 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: /open/i }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-cover', {
        deviceType: CanonicalDeviceType.Cover,
        values: [{ key: 'cover.state', kind: CapabilityKind.Enum, tokenValue: 'open' }],
      })
    })
  })
})

const tiltPercentCap: CapabilityAvailability = {
  key: 'cover.tiltPercent',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Tilt',
  unit: 'percent',
  min: 0,
  max: 100,
}

const deviceClassCap: CapabilityAvailability = {
  key: 'cover.deviceClass',
  kind: CapabilityKind.Enum,
  controllable: false,
  label: 'Device Class',
  allowedTokens: ['blind'],
}

const tiltAngleCap: CapabilityAvailability = {
  key: 'cover.tiltAngle',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Tilt angle',
  unit: 'degree',
  min: 0,
  max: 360,
}

describe('CoverDeviceControl (tiltAngle)', () => {
  it('tiltAngle: no extra slider when the descriptor omits cover.tiltAngle', () => {
    const device = canonicalCover([positionCap, stateCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 50 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getAllByRole('slider')).toHaveLength(1)
  })

  it('tiltAngle: slider renders the canonical degrees value when the descriptor includes cover.tiltAngle', () => {
    const device = canonicalCover([positionCap, stateCap, tiltAngleCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 100 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'open' },
      'cover.tiltAngle': { kind: CapabilityKind.Number, number: 45 },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const sliders = screen.getAllByRole('slider')
    expect(sliders).toHaveLength(2)
    expect(sliders[1]).toHaveValue('45')
  })
})

describe('CoverDeviceControl (HAP-E: tiltPercent + deviceClass + opening/closing)', () => {
  it('tiltPercent: slider is absent when the descriptor omits cover.tiltPercent', () => {
    const device = canonicalCover([positionCap, stateCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 50 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getAllByRole('slider')).toHaveLength(1)
  })

  it('tiltPercent: slider is present and set to the canonical value when descriptor includes cover.tiltPercent', () => {
    const device = canonicalCover([positionCap, stateCap, tiltPercentCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 50 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
      'cover.tiltPercent': { kind: CapabilityKind.Number, number: 75 },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const sliders = screen.getAllByRole('slider')
    expect(sliders).toHaveLength(2)
    expect(sliders[1]).toHaveValue('75')
  })

  it('tiltPercent: slider commits canonical cover.tiltPercent Number on change', async () => {
    const user = setupUser()
    const device = canonicalCover([positionCap, stateCap, tiltPercentCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 50 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
      'cover.tiltPercent': { kind: CapabilityKind.Number, number: 50 },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const sliders = screen.getAllByRole('slider')
    sliders[1].focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-cover', {
        deviceType: CanonicalDeviceType.Cover,
        values: [{ key: 'cover.tiltPercent', kind: CapabilityKind.Number, numberValue: 51 }],
      })
    })
  })

  it('tiltPercent: slider is disabled when canControl is false', () => {
    const device = canonicalCover([positionCap, stateCap, tiltPercentCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 50 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
      'cover.tiltPercent': { kind: CapabilityKind.Number, number: 50 },
    })
    render(<CoverDeviceControl device={device} canControl={false} />, { wrapper: createWrapper() })
    const sliders = screen.getAllByRole('slider')
    expect(sliders[1]).toBeDisabled()
  })

  it('deviceClass: badge is absent when the descriptor omits cover.deviceClass', () => {
    const device = canonicalCover([positionCap, stateCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 50 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByRole('status')).toBeNull()
    expect(screen.queryByText(/^blind$|^garage$|^curtain$|^shade$/)).toBeNull()
  })

  it('deviceClass: badge is present with the canonical class token when descriptor includes cover.deviceClass', () => {
    const device = canonicalCover([positionCap, stateCap, deviceClassCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 50 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
      'cover.deviceClass': { kind: CapabilityKind.Enum, text: 'blind' },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Blind')).toBeInTheDocument()
  })

  it('deviceClass garage renders as "Garage door" not raw "garage"', () => {
    const garageCap: CapabilityAvailability = {
      key: 'cover.deviceClass',
      kind: CapabilityKind.Enum,
      controllable: false,
      label: 'Device Class',
      allowedTokens: ['garage'],
    }
    const device = canonicalCover([positionCap, stateCap, garageCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 0 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
      'cover.deviceClass': { kind: CapabilityKind.Enum, text: 'garage' },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Garage door')).toBeInTheDocument()
    expect(screen.queryByText('garage')).toBeNull()
  })

  it.each([
    ['garage', 'Garage door'],
    ['blind', 'Blind'],
  ])(
    "deviceClass %s: the chip's accessible name carries the humanised wording, never the raw token",
    (token, expectedWording) => {
      const classCap: CapabilityAvailability = {
        key: 'cover.deviceClass',
        kind: CapabilityKind.Enum,
        controllable: false,
        label: 'Device Class',
        allowedTokens: [token],
      }
      const device = canonicalCover([positionCap, stateCap, classCap], {
        'cover.position': { kind: CapabilityKind.Number, number: 50 },
        'cover.state': { kind: CapabilityKind.Enum, text: 'stop' },
        'cover.deviceClass': { kind: CapabilityKind.Enum, text: token },
      })
      const { container } = render(<CoverDeviceControl device={device} canControl />, {
        wrapper: createWrapper(),
      })

      expect(screen.getByLabelText(`Device class: ${expectedWording}`)).toBeInTheDocument()
      expect(screen.queryByLabelText(`Device class: ${token}`)).toBeNull()

      const labelled = Array.from(container.querySelectorAll('[aria-label]')).map(
        (el) => el.getAttribute('aria-label') ?? '',
      )
      for (const name of labelled) {
        expect(name, `an accessible name speaks the raw canonical token: ${name}`).not.toContain(token)
      }
    },
  )

  it('binary cover (garage class) shows Open/Closed wording instead of percent', () => {
    const garageCap: CapabilityAvailability = {
      key: 'cover.deviceClass',
      kind: CapabilityKind.Enum,
      controllable: false,
      label: 'Device Class',
      allowedTokens: ['garage'],
    }
    const device = canonicalCover([positionCap, stateCap, garageCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 100 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'open' },
      'cover.deviceClass': { kind: CapabilityKind.Enum, text: 'garage' },
    })
    render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getAllByText('Open').length).toBeGreaterThan(0)
    expect(screen.queryByText('100 % open')).toBeNull()
  })

  it('no emoji characters in full cover view', () => {
    const device = canonicalCover([positionCap, stateCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 50 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'opening' },
    })
    const { container } = render(<CoverDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(container.textContent).not.toMatch(/[\u{1F300}-\u{1FFFF}]/u)
  })

  it('moving indicator: opening state token triggers isMoving (Opening... in compact)', () => {
    const device = canonicalCover([positionCap, stateCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 30 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'opening' },
      'cover.moving': null,
    })
    render(<CoverDeviceControl device={device} canControl compact />, { wrapper: createWrapper() })
    expect(screen.getByText('Opening...')).toBeInTheDocument()
  })

  it('moving indicator: closing state token triggers isMoving (Closing... in compact)', () => {
    const device = canonicalCover([positionCap, stateCap], {
      'cover.position': { kind: CapabilityKind.Number, number: 70 },
      'cover.state': { kind: CapabilityKind.Enum, text: 'closing' },
      'cover.moving': null,
    })
    render(<CoverDeviceControl device={device} canControl compact />, { wrapper: createWrapper() })
    expect(screen.getByText('Closing...')).toBeInTheDocument()
  })
})
