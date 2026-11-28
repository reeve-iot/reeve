import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, it, expect, vi, beforeEach } from 'vitest'
import { LightDeviceControl } from './LightDeviceControl'
import type { TypedLightDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'
import { DrawerPresentationContext } from './drawerPresentation'

const baseDevice: TypedLightDevice = {
  id: 'test-light',
  deviceType: 'Light',
  sourceId: 'src-1',
  friendlyName: 'Desk Lamp',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-06-01T18:00:00Z',
  lastSeenAtUtc: '2026-06-01T18:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-light',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  availabilityDescriptor: null,
  canonicalState: null,
  unmappedProperties: [],
}

const isOnCap: CapabilityAvailability = {
  key: 'light.isOn',
  kind: CapabilityKind.Toggle,
  controllable: true,
  label: 'On',
}
const brightnessCap: CapabilityAvailability = {
  key: 'light.brightness',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Brightness',
  unit: 'percent',
  min: 0,
  max: 100,
  step: 1,
}
const colorTempCap: CapabilityAvailability = {
  key: 'light.colorTemperature',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Color Temperature',
  unit: 'kelvin',
  min: 2200,
  max: 6500,
  step: 100,
}
const effectCap: CapabilityAvailability = {
  key: 'light.effect',
  kind: CapabilityKind.OpenEnum,
  controllable: true,
  label: 'Effect',
  allowedTokens: ['rainbow', 'pulse'],
}

function canonicalDevice(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedLightDevice {
  return {
    ...baseDevice,
    availabilityDescriptor: { deviceType: 'Light', capabilities },
    canonicalState,
  }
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
  device: TypedLightDevice,
  props: { canControl?: boolean; compact?: boolean } = {},
) {
  return render(
    <LightDeviceControl device={device} canControl={props.canControl ?? true} compact={props.compact} />,
    { wrapper: createWrapper() },
  )
}

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

describe('LightDeviceControl (canonical descriptor rendering)', () => {
  it('compact row says Off, not the stored brightness, for a lamp that is off', () => {
    const off = canonicalDevice([isOnCap, brightnessCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'light.brightness': { kind: CapabilityKind.Number, number: 60 },
    })
    const { unmount } = renderControl(off, { compact: true })
    const offRow = screen.getByTestId('light-control-compact')
    expect(offRow).toHaveTextContent('Off')
    expect(offRow).not.toHaveTextContent('60')
    unmount()

    const on = canonicalDevice([isOnCap, brightnessCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.brightness': { kind: CapabilityKind.Number, number: 60 },
    })
    renderControl(on, { compact: true })
    expect(screen.getByTestId('light-control-compact')).toHaveTextContent('60')
  })

  it('null presence: brightness slider IS in the DOM when descriptor lists it but value is null (off)', () => {
    const device = canonicalDevice([isOnCap, brightnessCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'light.brightness': null,
    })
    renderControl(device)
    expect(screen.getByTestId('brightness-slider')).toBeInTheDocument()
  })

  it('absence: colour-temp slider is NOT in the DOM when the descriptor omits light.colorTemperature', () => {
    const device = canonicalDevice([isOnCap, brightnessCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.brightness': { kind: CapabilityKind.Number, number: 50 },
    })
    renderControl(device)
    expect(screen.queryByTestId('color-temp-slider')).toBeNull()
  })

  it('kelvin not mired: colour-temp slider min/max equal the descriptor kelvin range and the label shows K', () => {
    const device = canonicalDevice([isOnCap, colorTempCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.colorTemperature': { kind: CapabilityKind.Number, number: 4000 },
    })
    renderControl(device)

    const sliderRoot = screen.getByTestId('color-temp-slider')
    const input = within(sliderRoot).getByRole('slider') as HTMLInputElement
    expect(input).toHaveAttribute('min', '2200')
    expect(input).toHaveAttribute('max', '6500')
    expect(input).toHaveValue('4000')

    const label = screen.getByTestId('color-temp-value')
    expect(label).toHaveTextContent('K')
    expect(label).not.toHaveTextContent(/mired/i)
    expect(screen.queryByText(/mired/i)).toBeNull()
  })

  it('controllability: brightness slider is disabled when its descriptor entry is controllable:false (even with canControl true)', () => {
    const device = canonicalDevice([isOnCap, { ...brightnessCap, controllable: false }], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.brightness': { kind: CapabilityKind.Number, number: 70 },
    })
    renderControl(device, { canControl: true })

    const sliderRoot = screen.getByTestId('brightness-slider')
    const input = within(sliderRoot).getByRole('slider')
    expect(input).toBeDisabled()
  })

  it('interaction: dragging the brightness slider commits a CANONICAL light.brightness percent Number', async () => {
    const user = setupUser()
    const device = canonicalDevice([isOnCap, brightnessCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.brightness': { kind: CapabilityKind.Number, number: 50 },
    })
    renderControl(device)

    const sliderRoot = screen.getByTestId('brightness-slider')
    const input = within(sliderRoot).getByRole('slider')
    input.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
        deviceType: CanonicalDeviceType.Light,
        values: [{ key: 'light.brightness', kind: CapabilityKind.Number, numberValue: 51 }],
      })
    })
  })

  it('interaction: the colour-temp slider commits raw KELVIN as a canonical light.colorTemperature Number (kelvinToMired gone)', async () => {
    const user = setupUser()
    const device = canonicalDevice([isOnCap, colorTempCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.colorTemperature': { kind: CapabilityKind.Number, number: 4000 },
    })
    renderControl(device)

    const sliderRoot = screen.getByTestId('color-temp-slider')
    const input = within(sliderRoot).getByRole('slider')
    input.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
        deviceType: CanonicalDeviceType.Light,
        values: [{ key: 'light.colorTemperature', kind: CapabilityKind.Number, numberValue: 4100 }],
      })
    })
  })

  it('toggle: on/off switch reflects the canonical toggle and commits a canonical light.isOn Toggle', async () => {
    const user = setupUser()
    const device = canonicalDevice([isOnCap], { 'light.isOn': { kind: CapabilityKind.Toggle, toggle: false } })
    renderControl(device)

    const toggle = screen.getByTestId('device-toggle-input')
    expect(toggle).not.toBeChecked()
    await user.click(toggle)

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
        deviceType: CanonicalDeviceType.Light,
        values: [{ key: 'light.isOn', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  const colorCap: CapabilityAvailability = { key: 'light.color', kind: CapabilityKind.Color, controllable: true, label: 'Color' }

  it('colour: read-only swatch (NOT the picker) renders when light.color is present but controllable:false', () => {
    const device = canonicalDevice(
      [isOnCap, { ...colorCap, controllable: false }],
      {
        'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'light.color': { kind: CapabilityKind.Color, color: { red: 255, green: 0, blue: 0, model: 0 } },
      },
    )
    renderControl(device)
    expect(screen.getByTestId('color-swatch')).toBeInTheDocument()
    expect(screen.queryByTestId('color-picker')).toBeNull()
    expect(screen.queryByTestId('color-picker-input')).toBeNull()
  })

  it('colour: the interactive picker (NOT the swatch) renders when light.color is present AND controllable', () => {
    const device = canonicalDevice([isOnCap, colorCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.color': { kind: CapabilityKind.Color, color: { red: 255, green: 0, blue: 0, model: 0 } },
    })
    renderControl(device)
    expect(screen.getByTestId('color-picker')).toBeInTheDocument()
    const input = screen.getByTestId('color-picker-input') as HTMLInputElement
    expect(input).toHaveAttribute('type', 'color')
    expect(input).toHaveValue('#ff0000')
    expect(screen.getByLabelText('Color')).toBe(input)
    expect(screen.queryByTestId('color-swatch')).toBeNull()
  })

  it('colour: absent from the descriptor → neither picker nor swatch renders', () => {
    const device = canonicalDevice([isOnCap], { 'light.isOn': { kind: CapabilityKind.Toggle, toggle: true } })
    renderControl(device)
    expect(screen.queryByTestId('color-picker')).toBeNull()
    expect(screen.queryByTestId('color-swatch')).toBeNull()
  })

  it('colour: picker renders (seeded white) when light.color is in the descriptor but the value is null (present-but-unset)', () => {
    const device = canonicalDevice([isOnCap, colorCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.color': null,
    })
    renderControl(device)
    const input = screen.getByTestId('color-picker-input') as HTMLInputElement
    expect(input).toHaveValue('#ffffff')
  })

  it('interaction: choosing a colour commits a canonical light.color Color command with sRGB components', async () => {
    const device = canonicalDevice([isOnCap, colorCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.color': { kind: CapabilityKind.Color, color: { red: 255, green: 0, blue: 0, model: 0 } },
    })
    renderControl(device)

    const input = screen.getByTestId('color-picker-input') as HTMLInputElement
    const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!
    setter.call(input, '#ff8000')
    input.dispatchEvent(new Event('input', { bubbles: true }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
        deviceType: CanonicalDeviceType.Light,
        values: [
          {
            key: 'light.color',
            kind: CapabilityKind.Color,
            colorValue: { red: 255, green: 128, blue: 0, model: 0 },
          },
        ],
      })
    })
  })

  it('interaction: dragging the picker does NOT send a command per pixel — it commits once after the drag settles', async () => {
    const device = canonicalDevice([isOnCap, colorCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.color': { kind: CapabilityKind.Color, color: { red: 255, green: 0, blue: 0, model: 0 } },
    })
    renderControl(device)

    const input = screen.getByTestId('color-picker-input') as HTMLInputElement
    const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!
    for (const hex of ['#ff1000', '#ff2000', '#ff4000', '#ff6000', '#ff8000']) {
      setter.call(input, hex)
      input.dispatchEvent(new Event('input', { bubbles: true }))
    }

    expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).not.toHaveBeenCalled()

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledTimes(1)
    })
    expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
      deviceType: CanonicalDeviceType.Light,
      values: [
        { key: 'light.color', kind: CapabilityKind.Color, colorValue: { red: 255, green: 128, blue: 0, model: 0 } },
      ],
    })
  })

  it('controllability: when canControl is false the colour is a read-only swatch and never sends a command', () => {
    const device = canonicalDevice([isOnCap, colorCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.color': { kind: CapabilityKind.Color, color: { red: 0, green: 128, blue: 255, model: 0 } },
    })
    renderControl(device, { canControl: false })
    expect(screen.getByTestId('color-swatch')).toBeInTheDocument()
    expect(screen.queryByTestId('color-picker-input')).toBeNull()
    expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).not.toHaveBeenCalled()
  })

  it('effect: presence/options come from the descriptor light.effect entry and the current value from canonicalState', () => {
    const device = canonicalDevice([isOnCap, effectCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.effect': { kind: CapabilityKind.OpenEnum, text: 'pulse' },
    })
    renderControl(device)
    expect(screen.getByText('Effect')).toBeInTheDocument()
    expect(screen.getByRole('combobox')).toHaveTextContent('Pulse')
  })

  it('effect: absent from the descriptor → the effect select is NOT in the DOM', () => {
    const device = canonicalDevice([isOnCap], { 'light.isOn': { kind: CapabilityKind.Toggle, toggle: true } })
    renderControl(device)
    expect(screen.queryByText('Effect')).toBeNull()
  })

  it('effect: choosing an option commits a canonical light.effect OpenEnum command', async () => {
    const user = setupUser()
    const device = canonicalDevice([isOnCap, effectCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.effect': null,
    })
    renderControl(device)

    await user.click(screen.getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: 'Rainbow' }))
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
        deviceType: CanonicalDeviceType.Light,
        values: [{ key: 'light.effect', kind: CapabilityKind.OpenEnum, textValue: 'rainbow' }],
      })
    })
  })

  it('effect: offers no clear option when the device does not advertise one', async () => {
    const user = setupUser()
    renderControl(canonicalDevice([isOnCap, effectCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.effect': { kind: CapabilityKind.OpenEnum, text: 'rainbow' },
    }))

    await user.click(screen.getByRole('combobox'))

    expect(screen.queryByRole('option', { name: 'None' })).toBeNull()
    expect(screen.getAllByRole('option').map((o) => o.textContent)).toEqual(['Rainbow', 'Pulse'])
  })

  it('effect: offers None when the device advertises the none token, and commits it', async () => {
    const user = setupUser()
    const clearable: CapabilityAvailability = { ...effectCap, allowedTokens: ['none', 'rainbow', 'pulse'] }
    renderControl(canonicalDevice([isOnCap, clearable], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.effect': { kind: CapabilityKind.OpenEnum, text: 'rainbow' },
    }))

    await user.click(screen.getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: 'None' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
        deviceType: CanonicalDeviceType.Light,
        values: [{ key: 'light.effect', kind: CapabilityKind.OpenEnum, textValue: 'none' }],
      })
    })
  })

  const musicModeCap: CapabilityAvailability = {
    key: 'light.musicMode',
    kind: CapabilityKind.Toggle,
    controllable: true,
    label: 'Music mode',
  }
  const musicEffectCap: CapabilityAvailability = {
    key: 'light.musicEffect',
    kind: CapabilityKind.OpenEnum,
    controllable: true,
    label: 'Music effect',
    allowedTokens: ['pulse', 'sparkle'],
  }

  it('music mode: absent from the descriptor → neither the switch nor the select is in the DOM', () => {
    renderControl(canonicalDevice([isOnCap], { 'light.isOn': { kind: CapabilityKind.Toggle, toggle: true } }))
    expect(screen.queryByTestId('music-mode-switch')).toBeNull()
    expect(screen.queryByTestId('music-effect-select')).toBeNull()
  })

  it('music mode: turning the switch on commits a canonical light.musicMode Toggle', async () => {
    const user = setupUser()
    renderControl(canonicalDevice([isOnCap, musicModeCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.musicMode': { kind: CapabilityKind.Toggle, toggle: false },
    }))

    await user.click(within(screen.getByTestId('music-mode-switch')).getByRole('switch'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
        deviceType: CanonicalDeviceType.Light,
        values: [{ key: 'light.musicMode', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('music effect: options come from the descriptor and choosing one commits an OpenEnum', async () => {
    const user = setupUser()
    renderControl(canonicalDevice([isOnCap, musicModeCap, musicEffectCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.musicMode': { kind: CapabilityKind.Toggle, toggle: true },
      'light.musicEffect': { kind: CapabilityKind.OpenEnum, text: 'pulse' },
    }))

    await user.click(within(screen.getByTestId('music-effect-select')).getByRole('combobox'))
    expect(screen.getAllByRole('option').map((o) => o.textContent)).toEqual(['Pulse', 'Sparkle'])
    await user.click(screen.getByRole('option', { name: 'Sparkle' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
        deviceType: CanonicalDeviceType.Light,
        values: [{ key: 'light.musicEffect', kind: CapabilityKind.OpenEnum, textValue: 'sparkle' }],
      })
    })
  })

  it('effect: a device reporting no effect reads "Not set" and offers only its own options', async () => {
    const user = setupUser()
    const warn = vi.spyOn(console, 'error').mockImplementation(() => {})
    renderControl(canonicalDevice([isOnCap, effectCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.effect': null,
    }))

    expect(screen.getByRole('combobox')).toHaveTextContent('Not set')
    expect(screen.getByRole('combobox')).not.toHaveTextContent(/Rainbow|Pulse|None/)
    await user.click(screen.getByRole('combobox'))
    expect(screen.getAllByRole('option').map((o) => o.textContent)).toEqual(['Rainbow', 'Pulse'])
    expect(warn).not.toHaveBeenCalled()
    warn.mockRestore()
  })
})

const transitionCap: CapabilityAvailability = {
  key: 'light.transition',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Transition',
  unit: 'second',
  min: 0,
  max: 300,
  step: 0.5,
}
const colorModeCap: CapabilityAvailability = {
  key: 'light.colorMode',
  kind: CapabilityKind.OpenEnum,
  controllable: false,
  label: 'Color Mode',
  allowedTokens: ['color_temp', 'rgb', 'rgbww'],
}

describe('LightDeviceControl Phase-E (transition + colorMode)', () => {
  it('transition: slider is NOT in the DOM when the descriptor omits light.transition (absence = no render)', () => {
    const device = canonicalDevice([isOnCap], { 'light.isOn': { kind: CapabilityKind.Toggle, toggle: true } })
    renderControl(device)
    expect(screen.queryByTestId('transition-slider')).toBeNull()
  })

  it('transition: slider IS in the DOM when descriptor lists light.transition', () => {
    const device = canonicalDevice([isOnCap, transitionCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.transition': null,
    })
    renderControl(device)
    expect(screen.getByTestId('transition-slider')).toBeInTheDocument()
  })

  it('transition: slider uses the descriptor min/max/step range and shows "s" unit symbol', () => {
    const device = canonicalDevice([isOnCap, transitionCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.transition': { kind: CapabilityKind.Number, number: 1.5 },
    })
    renderControl(device)

    const sliderRoot = screen.getByTestId('transition-slider')
    const input = within(sliderRoot).getByRole('slider') as HTMLInputElement
    expect(input).toHaveAttribute('min', '0')
    expect(input).toHaveAttribute('max', '300')
    expect(input).toHaveAttribute('step', '0.5')
    expect(input).toHaveValue('1.5')

    const label = screen.getByTestId('transition-value')
    expect(label).toHaveTextContent('s')
  })

  it('transition: null presence — slider is shown when transition is in descriptor but value is null', () => {
    const device = canonicalDevice([isOnCap, transitionCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'light.transition': null,
    })
    renderControl(device)
    expect(screen.getByTestId('transition-slider')).toBeInTheDocument()
  })

  it('transition: committing the slider sends a canonical light.transition Number in seconds', async () => {
    const user = setupUser()
    const device = canonicalDevice([isOnCap, transitionCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.transition': { kind: CapabilityKind.Number, number: 1.0 },
    })
    renderControl(device)

    const sliderRoot = screen.getByTestId('transition-slider')
    const input = within(sliderRoot).getByRole('slider')
    input.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
        deviceType: CanonicalDeviceType.Light,
        values: [{ key: 'light.transition', kind: CapabilityKind.Number, numberValue: 1.5 }],
      })
    })
  })

  it('transition: slider is disabled when its descriptor entry is controllable:false', () => {
    const device = canonicalDevice([isOnCap, { ...transitionCap, controllable: false }], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.transition': { kind: CapabilityKind.Number, number: 2.0 },
    })
    renderControl(device, { canControl: true })

    const sliderRoot = screen.getByTestId('transition-slider')
    const input = within(sliderRoot).getByRole('slider')
    expect(input).toBeDisabled()
  })

  it('colorMode: badge is NOT in the DOM when the descriptor omits light.colorMode', () => {
    const device = canonicalDevice([isOnCap], { 'light.isOn': { kind: CapabilityKind.Toggle, toggle: true } })
    renderControl(device)
    expect(screen.queryByTestId('color-mode-badge')).toBeNull()
  })

  it('colorMode: badge renders the active mode string humanized (color_temp → "Color temperature")', () => {
    const device = canonicalDevice([isOnCap, colorModeCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.colorMode': { kind: CapabilityKind.OpenEnum, text: 'color_temp' },
    })
    renderControl(device)

    expect(screen.getByTestId('color-mode-badge')).toBeInTheDocument()
    expect(screen.getByTestId('color-mode-chip')).toHaveTextContent('White')
    expect(screen.getByTestId('color-mode-chip')).not.toHaveTextContent('color_temp')
  })

  it('colorMode: badge is absent when descriptor lists light.colorMode but the value is null (no active mode yet)', () => {
    const device = canonicalDevice([isOnCap, colorModeCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.colorMode': null,
    })
    renderControl(device)
    expect(screen.queryByTestId('color-mode-badge')).toBeNull()
  })

  it('colorMode: every colour-bearing mode reads as "Colour", whatever encoding the device names', () => {
    for (const token of ['rgbww', 'hs', 'xy', 'rgb']) {
      const device = canonicalDevice([isOnCap, colorModeCap], {
        'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'light.colorMode': { kind: CapabilityKind.OpenEnum, text: token },
      })
      const { unmount } = renderControl(device)
      expect(screen.getByTestId('color-mode-chip')).toHaveTextContent('Colour')
      expect(screen.getByTestId('color-mode-chip')).not.toHaveTextContent(token)
      unmount()
    }
  })
})

