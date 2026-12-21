import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../../test/userEvent'
import type React from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import type { TypedCameraDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'
import { AppThemeProvider } from '../../../lib/theme-provider'
import * as viewMode from '../../viewMode/useViewMode'
import { CameraDeviceControl } from './CameraDeviceControl'
import { DrawerPresentationContext } from './drawerPresentation'
import * as media from '../camera/useCameraMedia'
import { cameraSocketMock, lastCameraSocket } from '../../../test/cameraSocketMock'
import { cameraWebRtcMock } from '../../../test/cameraWebRtcMock'

const DEVICE_ID = '11111111-2222-3333-4444-555555555555'

let sendCommand: ReturnType<typeof vi.spyOn>

beforeEach(() => {
  sendCommand = vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function stubMedia(kind: 'stream' | 'unavailable' | 'snapshot' = 'stream', streamGeneration = 0) {
  const handlers = { onMediaError: vi.fn(), onMediaPlaying: vi.fn(), onStillLoaded: vi.fn(), onWebRtcFailed: vi.fn() }
  return vi.spyOn(media, 'useCameraMedia').mockImplementation((_deviceId, options) => {
    const settled = options?.stillsOnly === true && kind === 'stream' ? 'snapshot' : kind
    return {
      kind: settled,
      webRtcUrl: null,
      socketUrl: settled === 'stream' ? '/media/stream.ws' : null,
      streamUrl: settled === 'stream' ? '/media/stream.mp4' : null,
      snapshotUrl: settled === 'unavailable' ? null : '/media/snapshot',
      notice: null,
      maxViewers: 4,
      webRtcDeadlineMs: 20_000,
      streamGeneration,
      ...handlers,
    }
  })
}

function stubViewMode(mode: 'basic' | 'advanced') {
  vi.spyOn(viewMode, 'useViewMode').mockReturnValue({
    mode,
    canUseAdvanced: mode === 'advanced',
    setMode: vi.fn(),
  })
}

function makeCamera(
  capabilities: CapabilityAvailability[] = [],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null> = {},
): TypedCameraDevice {
  return {
    id: DEVICE_ID,
    deviceType: 'Camera',
    friendlyName: 'C922',
    availability: 'Online',
    isControllable: true,
    effectiveAccess: {
      deviceId: DEVICE_ID,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    availabilityDescriptor: { deviceType: 'Camera', capabilities },
    canonicalState,
    unmappedProperties: [],
  } as unknown as TypedCameraDevice
}

function renderControl(ui: React.ReactElement) {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  const wrap = (node: React.ReactElement) => (
    <QueryClientProvider client={client}>
      <AppThemeProvider>{node}</AppThemeProvider>
    </QueryClientProvider>
  )
  const result = render(wrap(ui))
  return { ...result, push: (next: React.ReactElement) => result.rerender(wrap(next)) }
}

const number = (key: string, label: string, extra: Partial<CapabilityAvailability> = {}): CapabilityAvailability =>
  ({ key, kind: CapabilityKind.Number, controllable: true, label, ...extra }) as CapabilityAvailability

const toggle = (key: string, label: string, controllable = true): CapabilityAvailability =>
  ({ key, kind: CapabilityKind.Toggle, controllable, label }) as CapabilityAvailability

const enumCap = (key: string, label: string, tokens: string[], controllable = true): CapabilityAvailability =>
  ({ key, kind: CapabilityKind.Enum, controllable, label, allowedTokens: tokens }) as CapabilityAvailability

function g350(): TypedCameraDevice {
  return makeCamera(
    [
      number('camera.frameRate', 'Frame rate', { controllable: false, unit: 'fps' }),
      toggle('camera.livestreamPrivacy', 'Livestream privacy'),
      toggle('camera.microphoneMuted', 'Microphone muted'),
      number('camera.microphoneVolume', 'Microphone volume', { unit: 'percent', min: 0, max: 100 }),
      toggle('camera.motion', 'Motion', false),
      enumCap('camera.nightVision', 'Night vision', ['off', 'on', 'auto']),
      number('camera.pan', 'Pan', { unit: 'degree', min: -170, max: 170 }),
      toggle('camera.privacyShutter', 'Privacy shutter', false),
      toggle('camera.ptzMoving', 'Ptz moving', false),
      toggle('camera.recordingPrivacy', 'Recording privacy'),
      toggle('camera.speakerMuted', 'Speaker muted'),
      number('camera.speakerVolume', 'Speaker volume', { unit: 'percent', min: 0, max: 100 }),
      number('camera.tilt', 'Tilt', { unit: 'degree', min: -20, max: 90 }),
      enumCap('camera.twoWayTalk', 'Two way talk', ['none', 'half_duplex', 'full_duplex'], false),
      number('camera.zoom', 'Zoom', { unit: 'percent', min: 0, max: 100 }),
    ],
    {
      'camera.frameRate': { kind: CapabilityKind.Number, number: 15 },
      'camera.livestreamPrivacy': { kind: CapabilityKind.Toggle, toggle: false },
      'camera.microphoneMuted': { kind: CapabilityKind.Toggle, toggle: false },
      'camera.microphoneVolume': { kind: CapabilityKind.Number, number: 70 },
      'camera.motion': { kind: CapabilityKind.Toggle, toggle: false },
      'camera.nightVision': { kind: CapabilityKind.Enum, text: 'auto' },
      'camera.pan': { kind: CapabilityKind.Number, number: -12 },
      'camera.privacyShutter': { kind: CapabilityKind.Toggle, toggle: false },
      'camera.ptzMoving': { kind: CapabilityKind.Toggle, toggle: false },
      'camera.recordingPrivacy': { kind: CapabilityKind.Toggle, toggle: false },
      'camera.speakerMuted': { kind: CapabilityKind.Toggle, toggle: false },
      'camera.speakerVolume': { kind: CapabilityKind.Number, number: 55 },
      'camera.tilt': { kind: CapabilityKind.Number, number: 8 },
      'camera.twoWayTalk': { kind: CapabilityKind.Enum, text: 'half_duplex' },
      'camera.zoom': { kind: CapabilityKind.Number, number: 40 },
    },
  )
}

const travelling = (pan: number, moving: boolean): TypedCameraDevice =>
  makeCamera(
    [number('camera.pan', 'Pan', { unit: 'degree', min: -170, max: 170 }), toggle('camera.ptzMoving', 'Ptz moving', false)],
    {
      'camera.pan': { kind: CapabilityKind.Number, number: pan },
      'camera.ptzMoving': { kind: CapabilityKind.Toggle, toggle: moving },
    },
  )

type CommandValue = { key: string; numberValue?: number; boolValue?: boolean; tokenValue?: string; textValue?: string }

function lastCommand(): CommandValue[] {
  const call = sendCommand.mock.calls.at(-1)
  return (call?.[1] as { values: CommandValue[] }).values
}

describe('CameraDeviceControl', () => {

  it('does not repaint its controls while stream-info keeps failing', async () => {
    vi.useFakeTimers()
    try {
      vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockRejectedValue(
        Object.assign(new Error('camera offline'), { status: 503 }),
      )

      const { container } = renderControl(<CameraDeviceControl device={g350()} canControl />)
      await act(async () => { await vi.advanceTimersByTimeAsync(50) })

      let writes = 0
      const observer = new MutationObserver((records) => { writes += records.length })
      observer.observe(container, { childList: true, subtree: true, attributes: true })

      await act(async () => { await vi.advanceTimersByTimeAsync(15_500) })
      observer.disconnect()

      expect(writes).toBe(0)
    } finally {
      vi.useRealTimers()
    }
  })

  it('shows the picture for a raw-only camera that declares no capabilities', () => {
    stubMedia()

    const { container } = renderControl(<CameraDeviceControl device={makeCamera()} canControl />)

    expect(container.querySelector('video')?.getAttribute('data-camera-socket')).toBe('/media/stream.ws')
  })

  it('grows no controls for a camera whose only capability is the transport it cannot set', () => {
    stubMedia()

    const device = makeCamera(
      [enumCap('camera.streamState', 'Stream state', ['idle', 'streaming', 'unavailable'], false)],
      { 'camera.streamState': { kind: CapabilityKind.Enum, text: 'streaming' } },
    )

    renderControl(<CameraDeviceControl device={device} canControl />)

    expect(screen.getByTestId('camera-stream-state')).toHaveTextContent('Streaming')
    for (const role of ['switch', 'slider', 'combobox'] as const) {
      expect(screen.queryAllByRole(role)).toHaveLength(0)
    }
  })

  it('names what the stream-state chip is about', () => {
    stubMedia()

    const device = makeCamera(
      [enumCap('camera.streamState', 'Stream state', ['idle', 'streaming', 'unavailable'], false)],
      { 'camera.streamState': { kind: CapabilityKind.Enum, text: 'idle' } },
    )

    renderControl(<CameraDeviceControl device={device} canControl />)

    expect(screen.getByTestId('camera-stream-state')).toHaveTextContent('Stream state: Idle')
  })

  it('renders a control for every capability the device calls controllable', () => {
    stubMedia()

    renderControl(<CameraDeviceControl device={g350()} canControl />)

    expect(screen.getByRole('switch', { name: 'Livestream privacy' })).toBeEnabled()
    expect(screen.getByRole('switch', { name: 'Recording privacy' })).toBeEnabled()
    expect(screen.getByRole('slider', { name: 'Zoom' })).toBeInTheDocument()
    expect(screen.getByRole('slider', { name: 'Microphone volume' })).toBeInTheDocument()
    expect(screen.getByRole('slider', { name: 'Speaker volume' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Mute Microphone' })).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Pan right' })).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Tilt up' })).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Auto' })).toBeInTheDocument()
  })

  it('renders a capability the device calls non-controllable as state, never as a dead control', () => {
    stubMedia()

    renderControl(<CameraDeviceControl device={g350()} canControl />)

    expect(screen.getByTestId('capability-camera.motion-value')).toHaveTextContent('Clear')
    expect(screen.queryByRole('switch', { name: 'Motion' })).not.toBeInTheDocument()
  })

  it('leaves Diagnostic-role state to the Diagnostics tab instead of drawing it as overview rows', () => {
    stubMedia()

    renderControl(<CameraDeviceControl device={g350()} canControl />)

    for (const key of ['camera.ptzMoving', 'camera.frameRate', 'camera.twoWayTalk']) {
      expect(screen.queryByTestId(`capability-${key}-value`)).not.toBeInTheDocument()
    }
    expect(screen.queryByText('Stopped')).not.toBeInTheDocument()
    expect(screen.queryByRole('slider', { name: 'Frame rate' })).not.toBeInTheDocument()
  })

  it('still names a moving lens on the picture, though it draws no moving row', () => {
    stubMedia()

    renderControl(<CameraDeviceControl device={travelling(0, true)} canControl />)

    expect(screen.getAllByText('Moving').length).toBeGreaterThan(0)
    expect(screen.queryByTestId('capability-camera.ptzMoving-value')).not.toBeInTheDocument()
  })

  it('renders nothing at all for a capability the descriptor does not declare', () => {
    stubMedia()

    renderControl(<CameraDeviceControl device={g350()} canControl />)

    expect(screen.queryByRole('switch', { name: 'Recording' })).not.toBeInTheDocument()
    expect(screen.queryByText('Chime')).not.toBeInTheDocument()
    expect(screen.queryByText('Indicators')).not.toBeInTheDocument()
  })

  it('does not claim a value for a capability the camera has declared but not reported', () => {
    stubMedia()

    const device = makeCamera(
      [number('camera.zoom', 'Zoom', { unit: 'percent', min: 0, max: 100 }), toggle('camera.hdrMode', 'HDR mode')],
      { 'camera.zoom': null, 'camera.hdrMode': null },
    )

    renderControl(<CameraDeviceControl device={device} canControl />)

    expect(screen.getByTestId('capability-camera.zoom-value')).toHaveTextContent('—')
    expect(screen.getByText('Unknown')).toBeInTheDocument()
  })

  it('commits a slider once, on release, with the value the operator let go of', async () => {
    stubMedia()

    renderControl(<CameraDeviceControl device={g350()} canControl />)
    const slider = screen.getByRole('slider', { name: 'Zoom' })

    fireEvent.keyDown(slider, { key: 'ArrowRight' })

    await waitFor(() => expect(sendCommand).toHaveBeenCalledTimes(1))
    expect(lastCommand()).toEqual([{ key: 'camera.zoom', kind: CapabilityKind.Number, numberValue: 41 }])
  })

  it('sends one pan target for a burst of presses, carrying the later position', async () => {
    vi.useFakeTimers()
    try {
      stubMedia()
      renderControl(<CameraDeviceControl device={g350()} canControl />)
      const right = screen.getByRole('button', { name: 'Pan right' })

      fireEvent.click(right)
      fireEvent.click(right)
      await act(async () => { await vi.advanceTimersByTimeAsync(1000) })

      expect(sendCommand).toHaveBeenCalledTimes(1)
      expect(lastCommand()).toEqual([{ key: 'camera.pan', kind: CapabilityKind.Number, numberValue: 22 }])
    } finally {
      vi.useRealTimers()
    }
  })

  it('refuses a nudge that would leave the axis range instead of letting the backend reject it', () => {
    stubMedia()

    const device = makeCamera(
      [number('camera.pan', 'Pan', { unit: 'degree', min: -170, max: 170 })],
      { 'camera.pan': { kind: CapabilityKind.Number, number: 170 } },
    )

    renderControl(<CameraDeviceControl device={device} canControl />)
    const right = screen.getByRole('button', { name: 'Pan right' })

    expect(right).toHaveAttribute('aria-disabled', 'true')
    fireEvent.click(right)
    expect(sendCommand).not.toHaveBeenCalled()
  })

  it('cannot aim an axis whose position the camera has never reported', () => {
    stubMedia()

    const device = makeCamera(
      [number('camera.pan', 'Pan', { unit: 'degree', min: -170, max: 170 })],
      { 'camera.pan': null },
    )

    renderControl(<CameraDeviceControl device={device} canControl />)

    expect(screen.getByRole('button', { name: 'Pan right' })).toHaveAttribute('aria-disabled', 'true')
    expect(screen.getByRole('button', { name: 'Pan left' })).toHaveAttribute('aria-disabled', 'true')
  })

  it('keeps the pad usable while the camera is moving, because a new target is the only way to interrupt', () => {
    stubMedia()

    const moving = makeCamera(
      [number('camera.pan', 'Pan', { unit: 'degree', min: -170, max: 170 }), toggle('camera.ptzMoving', 'Ptz moving', false)],
      {
        'camera.pan': { kind: CapabilityKind.Number, number: 0 },
        'camera.ptzMoving': { kind: CapabilityKind.Toggle, toggle: true },
      },
    )

    renderControl(<CameraDeviceControl device={moving} canControl />)

    expect(screen.getByTestId('ptz-moving')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Pan right' })).toBeEnabled()
  })

  it('holds the aim for the whole travel however long it takes, not for a fixed window', async () => {
    vi.useFakeTimers()
    try {
      stubMedia()
      const { push } = renderControl(<CameraDeviceControl device={travelling(0, false)} canControl />)

      fireEvent.click(screen.getByRole('button', { name: 'Pan right' }))
      await act(async () => { await vi.advanceTimersByTimeAsync(300) })
      expect(sendCommand).toHaveBeenCalledTimes(1)

      push(<CameraDeviceControl device={travelling(4, true)} canControl />)
      await act(async () => { await vi.advanceTimersByTimeAsync(16_000) })
      expect(screen.getByTestId('ptz-pan-position')).toHaveTextContent('17°')

      push(<CameraDeviceControl device={travelling(16, false)} canControl />)
      expect(screen.getByTestId('ptz-pan-position')).toHaveTextContent('17°')
      await act(async () => { await vi.advanceTimersByTimeAsync(2_100) })
      expect(screen.getByTestId('ptz-pan-position')).toHaveTextContent('16°')
    } finally {
      vi.useRealTimers()
    }
  })

  it('settles on the plain window for a camera that declares no movement flag', async () => {
    vi.useFakeTimers()
    try {
      stubMedia()
      const flagless = (pan: number) =>
        makeCamera([number('camera.pan', 'Pan', { unit: 'degree', min: -170, max: 170 })], {
          'camera.pan': { kind: CapabilityKind.Number, number: pan },
        })
      const { push } = renderControl(<CameraDeviceControl device={flagless(0)} canControl />)

      fireEvent.click(screen.getByRole('button', { name: 'Pan right' }))
      await act(async () => { await vi.advanceTimersByTimeAsync(300) })
      push(<CameraDeviceControl device={flagless(3)} canControl />)

      expect(screen.getByTestId('ptz-pan-position')).toHaveTextContent('17°')
      await act(async () => { await vi.advanceTimersByTimeAsync(2_100) })
      expect(screen.getByTestId('ptz-pan-position')).toHaveTextContent('3°')
    } finally {
      vi.useRealTimers()
    }
  })

  it('gives the aim up at the cap for a camera that never clears the flag', async () => {
    vi.useFakeTimers()
    try {
      stubMedia()
      const { push } = renderControl(<CameraDeviceControl device={travelling(0, false)} canControl />)

      fireEvent.click(screen.getByRole('button', { name: 'Pan right' }))
      await act(async () => { await vi.advanceTimersByTimeAsync(300) })
      push(<CameraDeviceControl device={travelling(4, true)} canControl />)

      await act(async () => { await vi.advanceTimersByTimeAsync(290_000) })
      expect(screen.getByTestId('ptz-pan-position')).toHaveTextContent('17°')
      await act(async () => { await vi.advanceTimersByTimeAsync(11_000) })
      expect(screen.getByTestId('ptz-pan-position')).toHaveTextContent('4°')
    } finally {
      vi.useRealTimers()
    }
  })

  it('works when the camera has no picture at all, which is the whole Matter case', async () => {
    stubMedia('unavailable')

    renderControl(<CameraDeviceControl device={g350()} canControl />)

    expect(screen.getByTestId('camera-no-picture-note')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('switch', { name: 'Livestream privacy' }))

    await waitFor(() => expect(sendCommand).toHaveBeenCalledTimes(1))
    expect(lastCommand()).toEqual([{ key: 'camera.livestreamPrivacy', kind: CapabilityKind.Toggle, boolValue: true }])
  })

  it('dispatches nothing for a viewer who may not control the device', async () => {
    stubMedia()

    renderControl(<CameraDeviceControl device={g350()} canControl={false} />)

    expect(screen.getByRole('switch', { name: 'Livestream privacy' })).toBeDisabled()
    const right = screen.getByRole('button', { name: 'Pan right' })
    expect(right).toHaveAttribute('aria-disabled', 'true')

    fireEvent.click(right)
    fireEvent.click(screen.getByRole('button', { name: 'Mute Microphone' }))
    fireEvent.keyDown(screen.getByRole('slider', { name: 'Zoom' }), { key: 'ArrowRight' })

    expect(sendCommand).not.toHaveBeenCalled()
  })

  it('renders a control for a controllable capability no hand-built group claims', async () => {
    stubMedia()

    const device = makeCamera(
      [toggle('camera.motion', 'Motion', true)],
      { 'camera.motion': { kind: CapabilityKind.Toggle, toggle: false } },
    )

    renderControl(<CameraDeviceControl device={device} canControl />)
    await userEvent.click(screen.getByRole('switch', { name: 'Motion' }))

    await waitFor(() => expect(sendCommand).toHaveBeenCalledTimes(1))
    expect(lastCommand()).toEqual([{ key: 'camera.motion', kind: CapabilityKind.Toggle, boolValue: true }])
  })

  it('sends each mute and volume to its OWN capability, not its neighbour', async () => {
    stubMedia()

    renderControl(<CameraDeviceControl device={g350()} canControl />)

    await userEvent.click(screen.getByRole('button', { name: 'Mute Speaker' }))
    await waitFor(() => expect(sendCommand).toHaveBeenCalledTimes(1))
    expect(lastCommand()).toEqual([{ key: 'camera.speakerMuted', kind: CapabilityKind.Toggle, boolValue: true }])

    fireEvent.keyDown(screen.getByRole('slider', { name: 'Speaker volume' }), { key: 'ArrowRight' })
    await waitFor(() => expect(sendCommand).toHaveBeenCalledTimes(2))
    expect(lastCommand()).toEqual([{ key: 'camera.speakerVolume', kind: CapabilityKind.Number, numberValue: 56 }])

    fireEvent.keyDown(screen.getByRole('slider', { name: 'Microphone volume' }), { key: 'ArrowLeft' })
    await waitFor(() => expect(sendCommand).toHaveBeenCalledTimes(3))
    expect(lastCommand()).toEqual([{ key: 'camera.microphoneVolume', kind: CapabilityKind.Number, numberValue: 69 }])
  })

  it('sends the NEGATION of what a switch currently reports, from the tile as well as the panel', async () => {
    stubMedia()

    renderControl(<CameraDeviceControl device={g350()} canControl compact />)

    await userEvent.click(screen.getByRole('switch', { name: 'Livestream privacy' }))
    await waitFor(() => expect(sendCommand).toHaveBeenCalledTimes(1))
    expect(lastCommand()).toEqual([{ key: 'camera.livestreamPrivacy', kind: CapabilityKind.Toggle, boolValue: true }])

    await userEvent.click(screen.getByRole('switch', { name: 'Microphone muted' }))
    await waitFor(() => expect(sendCommand).toHaveBeenCalledTimes(2))
    expect(lastCommand()).toEqual([{ key: 'camera.microphoneMuted', kind: CapabilityKind.Toggle, boolValue: true }])
  })

  it('clamps a nudge to the axis limit rather than sending the position past it', async () => {
    vi.useFakeTimers()
    try {
      stubMedia()
      const device = makeCamera(
        [number('camera.pan', 'Pan', { unit: 'degree', min: -170, max: 170 })],
        { 'camera.pan': { kind: CapabilityKind.Number, number: 160 } },
      )

      renderControl(<CameraDeviceControl device={device} canControl />)
      fireEvent.click(screen.getByRole('button', { name: 'Pan right' }))
      await act(async () => { await vi.advanceTimersByTimeAsync(1000) })

      expect(lastCommand()).toEqual([{ key: 'camera.pan', kind: CapabilityKind.Number, numberValue: 170 }])
    } finally {
      vi.useRealTimers()
    }
  })

  it('lets a slider drag supersede a pad target still inside its commit window', async () => {
    vi.useFakeTimers()
    try {
      stubMedia()
      renderControl(<CameraDeviceControl device={g350()} canControl />)

      fireEvent.click(screen.getByRole('button', { name: 'Pan right' }))
      fireEvent.change(screen.getByRole('slider', { name: 'Pan' }), { target: { value: '102' } })
      await act(async () => { await vi.advanceTimersByTimeAsync(1000) })

      expect(sendCommand).toHaveBeenCalledTimes(1)
      expect(lastCommand()).toEqual([{ key: 'camera.pan', kind: CapabilityKind.Number, numberValue: 102 }])
    } finally {
      vi.useRealTimers()
    }
  })

  it('centres both axes from one press when the descriptor bounds them', async () => {
    vi.useFakeTimers()
    try {
      stubMedia()
      renderControl(<CameraDeviceControl device={g350()} canControl />)

      fireEvent.click(screen.getByTestId('ptz-home'))
      await act(async () => { await vi.advanceTimersByTimeAsync(1000) })

      expect(lastCommand()).toEqual([
        { key: 'camera.pan', kind: CapabilityKind.Number, numberValue: 0 },
        { key: 'camera.tilt', kind: CapabilityKind.Number, numberValue: 0 },
      ])
    } finally {
      vi.useRealTimers()
    }
  })

  it('takes the bounds the CATALOG imposes when the producer declared none', () => {
    stubMedia()

    const device = makeCamera(
      [number('camera.zoom', 'Zoom', { unit: 'percent' })],
      { 'camera.zoom': { kind: CapabilityKind.Number, number: 40 } },
    )

    renderControl(<CameraDeviceControl device={device} canControl />)
    const slider = screen.getByRole('slider', { name: 'Zoom' })

    expect(slider).toHaveAttribute('min', '0')
    expect(slider).toHaveAttribute('max', '100')
  })

  it('renders a state-only capability the descriptor declares ALONE', () => {
    stubMedia()

    for (const [capability, state, expected] of [
      [toggle('camera.motion', 'Motion', false), { kind: CapabilityKind.Toggle, toggle: false }, 'Clear'],
    ] as const) {
      const { unmount } = renderControl(
        <CameraDeviceControl device={makeCamera([capability], { [capability.key]: state })} canControl />,
      )
      expect(screen.getByTestId(`capability-${capability.key}-value`)).toHaveTextContent(expected)
      unmount()
    }
  })

  it('shows a declared stream state the camera has not reported yet', () => {
    stubMedia()

    const device = makeCamera(
      [enumCap('camera.streamState', 'Stream state', ['idle', 'streaming'], false)],
      { 'camera.streamState': null },
    )

    renderControl(<CameraDeviceControl device={device} canControl />)

    expect(screen.getByTestId('camera-stream-state')).toHaveTextContent('—')
  })

  it('withholds a dependent control while the capability it depends on is off', () => {
    stubMedia()

    const device = makeCamera(
      [
        toggle('camera.statusLight', 'Status light'),
        enumCap('camera.statusLightBrightness', 'Status light brightness', ['auto', 'low', 'medium', 'high']),
      ],
      {
        'camera.statusLight': { kind: CapabilityKind.Toggle, toggle: false },
        'camera.statusLightBrightness': { kind: CapabilityKind.Enum, text: 'medium' },
      },
    )

    renderControl(<CameraDeviceControl device={device} canControl />)

    const chips = within(screen.getByTestId('capability-camera.statusLightBrightness')).getAllByRole('button')
    expect(chips).toHaveLength(4)
    chips.forEach(chip => expect(chip).toHaveAttribute('aria-disabled', 'true'))
  })

  it('offers a free text field for an open enum whose driver declared no options', async () => {
    stubMedia()

    const device = makeCamera(
      [{ key: 'camera.chimeSound', kind: CapabilityKind.OpenEnum, controllable: true, label: 'Chime sound' } as CapabilityAvailability],
      { 'camera.chimeSound': { kind: CapabilityKind.OpenEnum, text: 'ding' } },
    )

    renderControl(<CameraDeviceControl device={device} canControl />)
    const field = screen.getByTestId('capability-camera.chimeSound')
    expect(field).toHaveValue('ding')

    await userEvent.clear(field)
    await userEvent.type(field, 'chime2')
    fireEvent.blur(field)

    await waitFor(() => expect(sendCommand).toHaveBeenCalledTimes(1))
    expect(lastCommand()).toEqual([{ key: 'camera.chimeSound', kind: CapabilityKind.OpenEnum, textValue: 'chime2' }])
  })

  it('carries a still and the two tile-sized actions when the caller asks for compact', () => {
    stubMedia()

    const { container } = renderControl(<CameraDeviceControl device={g350()} canControl compact />)

    expect(container.querySelector('video')).toBeNull()
    expect(container.querySelector('img')?.getAttribute('src')).toMatch(/^\/media\/snapshot/)
    expect(screen.getByRole('switch', { name: 'Livestream privacy' })).toBeInTheDocument()
    expect(screen.getByRole('switch', { name: 'Microphone muted' })).toBeInTheDocument()
    expect(screen.queryAllByRole('slider')).toHaveLength(0)
    expect(screen.queryByRole('button', { name: 'Pan right' })).not.toBeInTheDocument()
  })
})

describe('CameraDeviceControl collapsed on a device list', () => {
  const withBadges = () =>
    makeCamera(
      [
        toggle('camera.livestreamPrivacy', 'Livestream privacy'),
        toggle('camera.microphoneMuted', 'Microphone muted'),
        toggle('camera.motion', 'Motion', false),
        toggle('camera.recording', 'Recording', false),
      ],
      {
        'camera.livestreamPrivacy': { kind: CapabilityKind.Toggle, toggle: false },
        'camera.microphoneMuted': { kind: CapabilityKind.Toggle, toggle: false },
        'camera.motion': { kind: CapabilityKind.Toggle, toggle: true },
        'camera.recording': { kind: CapabilityKind.Toggle, toggle: true },
      },
    )

  it('mounts no picture and asks for no media until Show preview', async () => {
    const spy = stubMedia()

    const { container } = renderControl(<CameraDeviceControl device={g350()} canControl compact collapsiblePreview />)

    expect(spy).not.toHaveBeenCalled()
    expect(container.querySelector('img, video')).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: /^Show preview of / }))

    expect(spy).toHaveBeenCalled()
    expect(container.querySelector('img')).not.toBeNull()
  })

  it('unmounts the picture on Hide preview', async () => {
    stubMedia()

    const { container } = renderControl(<CameraDeviceControl device={g350()} canControl compact collapsiblePreview />)
    await userEvent.click(screen.getByRole('button', { name: /^Show preview of / }))
    await userEvent.click(screen.getByRole('button', { name: /^Hide preview of / }))

    expect(container.querySelector('img, video')).toBeNull()
    expect(screen.getByRole('button', { name: /^Show preview of / })).toBeInTheDocument()
  })

  it('keeps motion and recording on screen while collapsed', () => {
    stubMedia()

    renderControl(<CameraDeviceControl device={withBadges()} canControl compact collapsiblePreview />)

    expect(screen.getByText('Motion')).toBeInTheDocument()
    expect(screen.getByText('Recording')).toBeInTheDocument()
  })

  it('keeps the privacy and microphone switches working while collapsed', async () => {
    stubMedia()

    renderControl(<CameraDeviceControl device={g350()} canControl compact collapsiblePreview />)
    await userEvent.click(screen.getByRole('switch', { name: 'Livestream privacy' }))

    await waitFor(() => expect(sendCommand).toHaveBeenCalledTimes(1))
    expect(lastCommand()).toEqual([{ key: 'camera.livestreamPrivacy', kind: CapabilityKind.Toggle, boolValue: true }])
    expect(screen.getByRole('switch', { name: 'Microphone muted' })).toBeInTheDocument()
  })

  it('puts the switches on the same row as the button, so a collapsed card is one line', () => {
    stubMedia()

    renderControl(<CameraDeviceControl device={g350()} canControl compact collapsiblePreview />)

    const row = screen.getByRole('button', { name: /^Show preview of / }).parentElement as HTMLElement
    expect(within(row).getByRole('switch', { name: 'Livestream privacy' })).toBeInTheDocument()
    expect(within(row).getByRole('switch', { name: 'Microphone muted' })).toBeInTheDocument()
  })

  it('says why instead of offering a preview that cannot be shown', () => {
    const spy = stubMedia()
    const shut = makeCamera(
      [toggle('camera.privacyShutter', 'Privacy shutter', false)],
      { 'camera.privacyShutter': { kind: CapabilityKind.Toggle, toggle: true } },
    )

    renderControl(<CameraDeviceControl device={shut} canControl compact collapsiblePreview />)

    expect(screen.getByText('The privacy shutter is closed.')).toBeInTheDocument()
    expect(screen.queryByText('Privacy shutter closed')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^Show preview of / })).not.toBeInTheDocument()
    expect(spy).not.toHaveBeenCalled()
  })

  it('says the camera is offline instead of offering a preview that would only show a notice', () => {
    const spy = stubMedia()
    const offline = { ...g350(), availability: 'Offline' } as TypedCameraDevice

    renderControl(<CameraDeviceControl device={offline} canControl compact collapsiblePreview />)

    expect(screen.getByText('The camera is offline.')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^Show preview of / })).not.toBeInTheDocument()
    expect(spy).not.toHaveBeenCalled()
  })

  it('names an unreported inline switch as unknown rather than off', () => {
    stubMedia()
    const unset = makeCamera([toggle('camera.livestreamPrivacy', 'Livestream privacy', true)], {})

    renderControl(<CameraDeviceControl device={unset} canControl compact collapsiblePreview />)

    const unknown = screen.getByRole('switch', { name: 'Livestream privacy' })
    expect(unknown).not.toBeChecked()
    expect(unknown).toHaveAccessibleDescription('Unknown')
  })

  it('leaves the picture on screen for a compact camera that is not collapsible', () => {
    stubMedia()

    const { container } = renderControl(<CameraDeviceControl device={g350()} canControl compact />)

    expect(container.querySelector('img')).not.toBeNull()
    expect(screen.queryByRole('button', { name: /^Show preview of / })).not.toBeInTheDocument()
  })
})

