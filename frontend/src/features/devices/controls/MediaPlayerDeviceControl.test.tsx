import { render, screen, waitFor, fireEvent } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { MediaPlayerDeviceControl } from './MediaPlayerDeviceControl'
import type { TypedMediaPlayerDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'

const baseMockDevice: TypedMediaPlayerDevice = {
  id: 'test-media',
  deviceType: 'MediaPlayer',
  sourceId: 'src-media-1',
  friendlyName: 'Test Media Player',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-06-10T10:00:00Z',
  lastSeenAtUtc: '2026-06-10T10:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-media',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  features: {},
  unmappedProperties: [],
}

function createWrapper() {
  const qc = new QueryClient({ defaultOptions: { mutations: { retry: false } } })
  return function Wrapper({ children }: { children: React.ReactNode }) {
    return <QueryClientProvider client={qc}>{children}</QueryClientProvider>
  }
}

const stateCap: CapabilityAvailability = {
  key: 'mediaplayer.state',
  kind: CapabilityKind.Enum,
  controllable: false,
  label: 'State',
  allowedTokens: ['off', 'idle', 'playing', 'paused', 'buffering', 'standby', 'on'],
}

const commandCap: CapabilityAvailability = {
  key: 'mediaplayer.command',
  kind: CapabilityKind.Enum,
  controllable: true,
  label: 'Command',
  allowedTokens: ['play', 'pause', 'stop', 'next', 'previous'],
}

const volumeCap: CapabilityAvailability = {
  key: 'mediaplayer.volume',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Volume',
  min: 0,
  max: 100,
}

const mutedCap: CapabilityAvailability = {
  key: 'mediaplayer.isMuted',
  kind: CapabilityKind.Toggle,
  controllable: true,
  label: 'Is muted',
}

const sourceCap: CapabilityAvailability = {
  key: 'mediaplayer.source',
  kind: CapabilityKind.OpenEnum,
  controllable: true,
  label: 'Source',
  allowedTokens: ['Spotify', 'Bluetooth', 'AUX'],
}

const soundModeCap: CapabilityAvailability = {
  key: 'mediaplayer.soundMode',
  kind: CapabilityKind.OpenEnum,
  controllable: true,
  label: 'Sound mode',
  allowedTokens: ['Stereo', 'Surround'],
}

const titleCap: CapabilityAvailability = {
  key: 'mediaplayer.mediaTitle',
  kind: CapabilityKind.Text,
  controllable: false,
  label: 'Media title',
}

const artistCap: CapabilityAvailability = {
  key: 'mediaplayer.mediaArtist',
  kind: CapabilityKind.Text,
  controllable: false,
  label: 'Media artist',
}

function canonicalMedia(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedMediaPlayerDevice {
  return { ...baseMockDevice, availabilityDescriptor: { deviceType: 'MediaPlayer', capabilities }, canonicalState }
}

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

describe('MediaPlayerDeviceControl (transport — mediaplayer.command Enum)', () => {
  it('shows transport buttons only when the descriptor declares mediaplayer.command', () => {
    const withCmd = canonicalMedia([stateCap, commandCap], {
      'mediaplayer.state': { kind: CapabilityKind.Enum, text: 'paused' },
    })
    render(<MediaPlayerDeviceControl device={withCmd} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('button', { name: 'Play' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Stop' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Next' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Previous' })).toBeInTheDocument()
  })

  it('transport buttons are MUI icon buttons (no emoji chars in the media widget)', () => {
    const withCmd = canonicalMedia([stateCap, commandCap, mutedCap], {
      'mediaplayer.state': { kind: CapabilityKind.Enum, text: 'playing' },
      'mediaplayer.isMuted': { kind: CapabilityKind.Toggle, toggle: false },
    })
    const { container } = render(<MediaPlayerDeviceControl device={withCmd} canControl />, { wrapper: createWrapper() })
    expect(container.textContent).not.toMatch(/\p{Extended_Pictographic}/u)
    expect(screen.getByRole('button', { name: 'Pause' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Mute' })).toBeInTheDocument()
  })

  it('hides transport buttons when mediaplayer.command is absent from the descriptor', () => {
    const noCmd = canonicalMedia([stateCap], {
      'mediaplayer.state': { kind: CapabilityKind.Enum, text: 'paused' },
    })
    render(<MediaPlayerDeviceControl device={noCmd} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByRole('button', { name: 'Play' })).toBeNull()
  })

  it('pressing Play while paused commits a canonical play command', async () => {
    const user = setupUser()
    const device = canonicalMedia([stateCap, commandCap], {
      'mediaplayer.state': { kind: CapabilityKind.Enum, text: 'paused' },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: 'Play' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-media', {
        deviceType: CanonicalDeviceType.MediaPlayer,
        values: [{ key: 'mediaplayer.command', kind: CapabilityKind.Enum, tokenValue: 'play' }],
      })
    })
  })

  it('the central button shows Pause and commits pause while playing', async () => {
    const user = setupUser()
    const device = canonicalMedia([stateCap, commandCap], {
      'mediaplayer.state': { kind: CapabilityKind.Enum, text: 'playing' },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: 'Pause' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-media', {
        deviceType: CanonicalDeviceType.MediaPlayer,
        values: [{ key: 'mediaplayer.command', kind: CapabilityKind.Enum, tokenValue: 'pause' }],
      })
    })
  })

  it('pressing Next commits a canonical next command', async () => {
    const user = setupUser()
    const device = canonicalMedia([stateCap, commandCap], {
      'mediaplayer.state': { kind: CapabilityKind.Enum, text: 'playing' },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: 'Next' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-media', {
        deviceType: CanonicalDeviceType.MediaPlayer,
        values: [{ key: 'mediaplayer.command', kind: CapabilityKind.Enum, tokenValue: 'next' }],
      })
    })
  })

  it('transport buttons are disabled when the descriptor marks command controllable:false', () => {
    const device = canonicalMedia([stateCap, { ...commandCap, controllable: false }], {
      'mediaplayer.state': { kind: CapabilityKind.Enum, text: 'playing' },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('button', { name: 'Pause' })).toBeDisabled()
  })
})

describe('MediaPlayerDeviceControl (mediaplayer.volume — Number)', () => {
  it('volume slider reflects the canonical value and is present when declared', () => {
    const device = canonicalMedia([volumeCap], {
      'mediaplayer.volume': { kind: CapabilityKind.Number, number: 42 },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const slider = screen.getByTestId('volume-slider').querySelector('input')
    expect(slider).toHaveValue('42')
  })

  it('volume slider is absent when mediaplayer.volume is not declared', () => {
    const device = canonicalMedia([stateCap], {
      'mediaplayer.state': { kind: CapabilityKind.Enum, text: 'idle' },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('volume-slider')).toBeNull()
  })

  it('volume slider is disabled when canControl is false', () => {
    const device = canonicalMedia([volumeCap], {
      'mediaplayer.volume': { kind: CapabilityKind.Number, number: 42 },
    })
    render(<MediaPlayerDeviceControl device={device} canControl={false} />, { wrapper: createWrapper() })
    expect(screen.getByTestId('volume-slider').querySelector('input')).toBeDisabled()
  })

  it('volume slider commits a canonical mediaplayer.volume Number on release', async () => {
    const user = setupUser()
    const device = canonicalMedia([volumeCap], {
      'mediaplayer.volume': { kind: CapabilityKind.Number, number: 42 },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const slider = screen.getByTestId('volume-slider').querySelector('input') as HTMLInputElement
    slider.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-media', {
        deviceType: CanonicalDeviceType.MediaPlayer,
        values: [{ key: 'mediaplayer.volume', kind: CapabilityKind.Number, numberValue: 43 }],
      })
    })
  })

  it('drag: onChange updates the volume thumb locally WITHOUT sending a command (commit on release)', () => {
    const device = canonicalMedia([volumeCap], {
      'mediaplayer.volume': { kind: CapabilityKind.Number, number: 20 },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const slider = screen.getByTestId('volume-slider').querySelector('input') as HTMLInputElement
    fireEvent.change(slider, { target: { value: '70' } })

    expect(slider).toHaveValue('70')
    expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).not.toHaveBeenCalled()
  })
})

describe('MediaPlayerDeviceControl (mediaplayer.isMuted — Toggle)', () => {
  it('clicking the mute button commits a canonical isMuted toggle (false → true)', async () => {
    const user = setupUser()
    const device = canonicalMedia([mutedCap], {
      'mediaplayer.isMuted': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByTestId('mute-toggle'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-media', {
        deviceType: CanonicalDeviceType.MediaPlayer,
        values: [{ key: 'mediaplayer.isMuted', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('mute button is absent when mediaplayer.isMuted is not declared', () => {
    const device = canonicalMedia([volumeCap], {
      'mediaplayer.volume': { kind: CapabilityKind.Number, number: 10 },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('mute-toggle')).toBeNull()
  })
})

describe('MediaPlayerDeviceControl (mediaplayer.source — OpenEnum)', () => {
  it('source dropdown is present and lists the descriptor option list', () => {
    const device = canonicalMedia([sourceCap], {
      'mediaplayer.source': { kind: CapabilityKind.OpenEnum, text: 'Spotify' },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('source-select')).toBeInTheDocument()
  })

  it('selecting a source commits a canonical OpenEnum command with the chosen string', async () => {
    const user = setupUser()
    const device = canonicalMedia([sourceCap], { 'mediaplayer.source': null })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: 'Bluetooth' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-media', {
        deviceType: CanonicalDeviceType.MediaPlayer,
        values: [{ key: 'mediaplayer.source', kind: CapabilityKind.OpenEnum, textValue: 'Bluetooth' }],
      })
    })
  })

  it('sound-mode dropdown is absent when the descriptor omits mediaplayer.soundMode', () => {
    const device = canonicalMedia([sourceCap], {
      'mediaplayer.source': { kind: CapabilityKind.OpenEnum, text: 'Spotify' },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('sound-mode-select')).toBeNull()
  })

  it('selecting a sound mode commits a canonical soundMode OpenEnum command', async () => {
    const user = setupUser()
    const device = canonicalMedia([soundModeCap], { 'mediaplayer.soundMode': null })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: 'Surround' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-media', {
        deviceType: CanonicalDeviceType.MediaPlayer,
        values: [{ key: 'mediaplayer.soundMode', kind: CapabilityKind.OpenEnum, textValue: 'Surround' }],
      })
    })
  })
})

const positionCap: CapabilityAvailability = {
  key: 'mediaplayer.position',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Position',
  min: 0,
  max: 300,
}

const durationCap: CapabilityAvailability = {
  key: 'mediaplayer.duration',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'Duration',
  min: 0,
  max: 300,
}

const positionCapNoMax: CapabilityAvailability = {
  key: 'mediaplayer.position',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Position',
  min: 0,
}

describe('MediaPlayerDeviceControl (mediaplayer.position/duration — seek scrubber)', () => {
  it('position scrubber is absent when neither position nor duration is declared', () => {
    const device = canonicalMedia([stateCap], {
      'mediaplayer.state': { kind: CapabilityKind.Enum, text: 'playing' },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('position-slider')).toBeNull()
  })

  it('position scrubber is absent when only duration is declared (position required for seek)', () => {
    const device = canonicalMedia([durationCap], {
      'mediaplayer.duration': { kind: CapabilityKind.Number, number: 300 },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('position-slider')).toBeNull()
  })

  it('position scrubber is absent when only position is declared (duration required for seek)', () => {
    const device = canonicalMedia([positionCap], {
      'mediaplayer.position': { kind: CapabilityKind.Number, number: 45 },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('position-slider')).toBeNull()
  })

  it('position scrubber reflects the canonical position value when both caps are present', () => {
    const device = canonicalMedia([positionCap, durationCap], {
      'mediaplayer.position': { kind: CapabilityKind.Number, number: 45 },
      'mediaplayer.duration': { kind: CapabilityKind.Number, number: 300 },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const slider = screen.getByTestId('position-slider').querySelector('input')
    expect(slider).toHaveValue('45')
  })

  it('committing position (ArrowRight on slider) sends a canonical mediaplayer.position Number command', async () => {
    const user = setupUser()
    const device = canonicalMedia([positionCap, durationCap], {
      'mediaplayer.position': { kind: CapabilityKind.Number, number: 45 },
      'mediaplayer.duration': { kind: CapabilityKind.Number, number: 300 },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const slider = screen.getByTestId('position-slider').querySelector('input') as HTMLInputElement
    slider.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-media', {
        deviceType: CanonicalDeviceType.MediaPlayer,
        values: [{ key: 'mediaplayer.position', kind: CapabilityKind.Number, numberValue: 46 }],
      })
    })
  })

  it('drag: onChange updates position thumb locally WITHOUT sending a command (commit on release)', () => {
    const device = canonicalMedia([positionCap, durationCap], {
      'mediaplayer.position': { kind: CapabilityKind.Number, number: 45 },
      'mediaplayer.duration': { kind: CapabilityKind.Number, number: 300 },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const slider = screen.getByTestId('position-slider').querySelector('input') as HTMLInputElement
    fireEvent.change(slider, { target: { value: '120' } })

    expect(slider).toHaveValue('120')
    expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).not.toHaveBeenCalled()
  })

  it('position scrubber is disabled when position cap has controllable:false', () => {
    const device = canonicalMedia([{ ...positionCap, controllable: false }, durationCap], {
      'mediaplayer.position': { kind: CapabilityKind.Number, number: 45 },
      'mediaplayer.duration': { kind: CapabilityKind.Number, number: 300 },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('position-slider').querySelector('input')).toBeDisabled()
  })

  it('position scrubber is disabled when canControl is false', () => {
    const device = canonicalMedia([positionCap, durationCap], {
      'mediaplayer.position': { kind: CapabilityKind.Number, number: 45 },
      'mediaplayer.duration': { kind: CapabilityKind.Number, number: 300 },
    })
    render(<MediaPlayerDeviceControl device={device} canControl={false} />, { wrapper: createWrapper() })
    expect(screen.getByTestId('position-slider').querySelector('input')).toBeDisabled()
  })

  it('hides the scrubber when the descriptor omits position max and duration is unknown (live stream)', () => {
    const device = canonicalMedia([positionCapNoMax, durationCap], {
      'mediaplayer.position': { kind: CapabilityKind.Number, number: 0 },
      'mediaplayer.duration': null,
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('position-slider')).toBeNull()
  })

  it('uses the reported duration as the scrubber max when the descriptor omits position max', () => {
    const device = canonicalMedia([positionCapNoMax, durationCap], {
      'mediaplayer.position': { kind: CapabilityKind.Number, number: 45 },
      'mediaplayer.duration': { kind: CapabilityKind.Number, number: 213 },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const slider = screen.getByTestId('position-slider').querySelector('input') as HTMLInputElement
    expect(slider).toBeInTheDocument()
    expect(slider.max).toBe('213')
    expect(slider).toHaveValue('45')
  })
})

describe('MediaPlayerDeviceControl (now-playing + state)', () => {
  it('renders the now-playing title and artist from canonical Text values', () => {
    const device = canonicalMedia([titleCap, artistCap, stateCap], {
      'mediaplayer.mediaTitle': { kind: CapabilityKind.Text, text: 'Aerodynamic' },
      'mediaplayer.mediaArtist': { kind: CapabilityKind.Text, text: 'Daft Punk' },
      'mediaplayer.state': { kind: CapabilityKind.Enum, text: 'playing' },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Aerodynamic — Daft Punk')).toBeInTheDocument()
  })

  it('renders the friendly playback state label from the canonical Enum token', () => {
    const device = canonicalMedia([stateCap], {
      'mediaplayer.state': { kind: CapabilityKind.Enum, text: 'paused' },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('media-state')).toHaveTextContent('Paused')
  })
})

describe('MediaPlayerDeviceControl position the player has not reported', () => {
  it('reads "—" for the unreported position instead of 0:00', () => {
    const device = canonicalMedia([positionCap, durationCap], {
      'mediaplayer.position': null,
      'mediaplayer.duration': { kind: CapabilityKind.Number, number: 300 },
    })
    render(<MediaPlayerDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.getByText('— / 5:00')).toBeInTheDocument()
  })
})