const effectWithRawTokensCap: CapabilityAvailability = {
  key: 'light.effect',
  kind: CapabilityKind.OpenEnum,
  controllable: true,
  label: 'Effect',
  allowedTokens: ['none', 'blink', 'breathe', 'colorloop'],
}

describe('LightDeviceControl visual fixes', () => {
  it('no emoji characters in the rendered output', () => {
    const device = canonicalDevice([isOnCap, brightnessCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.brightness': { kind: CapabilityKind.Number, number: 75 },
    })
    const { container } = renderControl(device)
    expect(container.textContent).not.toMatch(/\p{Emoji_Presentation}/u)
  })

  it('brightness slider is DISABLED (not interactive) when the light is OFF', () => {
    const device = canonicalDevice([isOnCap, brightnessCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'light.brightness': null,
    })
    renderControl(device)
    const sliderRoot = screen.getByTestId('brightness-slider')
    const input = within(sliderRoot).getByRole('slider')
    expect(input).toBeDisabled()
  })

  it('brightness slider is ENABLED when the light is ON', () => {
    const device = canonicalDevice([isOnCap, brightnessCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.brightness': { kind: CapabilityKind.Number, number: 50 },
    })
    renderControl(device)
    const sliderRoot = screen.getByTestId('brightness-slider')
    const input = within(sliderRoot).getByRole('slider')
    expect(input).not.toBeDisabled()
  })

  it('colour-temperature slider follows the brightness rule: disabled while the light is OFF, enabled while ON', () => {
    const off = canonicalDevice([isOnCap, brightnessCap, colorTempCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'light.brightness': { kind: CapabilityKind.Number, number: 50 },
      'light.colorTemperature': { kind: CapabilityKind.Number, number: 4000 },
    })
    const { unmount } = renderControl(off)
    expect(within(screen.getByTestId('brightness-slider')).getByRole('slider')).toBeDisabled()
    expect(within(screen.getByTestId('color-temp-slider')).getByRole('slider')).toBeDisabled()
    unmount()

    const on = canonicalDevice([isOnCap, brightnessCap, colorTempCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.brightness': { kind: CapabilityKind.Number, number: 50 },
      'light.colorTemperature': { kind: CapabilityKind.Number, number: 4000 },
    })
    renderControl(on)
    expect(within(screen.getByTestId('brightness-slider')).getByRole('slider')).toBeEnabled()
    expect(within(screen.getByTestId('color-temp-slider')).getByRole('slider')).toBeEnabled()
  })

  it('effect dropdown shows humanized label, not raw "colorloop"', async () => {
    const device = canonicalDevice([isOnCap, effectWithRawTokensCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.effect': { kind: CapabilityKind.OpenEnum, text: 'colorloop' },
    })
    const user = setupUser()
    renderControl(device)
    await user.click(screen.getByRole('combobox'))
    expect(screen.getByRole('option', { name: 'Colorloop' })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: 'colorloop' })).toBeNull()
    expect(screen.getByRole('option', { name: 'Blink' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Breathe' })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: 'blink' })).toBeNull()
  })

  it('color-mode chip shows humanized label, not raw "color_temp"', () => {
    const device = canonicalDevice([isOnCap, colorModeCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.colorMode': { kind: CapabilityKind.OpenEnum, text: 'color_temp' },
    })
    renderControl(device)
    const chip = screen.getByTestId('color-mode-chip')
    expect(chip).not.toHaveTextContent('color_temp')
    expect(chip).toHaveTextContent('White')
  })

  it('renders device friendly name (not hardcoded "Light") in the hero label', () => {
    const device = canonicalDevice([isOnCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
    })
    renderControl(device)
    expect(screen.getByText('Desk Lamp')).toBeInTheDocument()
  })
})

const hsXyColorModeCap: CapabilityAvailability = {
  key: 'light.colorMode',
  kind: CapabilityKind.OpenEnum,
  controllable: false,
  label: 'Color Mode',
  allowedTokens: ['hs', 'xy', 'color_temp'],
}
const colorCapability: CapabilityAvailability = {
  key: 'light.color',
  kind: CapabilityKind.Color,
  controllable: true,
  label: 'Color',
}

describe('LightDeviceControl colour controls', () => {
  function colourDevice(
    capabilities: CapabilityAvailability[],
    color: CanonicalCapabilityStateValue | null = {
      kind: CapabilityKind.Color,
      color: { red: 255, green: 0, blue: 0, model: 0 },
    },
    colorModeToken: string | null = 'xy',
  ) {
    return canonicalDevice(capabilities, {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.color': color,
      'light.colorMode': colorModeToken === null
        ? null
        : { kind: CapabilityKind.OpenEnum, text: colorModeToken },
    })
  }

  it('offers NO colour-space selector, even when the device advertises hs and xy', () => {
    renderControl(colourDevice([isOnCap, colorCapability, hsXyColorModeCap]))
    expect(screen.queryByTestId('color-space-selector')).toBeNull()
  })

  it('never renders raw xy inputs — a chromaticity pair is a wire encoding, not a colour control', () => {
    renderControl(colourDevice([isOnCap, colorCapability, hsXyColorModeCap]))
    expect(screen.queryByTestId('color-xy-x-input')).toBeNull()
    expect(screen.queryByTestId('color-xy-y-input')).toBeNull()
  })

  it('shows the picker AND the hue/saturation sliders together when the device advertises hs', () => {
    renderControl(colourDevice([isOnCap, colorCapability, hsXyColorModeCap]))
    expect(screen.getByTestId('color-picker-input')).toBeInTheDocument()
    expect(screen.getByTestId('color-hue-slider')).toBeInTheDocument()
    expect(screen.getByTestId('color-saturation-slider')).toBeInTheDocument()
  })

  it('shows the picker alone when the device does not advertise hs — nothing to add', () => {
    const xyOnly: CapabilityAvailability = { ...hsXyColorModeCap, allowedTokens: ['xy', 'color_temp'] }
    renderControl(colourDevice([isOnCap, colorCapability, xyOnly]))
    expect(screen.getByTestId('color-picker-input')).toBeInTheDocument()
    expect(screen.queryByTestId('color-hue-slider')).toBeNull()
  })

  it('shows the picker alone when the descriptor carries no light.colorMode at all', () => {
    renderControl(canonicalDevice([isOnCap, colorCapability], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.color': { kind: CapabilityKind.Color, color: { red: 255, green: 0, blue: 0, model: 0 } },
    }))
    expect(screen.getByTestId('color-picker-input')).toBeInTheDocument()
    expect(screen.queryByTestId('color-hue-slider')).toBeNull()
  })

  it('renders neither picker nor sliders when the colour capability is read-only', () => {
    renderControl(colourDevice([isOnCap, { ...colorCapability, controllable: false }, hsXyColorModeCap]))
    expect(screen.getByTestId('color-swatch')).toBeInTheDocument()
    expect(screen.queryByTestId('color-picker-input')).toBeNull()
    expect(screen.queryByTestId('color-hue-slider')).toBeNull()
  })

  it('the hue slider commits model HueSaturation with hue, saturation AND the mirrored sRGB channels', async () => {
    const user = setupUser()
    renderControl(colourDevice(
      [isOnCap, colorCapability, hsXyColorModeCap],
      { kind: CapabilityKind.Color, color: { red: 128, green: 255, blue: 255, model: 1, hue: 180, saturation: 50 } },
      'hs',
    ))

    const hue = within(screen.getByTestId('color-hue-slider')).getByRole('slider')
    hue.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
        deviceType: CanonicalDeviceType.Light,
        values: [{
          key: 'light.color',
          kind: CapabilityKind.Color,
          colorValue: { red: 128, green: 253, blue: 255, model: 1, hue: 181, saturation: 50 },
        }],
      })
    })
  })

  it('seeds the hue/saturation sliders from the components the device reported', () => {
    renderControl(colourDevice(
      [isOnCap, colorCapability, hsXyColorModeCap],
      { kind: CapabilityKind.Color, color: { red: 128, green: 255, blue: 255, model: 1, hue: 180, saturation: 50 } },
      'hs',
    ))

    expect(within(screen.getByTestId('color-hue-slider')).getByRole('slider')).toHaveValue('180')
    expect(within(screen.getByTestId('color-saturation-slider')).getByRole('slider')).toHaveValue('50')
  })

  it('the picker still commits plain sRGB — model Rgb, and no x/y to override the channels', async () => {
    renderControl(colourDevice([isOnCap, colorCapability, hsXyColorModeCap]))

    const input = screen.getByTestId('color-picker-input') as HTMLInputElement
    const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!
    setter.call(input, '#ff8000')
    input.dispatchEvent(new Event('input', { bubbles: true }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
        deviceType: CanonicalDeviceType.Light,
        values: [{
          key: 'light.color',
          kind: CapabilityKind.Color,
          colorValue: { red: 255, green: 128, blue: 0, model: 0 },
        }],
      })
    })
  })

  it('reads as White while the lamp is on colour-temperature, never naming the raw token', () => {
    renderControl(colourDevice([isOnCap, colorCapability, hsXyColorModeCap], null, 'color_temp'))
    const chip = screen.getByTestId('color-mode-chip')
    expect(chip).toHaveTextContent('White')
    expect(chip).not.toHaveTextContent('color_temp')
  })

  it('reads as Colour for every colour encoding, so choosing a colour never contradicts the badge', () => {
    renderControl(colourDevice([isOnCap, colorCapability, hsXyColorModeCap], undefined, 'xy'))
    const chip = screen.getByTestId('color-mode-chip')
    expect(chip).toHaveTextContent('Colour')
    expect(chip).not.toHaveTextContent('Xy')
  })

  it('de-emphasises the colour section while the lamp is white, because the device reports NO colour then', () => {
    renderControl(colourDevice([isOnCap, colorCapability, hsXyColorModeCap], null, 'color_temp'))
    expect(screen.getByTestId('color-picker')).toHaveAttribute('data-inactive', 'true')
    expect(screen.getByTestId('color-picker-input')).toBeEnabled()
  })

  it('de-emphasises the colour-temperature section while the lamp is showing a colour', () => {
    renderControl(canonicalDevice([isOnCap, colorTempCap, colorCapability, hsXyColorModeCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.colorTemperature': { kind: CapabilityKind.Number, number: 4000 },
      'light.color': { kind: CapabilityKind.Color, color: { red: 255, green: 0, blue: 0, model: 2 } },
      'light.colorMode': { kind: CapabilityKind.OpenEnum, text: 'xy' },
    }))
    expect(screen.getByTestId('color-temp-section')).toHaveAttribute('data-inactive', 'true')
  })

  it('marks neither section inactive when the device reports no mode at all', () => {
    renderControl(colourDevice([isOnCap, colorCapability, hsXyColorModeCap], undefined, null))
    expect(screen.getByTestId('color-picker')).toHaveAttribute('data-inactive', 'false')
  })
})