describe('CameraDeviceControl diagnostics', () => {
  const openDetails = async () => {
    await userEvent.click(await screen.findByRole('button', { name: 'Connection details' }))
  }

  it('names what the picture is made of in Advanced', async () => {
    stubMedia()
    stubViewMode('advanced')

    renderControl(<CameraDeviceControl device={makeCamera()} canControl />)

    expect(screen.queryByTestId('camera-diagnostics')).toBeNull()
    await openDetails()
    await waitFor(() => expect(screen.getByTestId('camera-diagnostics-transport')).toHaveTextContent('fMP4'))
    expect(screen.getByTestId('camera-diagnostics-phase')).toBeInTheDocument()
  })

  it('offers no connection details while nothing has been measured', async () => {
    stubMedia('unavailable')
    stubViewMode('advanced')

    renderControl(<CameraDeviceControl device={makeCamera()} canControl />)

    await waitFor(() => expect(screen.getByTestId('camera-device-control')).toBeInTheDocument())
    expect(screen.queryByRole('button', { name: 'Connection details' })).toBeNull()
  })

  it('shows no measurements at all in Basic', async () => {
    stubMedia()
    stubViewMode('basic')

    renderControl(<CameraDeviceControl device={makeCamera()} canControl />)

    await waitFor(() => expect(screen.getByTestId('camera-device-control')).toBeInTheDocument())
    expect(screen.queryByTestId('camera-diagnostics')).toBeNull()
    expect(screen.queryByRole('button', { name: 'Connection details' })).toBeNull()
  })

  it('drops what the last rung measured when the ladder moves', async () => {
    stubMedia()
    stubViewMode('advanced')
    const view = renderControl(<CameraDeviceControl device={makeCamera()} canControl />)
    await openDetails()
    await waitFor(() => expect(screen.getByTestId('camera-diagnostics-transport')).toHaveTextContent('fMP4'))
    expect(screen.getByTestId('camera-diagnostics-phase')).toBeInTheDocument()

    stubMedia('snapshot')
    view.push(<CameraDeviceControl device={makeCamera()} canControl />)

    await waitFor(() =>
      expect(screen.getByTestId('camera-diagnostics-transport')).toHaveTextContent('Snapshots'))
    expect(screen.queryByTestId('camera-diagnostics-phase')).toBeNull()
  })

  it('has something to show the moment Advanced is switched on mid-session', async () => {
    stubMedia()
    stubViewMode('basic')
    const view = renderControl(<CameraDeviceControl device={makeCamera()} canControl />)
    await waitFor(() => expect(screen.getByTestId('camera-device-control')).toBeInTheDocument())
    expect(screen.queryByTestId('camera-diagnostics')).toBeNull()

    stubViewMode('advanced')
    view.push(<CameraDeviceControl device={makeCamera()} canControl />)

    await openDetails()
    await waitFor(() => expect(screen.getByTestId('camera-diagnostics-phase')).toHaveTextContent('Connecting'))
  })

  it('shows no measurements on the compact surface, whatever the mode', async () => {
    stubMedia()
    stubViewMode('advanced')

    renderControl(<CameraDeviceControl device={makeCamera()} canControl compact />)

    await waitFor(() => expect(screen.getByTestId('camera-device-control-compact')).toBeInTheDocument())
    expect(screen.queryByTestId('camera-diagnostics')).toBeNull()
    expect(screen.queryByRole('button', { name: 'Connection details' })).toBeNull()
  })
})