const effectSpeedCap: CapabilityAvailability = {
  key: 'light.effectSpeed',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Effect speed',
  unit: 'percent',
  min: 0,
  max: 100,
  step: 1,
}

describe('LightDeviceControl (light.effectSpeed)', () => {
  it('renders no effect-speed slider when the device does not advertise one', () => {
    renderControl(canonicalDevice([isOnCap], { 'light.isOn': { kind: CapabilityKind.Toggle, toggle: true } }))
    expect(screen.queryByTestId('effect-speed-slider')).toBeNull()
  })

  it('interaction: moving the effect-speed slider commits a CANONICAL light.effectSpeed Number', async () => {
    const user = setupUser()
    const device = canonicalDevice([isOnCap, effectSpeedCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.effectSpeed': { kind: CapabilityKind.Number, number: 50 },
    })
    renderControl(device)

    const input = within(screen.getByTestId('effect-speed-slider')).getByRole('slider')
    input.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
        deviceType: CanonicalDeviceType.Light,
        values: [{ key: 'light.effectSpeed', kind: CapabilityKind.Number, numberValue: 51 }],
      })
    })
  })

  it('null presence: slider is shown at the domain minimum when effectSpeed is null, caption reads "—", and a commit still works', async () => {
    const user = setupUser()
    const device = canonicalDevice([isOnCap, effectSpeedCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.effectSpeed': null,
    })
    renderControl(device)

    const sliderRoot = screen.getByTestId('effect-speed-slider')
    const input = within(sliderRoot).getByRole('slider') as HTMLInputElement
    expect(input).toHaveValue('0')

    expect(screen.getByText('—')).toBeInTheDocument()

    input.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
        deviceType: CanonicalDeviceType.Light,
        values: [{ key: 'light.effectSpeed', kind: CapabilityKind.Number, numberValue: 1 }],
      })
    })
  })

  it('slider is disabled when its descriptor entry is controllable:false', () => {
    const device = canonicalDevice([isOnCap, { ...effectSpeedCap, controllable: false }], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.effectSpeed': { kind: CapabilityKind.Number, number: 40 },
    })
    renderControl(device, { canControl: true })

    const sliderRoot = screen.getByTestId('effect-speed-slider')
    const input = within(sliderRoot).getByRole('slider')
    expect(input).toBeDisabled()
  })

  it('slider is disabled while the light is OFF, even though the capability is controllable', () => {
    const device = canonicalDevice([isOnCap, effectSpeedCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'light.effectSpeed': { kind: CapabilityKind.Number, number: 40 },
    })
    renderControl(device)

    const sliderRoot = screen.getByTestId('effect-speed-slider')
    const input = within(sliderRoot).getByRole('slider')
    expect(input).toBeDisabled()
  })

  it('slider uses the descriptor min/max/step range', () => {
    const narrowRangeCap: CapabilityAvailability = { ...effectSpeedCap, min: 1, max: 10, step: 1 }
    const device = canonicalDevice([isOnCap, narrowRangeCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.effectSpeed': { kind: CapabilityKind.Number, number: 5 },
    })
    renderControl(device)

    const sliderRoot = screen.getByTestId('effect-speed-slider')
    const input = within(sliderRoot).getByRole('slider') as HTMLInputElement
    expect(input).toHaveAttribute('min', '1')
    expect(input).toHaveAttribute('max', '10')
    expect(input).toHaveAttribute('step', '1')
    expect(input).toHaveValue('5')
  })

  it('has an accessible name so the slider is not announced as an unlabelled control', () => {
    const device = canonicalDevice([isOnCap, effectSpeedCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.effectSpeed': { kind: CapabilityKind.Number, number: 50 },
    })
    renderControl(device)

    expect(screen.getByRole('slider', { name: 'Effect speed' })).toBeInTheDocument()
  })
})

const fullLight = canonicalDevice(
  [
    isOnCap,
    brightnessCap,
    colorTempCap,
    colorCapability,
    hsXyColorModeCap,
    effectCap,
    { key: 'light.effectSpeed', kind: CapabilityKind.Number, controllable: true, label: 'Effect speed', unit: 'percent', min: 0, max: 100, step: 1 },
  ],
  {
    'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
    'light.brightness': { kind: CapabilityKind.Number, number: 80 },
    'light.colorTemperature': { kind: CapabilityKind.Number, number: 4000 },
    'light.color': {
      kind: CapabilityKind.Color,
      color: { red: 128, green: 255, blue: 255, model: 1, hue: 180.4, saturation: 53.14960629921261 },
    },
    'light.colorMode': { kind: CapabilityKind.OpenEnum, text: 'hs' },
    'light.effect': null,
    'light.effectSpeed': { kind: CapabilityKind.Number, number: 40 },
  },
)

describe('LightDeviceControl presentation', () => {
  it('words the state in sentence case with the brightness summary', () => {
    renderControl(fullLight)
    expect(screen.getByTestId('device-state-text').textContent).toBe('On · 80\u00a0%')
  })

  it('words an off light as "Off"', () => {
    renderControl(canonicalDevice([isOnCap, brightnessCap], { 'light.isOn': { kind: CapabilityKind.Toggle, toggle: false } }))
    expect(screen.getByTestId('device-state-text').textContent).toBe('Off')
  })

  it('prints the saturation and hue as whole numbers, in the value text and on the slider label', () => {
    renderControl(fullLight)
    expect(screen.getByTestId('color-saturation-value').textContent).toBe('53\u00a0%')
    expect(screen.getByTestId('color-hue-value').textContent).toBe('180°')
    expect(screen.getByTestId('color-saturation-value').textContent).not.toMatch(/\d\.\d/)
  })

  it('labels exactly one row "Color" when the light also advertises hue and saturation', () => {
    renderControl(fullLight)
    expect(screen.getAllByText('Color')).toHaveLength(1)
    expect(screen.queryByTestId('color-space-swatch')).toBeNull()
  })

  it('reads "Not set" on the effect select while no effect runs', () => {
    renderControl(fullLight)
    expect(screen.getByRole('combobox')).toHaveTextContent('Not set')
  })

  describe('in the Basic drawer', () => {
    let settingsTarget: HTMLElement

    function renderInDrawer(device: TypedLightDevice) {
      settingsTarget = document.createElement('div')
      document.body.appendChild(settingsTarget)
      render(
        <DrawerPresentationContext.Provider value={{ settingsTarget }}>
          <LightDeviceControl device={device} canControl />
        </DrawerPresentationContext.Provider>,
        { wrapper: createWrapper() },
      )
    }

    afterEach(() => {
      cleanup()
      settingsTarget.remove()
    })

    it('keeps on/off, brightness, colour temperature and one colour picker in the control', () => {
      renderInDrawer(fullLight)
      expect(screen.getByTestId('device-toggle-input')).toBeInTheDocument()
      expect(screen.getByTestId('brightness-slider')).toBeInTheDocument()
      expect(screen.getByTestId('color-temp-slider')).toBeInTheDocument()
      expect(screen.getAllByTestId('color-picker-input')).toHaveLength(1)
    })

    it('folds hue, saturation, effect and effect speed into the collapsed Settings, and drops the mode chip', () => {
      renderInDrawer(fullLight)
      const settings = within(settingsTarget)
      expect(settings.getByTestId('basic-drawer-settings')).toHaveTextContent('Settings · 4')
      for (const id of ['color-hue-slider', 'color-saturation-slider', 'effect-speed-slider']) {
        expect(settings.getByTestId(id)).toBeInTheDocument()
        expect(within(screen.getByTestId('device-control-test-light')).queryByTestId(id)).toBeNull()
      }
      expect(settings.getByRole('combobox', { hidden: true })).toHaveTextContent('Not set')
      expect(within(screen.getByTestId('device-control-test-light')).queryByRole('combobox', { hidden: true })).toBeNull()
      expect(screen.queryByTestId('color-mode-chip')).toBeNull()
    })

    it('shows no Settings group for a light with nothing to configure', () => {
      renderInDrawer(canonicalDevice([isOnCap, brightnessCap], {
        'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'light.brightness': { kind: CapabilityKind.Number, number: 50 },
      }))
      expect(screen.queryByTestId('basic-drawer-settings')).toBeNull()
    })

    it('still commits a setting changed inside the collapsed group', async () => {
      const user = setupUser()
      renderInDrawer(fullLight)
      await user.click(within(settingsTarget).getByRole('combobox', { hidden: true }))
      await user.click(screen.getByRole('option', { name: 'Rainbow' }))
      await waitFor(() => {
        expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-light', {
          deviceType: CanonicalDeviceType.Light,
          values: [{ key: 'light.effect', kind: CapabilityKind.OpenEnum, textValue: 'rainbow' }],
        })
      })
    })
  })
})