describe('CameraDeviceControl and the cost of a tile', () => {
  const INFO = {
    snapshot: `/api/devices/${DEVICE_ID}/camera/snapshot`,
    mse: `/api/devices/${DEVICE_ID}/camera/stream.mp4`,
    socket: `/api/devices/${DEVICE_ID}/camera/stream.ws`,
    webRtc: `/api/devices/${DEVICE_ID}/camera/webrtc.ws`,
    maxViewers: 3,
  }

  it('opens no socket and no peer connection, whatever the camera offers', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(INFO as never)

    const { container } = renderControl(<CameraDeviceControl device={g350()} canControl compact />)
    await waitFor(() => expect(container.querySelector('img, video')).not.toBeNull())

    expect(cameraSocketMock.sockets).toHaveLength(0)
    expect(cameraWebRtcMock.peers).toHaveLength(0)
    expect(container.querySelector('video')).toBeNull()
  })

  it('does open one on the full panel, which is what makes that assertion able to fail', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(INFO as never)

    const { container } = renderControl(<CameraDeviceControl device={g350()} canControl />)
    await waitFor(() => expect(container.querySelector('video')).not.toBeNull())

    expect(cameraSocketMock.sockets.length).toBeGreaterThan(0)
  })

  it('names live-only rather than looking broken when the camera publishes no still', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(
      { snapshot: null, mse: null, socket: null, webRtc: INFO.webRtc, maxViewers: 3 } as never,
    )

    const { container } = renderControl(<CameraDeviceControl device={g350()} canControl compact />)

    await waitFor(() =>
      expect(screen.getByText('This camera has no still picture, only live video.')).toBeInTheDocument())
    expect(cameraSocketMock.sockets).toHaveLength(0)
    expect(cameraWebRtcMock.peers).toHaveLength(0)
    expect(container.querySelector('video')).toBeNull()
  })

  it('drops the still when the privacy shutter is closed', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(INFO as never)
    const shut = makeCamera(
      [toggle('camera.privacyShutter', 'Privacy shutter', false)],
      { 'camera.privacyShutter': { kind: CapabilityKind.Toggle, toggle: true } },
    )

    const { container } = renderControl(<CameraDeviceControl device={shut} canControl compact />)

    await waitFor(() => expect(screen.getByText('The privacy shutter is closed.')).toBeInTheDocument())
    expect(container.querySelector('img')).toBeNull()
  })

  it('drops the still when the tile\'s own livestream-privacy switch is on', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(INFO as never)
    const private_ = makeCamera(
      [toggle('camera.livestreamPrivacy', 'Livestream privacy')],
      { 'camera.livestreamPrivacy': { kind: CapabilityKind.Toggle, toggle: true } },
    )

    const { container } = renderControl(<CameraDeviceControl device={private_} canControl compact />)

    await waitFor(() => expect(screen.getByText('Livestream privacy is on.')).toBeInTheDocument())
    expect(container.querySelector('img')).toBeNull()
  })

  it('leaves the full panel\'s live picture alone, which is what makes suppression tile-only', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(INFO as never)
    const shut = makeCamera(
      [toggle('camera.privacyShutter', 'Privacy shutter', false)],
      { 'camera.privacyShutter': { kind: CapabilityKind.Toggle, toggle: true } },
    )

    const { container } = renderControl(<CameraDeviceControl device={shut} canControl />)

    await waitFor(() => expect(container.querySelector('video')).not.toBeNull())
    expect(screen.queryByText('The privacy shutter is closed.')).not.toBeInTheDocument()
  })

  const privateCamera = (on: boolean) => makeCamera(
    [toggle('camera.livestreamPrivacy', 'Livestream privacy')],
    { 'camera.livestreamPrivacy': { kind: CapabilityKind.Toggle, toggle: on } },
  )

  it('says livestream privacy is on rather than running the live picture against it', async () => {
    const info = vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(INFO as never)

    const { container } = renderControl(<CameraDeviceControl device={privateCamera(true)} canControl />)
    await waitFor(() => expect(info).toHaveBeenCalled())
    await act(async () => {
      await Promise.resolve()
    })

    expect(screen.getByText('Livestream privacy is on.')).toBeInTheDocument()
    expect(container.querySelector('video')).toBeNull()
    expect(cameraSocketMock.sockets).toHaveLength(0)
  })

  it('starts the negotiation afresh when livestream privacy turns off', async () => {
    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(INFO as never)
    const view = renderControl(<CameraDeviceControl device={privateCamera(false)} canControl />)
    const negotiated = () => view.container.querySelector('video[data-camera-webrtc]')
    await waitFor(() => expect(negotiated()).not.toBeNull())
    act(() => lastCameraSocket().receive(JSON.stringify({ type: 'end' })))
    await waitFor(() => expect(negotiated()).toBeNull())

    view.push(<CameraDeviceControl device={privateCamera(true)} canControl />)
    await waitFor(() => expect(screen.getByText('Livestream privacy is on.')).toBeInTheDocument())
    view.push(<CameraDeviceControl device={privateCamera(false)} canControl />)

    await waitFor(() => expect(negotiated()).not.toBeNull())
  })

  it('asks for exactly one frame and never polls', async () => {

    vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(INFO as never)

    const view = renderControl(<CameraDeviceControl device={g350()} canControl compact />)
    const { container } = view
    await waitFor(() => expect(container.querySelector('img, video')).not.toBeNull())
    const first = container.querySelector('img')?.getAttribute('src')

    view.push(<CameraDeviceControl device={g350()} canControl compact />)
    expect(container.querySelector('img')?.getAttribute('src')).toBe(first)

    vi.useFakeTimers()
    try {
      await act(async () => {
        fireEvent.load(container.querySelector('img') as HTMLImageElement)
        await vi.advanceTimersByTimeAsync(10_000)
      })
      expect(container.querySelector('img')?.getAttribute('src')).toBe(first)
    } finally {
      vi.useRealTimers()
    }
  })

  it('does not re-ask stream-info on a timer, which is a poll no `src` can show', async () => {
    const info = vi.spyOn(apiClient.devices, 'getCameraStreamInfo').mockResolvedValue(INFO as never)

    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      const { container } = renderControl(<CameraDeviceControl device={g350()} canControl compact />)
      await waitFor(() => expect(container.querySelector('img, video')).not.toBeNull())

      await act(async () => {
        await vi.advanceTimersByTimeAsync(2 * 60_000)
      })

      expect(info).toHaveBeenCalledTimes(1)
    } finally {
      vi.useRealTimers()
    }
  })
})

describe('CameraDeviceControl live audio', () => {
  const WITH_AUDIO = JSON.stringify({ mimeTypes: ['video/mp4; codecs="avc1.4d0032,mp4a.40.2"'] })
  const SILENT = JSON.stringify({ mimeTypes: ['video/mp4; codecs="avc1.42000a"'] })

  let view: ReturnType<typeof renderControl> | null = null

  const play = async (handshake: string) => {
    stubMedia()
    view = renderControl(<CameraDeviceControl device={makeCamera()} canControl />)
    await waitFor(() => expect(lastCameraSocket()).toBeTruthy())
    await act(async () => {
      lastCameraSocket().receive(handshake)
      await Promise.resolve()
    })
  }

  it('offers sound only for a stream that carries some', async () => {
    await play(SILENT)

    expect(screen.queryByRole('button', { name: /sound/i })).not.toBeInTheDocument()
  })

  it('unmutes the picture when the viewer asks, and mutes it again', async () => {
    await play(WITH_AUDIO)

    const video = document.querySelector('video')
    expect(video).not.toBeNull()
    expect(video!.muted).toBe(true)

    const turnOn = await screen.findByRole('button', { name: 'Turn sound on' })
    await act(async () => {
      fireEvent.click(turnOn)
    })
    expect(video!.muted).toBe(false)

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Turn sound off' }))
    })
    expect(video!.muted).toBe(true)
  })

  it('goes back to silent when the picture behind it is replaced', async () => {
    await play(WITH_AUDIO)
    await act(async () => {
      fireEvent.click(await screen.findByRole('button', { name: 'Turn sound on' }))
    })
    expect(screen.getByRole('button', { name: 'Turn sound off' })).toBeInTheDocument()

    const before = cameraSocketMock.sockets.length
    stubMedia('stream', 1)
    view!.push(<CameraDeviceControl device={makeCamera()} canControl />)
    await waitFor(() => expect(cameraSocketMock.sockets.length).toBeGreaterThan(before))
    await act(async () => {
      lastCameraSocket().receive(WITH_AUDIO)
      await Promise.resolve()
    })

    expect(await screen.findByRole('button', { name: 'Turn sound on' })).toBeInTheDocument()
  })

  it('goes back to silent when a verdict replaces the picture and clears', async () => {
    await play(WITH_AUDIO)
    await act(async () => {
      fireEvent.click(await screen.findByRole('button', { name: 'Turn sound on' }))
    })
    expect(screen.getByRole('button', { name: 'Turn sound off' })).toBeInTheDocument()

    stubMedia('unavailable')
    view!.push(<CameraDeviceControl device={makeCamera()} canControl />)
    await waitFor(() => expect(document.querySelector('video')).toBeNull())

    const before = cameraSocketMock.sockets.length
    stubMedia('stream', 0)
    view!.push(<CameraDeviceControl device={makeCamera()} canControl />)
    await waitFor(() => expect(cameraSocketMock.sockets.length).toBeGreaterThan(before))
    await act(async () => {
      lastCameraSocket().receive(WITH_AUDIO)
      await Promise.resolve()
    })

    expect(await screen.findByRole('button', { name: 'Turn sound on' })).toBeInTheDocument()
    expect(document.querySelector('video')!.muted).toBe(true)
  })

  it('offers no sound on a room tile', async () => {
    stubMedia()
    view = renderControl(<CameraDeviceControl device={makeCamera()} canControl compact />)

    await waitFor(() => expect(screen.getByTestId('camera-device-control-compact')).toBeInTheDocument())
    expect(cameraSocketMock.sockets).toHaveLength(0)
    expect(screen.queryByRole('button', { name: /sound/i })).not.toBeInTheDocument()
  })

  it('never writes the replacement element unmuted', async () => {
    const owner = Object.getOwnPropertyDescriptor(HTMLMediaElement.prototype, 'muted')!
    const writes = new Map<HTMLElement, boolean[]>()
    Object.defineProperty(HTMLMediaElement.prototype, 'muted', {
      configurable: true,
      get(this: HTMLMediaElement) {
        return owner.get!.call(this)
      },
      set(this: HTMLMediaElement, value: boolean) {
        const seen = writes.get(this) ?? []
        seen.push(value)
        writes.set(this, seen)
        owner.set!.call(this, value)
      },
    })

    try {
      await play(WITH_AUDIO)
      await act(async () => {
        fireEvent.click(await screen.findByRole('button', { name: 'Turn sound on' }))
      })
      const first = document.querySelector('video') as HTMLElement

      const before = cameraSocketMock.sockets.length
      stubMedia('stream', 1)
      view!.push(<CameraDeviceControl device={makeCamera()} canControl />)
      await waitFor(() => expect(cameraSocketMock.sockets.length).toBeGreaterThan(before))
      await act(async () => {
        lastCameraSocket().receive(WITH_AUDIO)
        await Promise.resolve()
      })

      const replacement = [...writes.keys()].find((element) => element !== first)
      expect(replacement).toBeDefined()
      expect(writes.get(replacement!)).not.toContain(false)
    } finally {
      Object.defineProperty(HTMLMediaElement.prototype, 'muted', owner)
    }
  })
})