describe('LightDeviceControl values the light has not reported', () => {
  it('reads "—" for an unreported colour temperature, never the range minimum, while the thumb rests there', () => {
    const device = canonicalDevice([isOnCap, { ...colorTempCap, min: 1000 }], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.colorTemperature': null,
    })
    renderControl(device)

    expect(screen.getByTestId('color-temp-value')).toHaveTextContent('—')
    expect(screen.getByTestId('color-temp-value')).not.toHaveTextContent(/1[\s,.]?000/)
    expect(within(screen.getByTestId('color-temp-slider')).getByRole('slider')).toHaveValue('1000')
  })

  it('reads "—" for an unreported brightness and transition', () => {
    const device = canonicalDevice([isOnCap, brightnessCap, transitionCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'light.brightness': null,
      'light.transition': null,
    })
    renderControl(device)

    expect(screen.getByTestId('brightness-value')).toHaveTextContent('—')
    expect(screen.getByTestId('transition-value')).toHaveTextContent('—')
  })

  it('shows the reported value once the light states one', () => {
    const device = canonicalDevice([isOnCap, colorTempCap], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'light.colorTemperature': { kind: CapabilityKind.Number, number: 4000 },
    })
    renderControl(device)

    expect(screen.getByTestId('color-temp-value')).toHaveTextContent(/4[,\s]?000/)
  })
})