describe('CameraDeviceControl in the Basic drawer', () => {
  const targets: HTMLElement[] = []
  afterEach(() => {
    targets.splice(0).forEach((target) => target.remove())
  })

  function everyTier(extra: Record<string, CanonicalCapabilityStateValue | null> = {}): TypedCameraDevice {
    return makeCamera(
      [
        number('camera.frameRate', 'Frame rate', { controllable: false, unit: 'fps' }),
        toggle('camera.ptzMoving', 'Ptz moving', false),
        enumCap('camera.twoWayTalk', 'Two way talk', ['none', 'half_duplex', 'full_duplex'], false),
        enumCap('camera.streamState', 'Stream state', ['idle', 'streaming', 'unavailable'], false),
        toggle('camera.motion', 'Motion', false),
        toggle('camera.livestreamPrivacy', 'Livestream privacy'),
        number('camera.pan', 'Pan', { unit: 'degree', min: -170, max: 170 }),
        number('camera.tilt', 'Tilt', { unit: 'degree', min: -20, max: 90 }),
        enumCap('camera.nightVision', 'Night vision', ['off', 'on', 'auto']),
        number('camera.motionSensitivity', 'Motion sensitivity', { unit: 'index', min: 0, max: 10 }),
        toggle('camera.statusLight', 'Status light'),
        enumCap('camera.statusLightBrightness', 'Status light brightness', ['auto', 'low', 'high']),
      ],
      {
        'camera.frameRate': { kind: CapabilityKind.Number, number: 15 },
        'camera.ptzMoving': { kind: CapabilityKind.Toggle, toggle: true },
        'camera.twoWayTalk': { kind: CapabilityKind.Enum, text: 'half_duplex' },
        'camera.streamState': { kind: CapabilityKind.Enum, text: 'idle' },
        'camera.motion': { kind: CapabilityKind.Toggle, toggle: true },
        'camera.livestreamPrivacy': { kind: CapabilityKind.Toggle, toggle: false },
        'camera.pan': { kind: CapabilityKind.Number, number: 10 },
        'camera.tilt': { kind: CapabilityKind.Number, number: 5 },
        'camera.nightVision': { kind: CapabilityKind.Enum, text: 'auto' },
        'camera.motionSensitivity': { kind: CapabilityKind.Number, number: 4 },
        'camera.statusLight': { kind: CapabilityKind.Toggle, toggle: false },
        'camera.statusLightBrightness': { kind: CapabilityKind.Enum, text: 'low' },
        ...extra,
      },
    )
  }

  function renderInDrawer(device: TypedCameraDevice) {
    const settingsTarget = document.createElement('div')
    document.body.appendChild(settingsTarget)
    targets.push(settingsTarget)
    const view = renderControl(
      <DrawerPresentationContext.Provider value={{ settingsTarget }}>
        <CameraDeviceControl device={device} canControl />
      </DrawerPresentationContext.Provider>,
    )
    return { ...view, settingsTarget }
  }

  it('asks the camera for nothing until Show live, then streams, and stops on Hide live', async () => {
    const spy = stubMedia()

    const { container } = renderInDrawer(everyTier())

    expect(spy).not.toHaveBeenCalled()
    expect(container.querySelector('img, video')).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: 'Show live view of C922' }))
    expect(spy).toHaveBeenCalled()
    expect(container.querySelector('video')).not.toBeNull()

    await userEvent.click(screen.getByRole('button', { name: 'Hide live view of C922' }))
    expect(container.querySelector('img, video')).toBeNull()
    expect(screen.getByRole('button', { name: 'Show live view of C922' })).toBeInTheDocument()
  })

  it('stops the stream with the drawer, because the picture lives only in the control', async () => {
    stubMedia()

    const { container, unmount } = renderInDrawer(everyTier())
    await userEvent.click(screen.getByRole('button', { name: 'Show live view of C922' }))
    expect(container.querySelector('video')).not.toBeNull()
    expect(cameraSocketMock.sockets.length).toBeGreaterThan(0)

    unmount()

    expect(document.querySelector('video')).toBeNull()
    expect(cameraSocketMock.sockets.every((socket) => socket.closed)).toBe(true)
  })

  it('says what the placeholder cannot show instead of offering a stream that is refused', () => {
    stubMedia()

    renderInDrawer(everyTier({ 'camera.livestreamPrivacy': { kind: CapabilityKind.Toggle, toggle: true } }))

    expect(screen.getByText('Livestream privacy is on.')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Show live/ })).not.toBeInTheDocument()
  })

  it('shows no diagnostic: no frame rate, talk mode, stream state, lens-motion row or badge', () => {
    stubMedia()

    renderInDrawer(everyTier())

    expect(screen.queryByText('Frame rate')).not.toBeInTheDocument()
    expect(screen.queryByText('Two way talk')).not.toBeInTheDocument()
    expect(screen.queryByTestId('camera-stream-state')).not.toBeInTheDocument()
    expect(screen.queryByText('Ptz moving')).not.toBeInTheDocument()
    expect(screen.queryByText('Moving')).not.toBeInTheDocument()
  })

  it('keeps the controls and readings a resident reaches for', () => {
    stubMedia()

    renderInDrawer(everyTier())

    expect(screen.getByRole('button', { name: 'Pan right' })).toBeInTheDocument()
    expect(screen.getByText('Livestream privacy')).toBeInTheDocument()
    expect(screen.getAllByText('Motion').length).toBeGreaterThan(0)
  })

  it('folds every setting into one collapsed Settings entry and leaves none in the groups', () => {
    stubMedia()

    const { settingsTarget } = renderInDrawer(everyTier())

    expect(within(settingsTarget).getByTestId('basic-drawer-settings')).toHaveTextContent('Settings · 4')
    const inGroups = screen.getByTestId('camera-device-control')
    for (const name of ['Night vision', 'Motion sensitivity', 'Status light', 'Status light brightness']) {
      expect(within(inGroups).queryByText(name)).not.toBeInTheDocument()
      expect(within(settingsTarget).getAllByText(name).length).toBeGreaterThan(0)
    }
  })

  it('still commits a folded setting, and keeps a dependent one gated on the setting it needs', async () => {
    stubMedia()
    const user = setupUser()

    const { settingsTarget } = renderInDrawer(everyTier())
    await user.click(within(settingsTarget).getByRole('button', { name: /Settings/ }))

    within(within(settingsTarget).getByTestId('capability-camera.statusLightBrightness'))
      .getAllByRole('button')
      .forEach((chip) => expect(chip).toHaveAttribute('aria-disabled', 'true'))
    await user.click(within(settingsTarget).getByRole('button', { name: 'On' }))
    await waitFor(() => expect(sendCommand).toHaveBeenCalled())
    expect(lastCommand()).toEqual([expect.objectContaining({ key: 'camera.nightVision', tokenValue: 'on' })])
  })

  it('leaves the pad spinner on while the lens moves, though the row that reports it is hidden', () => {
    stubMedia()

    renderInDrawer(everyTier())

    expect(screen.getByTestId('ptz-moving')).toBeInTheDocument()
  })
})

describe('CameraDeviceControl with the live picture on demand', () => {
  it('holds the picture back outside the drawer too, when a widget asks', async () => {
    const spy = stubMedia()

    const { container } = renderControl(<CameraDeviceControl device={g350()} canControl liveOnDemand />)

    expect(spy).not.toHaveBeenCalled()
    expect(container.querySelector('img, video')).toBeNull()
    await userEvent.click(screen.getByRole('button', { name: 'Show live view of C922' }))
    expect(container.querySelector('video')).not.toBeNull()
  })

  it('asks again when the control is pointed at another camera', async () => {
    stubMedia()
    const other = { ...g350(), id: 'other-camera-id' } as TypedCameraDevice

    const { container, push } = renderControl(<CameraDeviceControl device={g350()} canControl liveOnDemand />)
    await userEvent.click(screen.getByRole('button', { name: 'Show live view of C922' }))
    expect(container.querySelector('video')).not.toBeNull()

    push(<CameraDeviceControl device={other} canControl liveOnDemand />)

    expect(container.querySelector('img, video')).toBeNull()
    expect(screen.getByRole('button', { name: 'Show live view of C922' })).toBeInTheDocument()
  })

  it('keeps every row a page shows, because only the picture waits', () => {
    stubMedia()

    renderControl(<CameraDeviceControl device={g350()} canControl liveOnDemand />)

    expect(screen.getByTestId('capability-camera.motion-value')).toBeInTheDocument()
    expect(screen.getByRole('switch', { name: 'Livestream privacy' })).toBeInTheDocument()
  })

  it('stays live from the first render on the device page, where nothing asks for on demand', async () => {
    stubMedia()

    const { container } = renderControl(<CameraDeviceControl device={g350()} canControl />)

    await waitFor(() => expect(container.querySelector('video')).not.toBeNull())
    expect(screen.queryByRole('button', { name: /Show live/ })).not.toBeInTheDocument()
  })

  it('names the motion and privacy state on the placeholder', () => {
    stubMedia()
    const device = makeCamera(
      [toggle('camera.motion', 'Motion', false), toggle('camera.privacyShutter', 'Privacy shutter', false)],
      {
        'camera.motion': { kind: CapabilityKind.Toggle, toggle: true },
        'camera.privacyShutter': { kind: CapabilityKind.Toggle, toggle: true },
      },
    )

    renderControl(<CameraDeviceControl device={device} canControl liveOnDemand />)

    const gate = screen.getByTestId('camera-live-gate')
    expect(within(gate).getByText('Motion')).toBeInTheDocument()
    expect(within(gate).getByText('Privacy shutter closed')).toBeInTheDocument()
  })

  it('says the camera is offline instead of offering a stream that cannot start', () => {
    stubMedia()
    const offline = { ...g350(), availability: 'Offline' } as TypedCameraDevice

    renderControl(<CameraDeviceControl device={offline} canControl liveOnDemand />)

    expect(screen.getByText('The camera is offline.')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Show live/ })).not.toBeInTheDocument()
  })
})

describe('CameraDeviceControl readings that say nothing', () => {
  const withFrameRate = (value: number | null, controllable = false) =>
    makeCamera(
      [number('camera.frameRate', 'Frame rate', { controllable, unit: 'fps', min: 1, max: 30 })],
      { 'camera.frameRate': value === null ? null : { kind: CapabilityKind.Number, number: value } },
    )

  it('hides a frame rate of zero, which reads as a fault', () => {
    stubMedia()
    renderControl(<CameraDeviceControl device={withFrameRate(0)} canControl />)
    expect(screen.queryByText('Frame rate')).not.toBeInTheDocument()
  })

  it('hides a frame rate the camera has not reported', () => {
    stubMedia()
    renderControl(<CameraDeviceControl device={withFrameRate(null)} canControl />)
    expect(screen.queryByText('Frame rate')).not.toBeInTheDocument()
  })


  it('keeps a frame rate the operator can set, so it can be set from unknown', () => {
    stubMedia()
    renderControl(<CameraDeviceControl device={withFrameRate(null, true)} canControl />)
    expect(screen.getByText('Frame rate')).toBeInTheDocument()
  })
})

describe('CameraPtzPad position', () => {
  it('prints each bounded axis once, in its slider, not again in a line above', () => {
    stubMedia()
    renderControl(<CameraDeviceControl device={g350()} canControl />)

    expect(screen.getByTestId('ptz-pan-position')).toHaveTextContent('-12°')
    expect(screen.getByTestId('ptz-tilt-position')).toHaveTextContent('8°')
    expect(screen.queryByTestId('ptz-position')).not.toBeInTheDocument()
  })

  it('still names an axis that has no slider to carry its value', () => {
    stubMedia()
    const device = makeCamera([number('camera.pan', 'Pan', { unit: 'degree' })], {
      'camera.pan': { kind: CapabilityKind.Number, number: 30 },
    })

    renderControl(<CameraDeviceControl device={device} canControl />)

    expect(screen.getByTestId('ptz-position')).toHaveTextContent('Pan 30°')
    expect(screen.queryByTestId('ptz-pan-position')).not.toBeInTheDocument()
  })
})

describe('CameraDeviceControl light and doorbell', () => {
  const lightCaps = [toggle('camera.light', 'Light'), number('camera.lightBrightness', 'Light brightness', { unit: 'percent', min: 0, max: 100 })]
  const lightState = {
    'camera.light': { kind: CapabilityKind.Toggle, toggle: false },
    'camera.lightBrightness': { kind: CapabilityKind.Number, number: 80 },
  } as Record<string, CanonicalCapabilityStateValue>

  beforeEach(() => {
    vi.spyOn(apiClient.events, 'list').mockResolvedValue([])
    stubMedia()
  })

  it('shows the light toggle and brightness only when the camera declares them', () => {
    renderControl(<CameraDeviceControl device={makeCamera(lightCaps, lightState)} canControl />)
    expect(screen.getByRole('switch', { name: 'Light' })).toBeInTheDocument()
    expect(screen.getByRole('slider', { name: 'Light brightness' })).toBeInTheDocument()
    cleanup()

    renderControl(<CameraDeviceControl device={makeCamera([toggle('camera.recording', 'Recording')], {})} canControl />)
    expect(screen.queryByRole('region', { name: 'Light' })).toBeNull()
    expect(screen.queryByRole('slider', { name: 'Light brightness' })).toBeNull()
  })

  it('shows a light without a brightness slider when the light is not dimmable', () => {
    renderControl(<CameraDeviceControl device={makeCamera([lightCaps[0]], lightState)} canControl />)
    expect(screen.getByRole('switch', { name: 'Light' })).toBeInTheDocument()
    expect(screen.queryByRole('slider', { name: 'Light brightness' })).toBeNull()
  })

  it('sends the light and its level on their own keys', async () => {
    renderControl(<CameraDeviceControl device={makeCamera(lightCaps, lightState)} canControl />)

    fireEvent.click(screen.getByRole('switch', { name: 'Light' }))
    await waitFor(() => expect(sendCommand).toHaveBeenCalledTimes(1))
    expect(lastCommand()).toEqual([{ key: 'camera.light', kind: CapabilityKind.Toggle, boolValue: true }])

    fireEvent.keyDown(screen.getByRole('slider', { name: 'Light brightness' }), { key: 'ArrowRight' })
    await waitFor(() => expect(sendCommand).toHaveBeenCalledTimes(2))
    expect(lastCommand()).toEqual([{ key: 'camera.lightBrightness', kind: CapabilityKind.Number, numberValue: 81 }])
  })

  it('shows the last doorbell ring from the stored events and none when there has been none', async () => {
    const ring = new Date(Date.now() - 2 * 60_000).toISOString()
    vi.spyOn(apiClient.events, 'list').mockResolvedValue([
      { id: 'e1', deviceId: DEVICE_ID, eventType: 'camera.doorbellPressed', occurredAtUtc: ring },
      { id: 'e2', deviceId: DEVICE_ID, eventType: 'camera.motionDetected', occurredAtUtc: new Date().toISOString() },
    ] as never)
    renderControl(<CameraDeviceControl device={makeCamera(lightCaps, lightState)} canControl />)

    expect(await screen.findByTestId('camera-doorbell-last-ring')).toHaveTextContent('2 min ago')
  })

  it('shows no doorbell card without a ring', async () => {
    renderControl(<CameraDeviceControl device={makeCamera(lightCaps, lightState)} canControl />)

    await waitFor(() => expect(apiClient.events.list).toHaveBeenCalled())
    expect(screen.queryByTestId('camera-doorbell-last-ring')).toBeNull()
  })

  it('updates the ring from a live doorbell event', async () => {
    renderControl(<CameraDeviceControl device={makeCamera(lightCaps, lightState)} canControl />)
    await waitFor(() => expect(apiClient.events.list).toHaveBeenCalled())

    act(() => {
      window.dispatchEvent(
        new CustomEvent(`reeve:deviceEvent:${DEVICE_ID}`, {
          detail: { deviceId: DEVICE_ID, eventType: 'camera.doorbellPressed', occurredAtUtc: new Date().toISOString(), payload: {} },
        }),
      )
    })

    expect(await screen.findByTestId('camera-doorbell-last-ring')).toBeInTheDocument()
  })
})
