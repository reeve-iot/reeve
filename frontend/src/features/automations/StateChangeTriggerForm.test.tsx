import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { server } from '../../test/server'
import { findEnabled, setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { useState, type ReactElement } from 'react'
import { render as renderApp } from '../../test/render'
import { DecimalGuardHost } from '../../test/decimalGuardHost'
import { StateChangeTriggerForm } from './StateChangeTriggerForm'
import { CapabilityKind, CanonicalDeviceType } from '../../contracts/capabilityAvailability'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { formatInstantForDisplay, type Helper } from '../../contracts/helperContracts'

const render = (ui: ReactElement) => renderApp(<DecimalGuardHost>{ui}</DecimalGuardHost>)

function makeDevice(
  partial: Pick<TypedDeviceSummary, 'id' | 'friendlyName'> & Partial<TypedDeviceSummary>,
): TypedDeviceSummary {
  return {
    sourceId: `src-${partial.id}`,
    deviceType: null,
    roomId: null,
    roomName: null,
    availability: 'Online',
    capturedAtUtc: null,
    lastSeenAtUtc: null,
    freshness: 'Fresh',
    isControllable: true,
    capabilities: [],
    effectiveAccess: {
      deviceId: partial.id,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    unmappedProperties: [],
    ...partial,
  } as TypedDeviceSummary
}

const LOCK_DEVICE = makeDevice({
  id: '11111111-1111-4111-8111-111111111111',
  friendlyName: 'Front Door Lock',
  deviceType: 'Lock',
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Lock,
    capabilities: [
      {
        key: 'lock.lockState',
        kind: CapabilityKind.Enum,
        controllable: true,
        label: 'Lock state',
        allowedTokens: ['locked', 'unlocked', 'jammed', 'unknown'],
      },
      {
        key: 'lock.batteryLevel',
        kind: CapabilityKind.Number,
        controllable: false,
        label: 'Battery level',
        unit: 'percent',
        min: 0,
        max: 100,
      },
    ],
  },
})

const SENSOR_DEVICE = makeDevice({
  id: '44444444-4444-4444-8444-444444444444',
  friendlyName: 'Air Quality Sensor',
  deviceType: 'Sensor',
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Sensor,
    capabilities: [
      {
        key: 'sensor.co2',
        kind: CapabilityKind.Number,
        controllable: false,
        label: 'Co2',
        unit: 'ppm',
        min: 0,
        max: 5000,
      },
      {
        key: 'sensor.contactOpen',
        kind: CapabilityKind.Toggle,
        controllable: false,
        label: 'Contact open',
      },
    ],
  },
})

const SMOKE_DETECTOR_DEVICE = makeDevice({
  id: '55555555-5555-4555-8555-555555555555',
  friendlyName: 'Smoke Detector',
  deviceType: 'SmokeCoDetector',
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.SmokeCoDetector,
    capabilities: [
      {
        key: 'smokecodetector.alarmState',
        kind: CapabilityKind.Enum,
        controllable: false,
        label: 'Alarm state',
        allowedTokens: ['normal', 'warning', 'critical'],
      },
      {
        key: 'smokecodetector.muted',
        kind: CapabilityKind.Toggle,
        controllable: true,
        label: 'Muted',
      },
    ],
  },
})

const LIGHT_DEVICE = makeDevice({
  id: '22222222-2222-4222-8222-222222222222',
  friendlyName: 'Hall Light',
  deviceType: 'Light',
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Light,
    capabilities: [
      { key: 'light.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'On' },
      {
        key: 'light.brightness',
        kind: CapabilityKind.Number,
        controllable: true,
        label: 'Brightness',
        unit: 'percent',
        min: 0,
        max: 100,
      },
    ],
  },
})

const OUTLET_ID = '88888888-8888-4888-8888-888888888888'
const OUTLET_DEVICE = makeDevice({
  id: OUTLET_ID,
  friendlyName: 'Balcony Outlet',
  deviceType: 'Outlet',
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Outlet,
    capabilities: [
      {
        key: 'outlet.channels',
        kind: CapabilityKind.Channel,
        controllable: true,
        label: 'Channels',
        channels: [{ number: 1, sourceId: 'one', label: 'State', controllable: true }, { number: 2, sourceId: 'two', label: 'State', controllable: true }],
      },
      { key: 'outlet.indicatorMode', kind: CapabilityKind.OpenEnum, controllable: true, label: 'Indicator mode' },
    ],
  },
  canonicalState: {
    'outlet.channels[99].isOn': { kind: CapabilityKind.Toggle, toggle: true },
    'outlet.indicatorMode': { kind: CapabilityKind.OpenEnum, text: 'on' },
  },
})

const CHANNEL_ONLY_ID = '77777777-7777-4777-8777-777777777777'
const CHANNEL_ONLY_OUTLET = makeDevice({
  id: CHANNEL_ONLY_ID,
  friendlyName: 'Kitchen Socket',
  deviceType: 'Outlet',
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Outlet,
    capabilities: [
      {
        key: 'outlet.channels',
        kind: CapabilityKind.Channel,
        controllable: true,
        label: 'Channels',
        channels: [{ number: 1, sourceId: 'one', label: 'State', controllable: true }],
      },
    ],
  },
  canonicalState: { 'outlet.channels[1].isOn': { kind: CapabilityKind.Toggle, toggle: false } },
})

const REMOTE_ID = '99999999-9999-4999-8999-999999999999'
const SCENE_CONTROLLER_DEVICE = makeDevice({
  id: REMOTE_ID,
  friendlyName: 'Bedroom Remote',
  deviceType: 'SceneController',
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.SceneController,
    capabilities: [
      {
        key: 'scenecontroller.channels',
        kind: CapabilityKind.Channel,
        controllable: false,
        label: 'Buttons',
        channels: [
          { number: 0, sourceId: null, label: 'Button 1', controllable: false },
          { number: 1, sourceId: null, label: 'Button 2', controllable: false },
        ],
      },
      { key: 'scenecontroller.batteryLow', kind: CapabilityKind.Toggle, controllable: false, label: 'Battery low' },
    ],
  },
  canonicalState: { 'scenecontroller.batteryLow': { kind: CapabilityKind.Toggle, toggle: false } },
})

const VENDOR_KEY_DEVICE = makeDevice({
  id: '33333333-3333-4333-8333-333333333333',
  friendlyName: 'Vendor Gadget',
  deviceType: 'Unknown',
  capabilities: [
    {
      capabilityKey: 'mode',
      displayName: 'Mode',
      friendlyName: null,
      isControllable: true,
      unit: null,
      allowedValues: ['eco', 'boost'],
    },
  ],
})

const CAMERA_ID = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'
const CAMERA_DEVICE = makeDevice({
  id: CAMERA_ID,
  friendlyName: 'Porch Camera',
  deviceType: 'Camera',
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Camera,
    capabilities: [{ key: 'camera.motion', kind: CapabilityKind.Toggle, controllable: false, label: 'Motion' }],
  },
})

function lastConfig(onChange: ReturnType<typeof vi.fn>): Record<string, unknown> {
  const calls = onChange.mock.calls
  return JSON.parse(calls[calls.length - 1][0] as string)
}

const combo = (index: number) => screen.getAllByRole('combobox')[index]
const DEVICE = 0
const CAPABILITY = 1
const FROM_STATE = 2
const OPERATOR = 3
const TO_STATE = 4

async function selectOption(
  user: ReturnType<typeof setupUser>,
  index: number,
  name: RegExp | string,
) {
  await user.click(await findEnabled(() => combo(index)))
  const listbox = await screen.findByRole('listbox')
  await within(listbox).findByRole('option', { name })
  await within(listbox).getByRole('option', { name }).click()
  await waitFor(() => expect(screen.queryByRole('listbox')).not.toBeInTheDocument())
}

async function chooseDeviceAndCapability(
  user: ReturnType<typeof setupUser>,
  deviceName: string,
  capabilityName: string,
) {
  await selectOption(user, DEVICE, deviceName)
  await selectOption(user, CAPABILITY, capabilityName)
}

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

const VACUUM_DEVICE = makeDevice({
  id: '55555555-5555-4555-8555-555555555555',
  friendlyName: 'Dreame X50',
  deviceType: 'Vacuum',
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Vacuum,
    capabilities: [
      {
        key: 'vacuum.activity',
        kind: CapabilityKind.Enum,
        controllable: false,
        label: 'Activity',
        allowedTokens: ['cleaning', 'docked', 'idle'],
      },
      {
        key: 'vacuum.selectedAreas',
        kind: CapabilityKind.TokenSet,
        controllable: true,
        label: 'Selected areas',
        allowedTokens: ['Kuchnia', 'Salon'],
      },
    ],
  },
})

const CHIME_DEVICE = makeDevice({
  id: '66666666-6666-4666-8666-666666666666',
  friendlyName: 'Hall chime',
  deviceType: 'Chime',
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Chime,
    capabilities: [
      { key: 'chime.command', kind: CapabilityKind.Enum, controllable: true, label: 'Command', allowedTokens: ['play'] },
      { key: 'chime.enabled', kind: CapabilityKind.Toggle, controllable: true, label: 'Enabled' },
    ],
  },
})

const WASHER_DEVICE = makeDevice({
  id: '77777777-7777-4777-8777-777777777777',
  friendlyName: 'Washer',
  deviceType: 'Appliance',
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Appliance,
    capabilities: [
      { key: 'appliance.operationalState', kind: CapabilityKind.Enum, controllable: false, label: 'Operational state', allowedTokens: ['stopped', 'running', 'paused', 'error'] },
      { key: 'appliance.command', kind: CapabilityKind.Enum, controllable: true, label: 'Command', allowedTokens: ['start', 'pause', 'resume', 'stop'] },
    ],
  },
})

const PURIFIER_DEVICE = makeDevice({
  id: '88888888-8888-4888-8888-888888888888',
  friendlyName: 'Bedroom purifier',
  deviceType: 'AirPurifier',
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.AirPurifier,
    capabilities: [
      { key: 'airpurifier.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Is on' },
      { key: 'airpurifier.command', kind: CapabilityKind.Enum, controllable: true, label: 'Command', allowedTokens: ['reset_hepa_filter', 'reset_carbon_filter'] },
    ],
  },
})

describe('StateChangeTriggerForm — canonical (descriptor-driven)', () => {
  it('offers an air purifier its power switch but not its write-only filter reset command', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([PURIFIER_DEVICE])
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    await selectOption(user, DEVICE, 'Bedroom purifier')

    await user.click(await findEnabled(() => combo(CAPABILITY)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Is on' })).toBeInTheDocument()
    expect(within(listbox).queryByRole('option', { name: 'Command' })).not.toBeInTheDocument()
  })

  it('offers an appliance its operational state but not its write-only command verbs', async () => {
    server.use(http.get('/api/devices', () => HttpResponse.json([WASHER_DEVICE])))
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    await selectOption(user, DEVICE, 'Washer')

    await user.click(await findEnabled(() => combo(CAPABILITY)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Operational state' })).toBeInTheDocument()
    expect(within(listbox).queryByRole('option', { name: 'Command' })).not.toBeInTheDocument()
  })

  it('offers a chime its enabled switch but not its write-only play command', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CHIME_DEVICE])
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    await selectOption(user, DEVICE, 'Hall chime')

    await user.click(await findEnabled(() => combo(CAPABILITY)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Enabled' })).toBeInTheDocument()
    expect(within(listbox).queryByRole('option', { name: 'Command' })).not.toBeInTheDocument()
  })


  it('offers the canonical lock.lockState capability (friendly "Lock state") for a Lock device', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LOCK_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)

    await selectOption(user, DEVICE, 'Front Door Lock')

    await user.click(await findEnabled(() => combo(CAPABILITY)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Lock state' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Battery level' })).toBeInTheDocument()
  })

  it('does NOT offer a TokenSet capability, because a set has no edge to trigger on', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([VACUUM_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)

    await selectOption(user, DEVICE, 'Dreame X50')

    await user.click(await findEnabled(() => combo(CAPABILITY)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Activity' })).toBeInTheDocument()
    expect(within(listbox).queryByRole('option', { name: 'Selected areas' })).not.toBeInTheDocument()
  })

  it('writes the canonical lock.lockState key + canonical "locked" value when "Locked" is chosen', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LOCK_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)
    await chooseDeviceAndCapability(user, 'Front Door Lock', 'Lock state')

    await user.click(await findEnabled(() => combo(TO_STATE)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Locked' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Unlocked' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Jammed' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Unknown' })).toBeInTheDocument()
    await within(listbox).getByRole('option', { name: 'Locked' }).click()

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: LOCK_DEVICE.id,
        canonicalCapabilityKey: 'lock.lockState',
        toValue: 'locked',
      })
    })
    expect(lastConfig(onChange)).not.toHaveProperty('capabilityKey')
  })

  it('writes the canonical From + To tokens for a locked→unlocked edge', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LOCK_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)
    await chooseDeviceAndCapability(user, 'Front Door Lock', 'Lock state')

    await selectOption(user, FROM_STATE, 'Locked')
    await user.click(await findEnabled(() => combo(TO_STATE)))
    await within(await screen.findByRole('listbox')).getByRole('option', { name: 'Unlocked' }).click()

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: LOCK_DEVICE.id,
        canonicalCapabilityKey: 'lock.lockState',
        fromValue: 'locked',
        toValue: 'unlocked',
      })
    })
  })

  it('renders a true/false To-state Select for a Toggle capability (light.isOn) and writes "true"', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LIGHT_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)
    await chooseDeviceAndCapability(user, 'Hall Light', 'On')

    await user.click(await findEnabled(() => combo(TO_STATE)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'True' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'False' })).toBeInTheDocument()
    await within(listbox).getByRole('option', { name: 'True' }).click()

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: LIGHT_DEVICE.id,
        canonicalCapabilityKey: 'light.isOn',
        toValue: 'true',
      })
    })
  })

  it('renders a number input for a Number capability and writes the canonical number', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LIGHT_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)
    await chooseDeviceAndCapability(user, 'Hall Light', 'Brightness')

    const toState = screen.getByRole('textbox', { name: 'To state' })
    await user.type(toState, '42')

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: LIGHT_DEVICE.id,
        canonicalCapabilityKey: 'light.brightness',
        toValue: '42',
      })
    })
  })

  it('sensor.co2 (Number, read-only) is offered in the capability picker for a Sensor', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([SENSOR_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectOption(user, DEVICE, 'Air Quality Sensor')

    await user.click(await findEnabled(() => combo(CAPABILITY)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Co2' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Contact open' })).toBeInTheDocument()
  })

  it('selecting sensor.co2 renders a Number input bounded by descriptor min/max; entering a value emits the canonical key + numeric string', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([SENSOR_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)
    await chooseDeviceAndCapability(user, 'Air Quality Sensor', 'Co2')

    const toState = screen.getByRole('textbox', { name: 'To state' })
    await user.type(toState, '6000')
    expect(screen.getByText('Must be between 0 and 5000')).toBeInTheDocument()

    await user.clear(toState)
    await user.type(toState, '800')

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: SENSOR_DEVICE.id,
        canonicalCapabilityKey: 'sensor.co2',
        toValue: '800',
      })
    })
    expect(lastConfig(onChange)).not.toHaveProperty('capabilityKey')
  })

  it('sensor.contactOpen (Toggle, read-only) is offered; selecting it renders true/false and emits "true"', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([SENSOR_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)
    await chooseDeviceAndCapability(user, 'Air Quality Sensor', 'Contact open')

    await user.click(await findEnabled(() => combo(TO_STATE)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'True' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'False' })).toBeInTheDocument()
    await within(listbox).getByRole('option', { name: 'True' }).click()

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: SENSOR_DEVICE.id,
        canonicalCapabilityKey: 'sensor.contactOpen',
        toValue: 'true',
      })
    })
  })

  it('smokecodetector.alarmState (Enum, read-only) is offered; selecting it renders a token Select; emits canonical token', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([SMOKE_DETECTOR_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)
    await chooseDeviceAndCapability(user, 'Smoke Detector', 'Alarm state')

    await user.click(await findEnabled(() => combo(TO_STATE)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Normal' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Warning' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Critical' })).toBeInTheDocument()
    await within(listbox).getByRole('option', { name: 'Critical' }).click()

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: SMOKE_DETECTOR_DEVICE.id,
        canonicalCapabilityKey: 'smokecodetector.alarmState',
        toValue: 'critical',
      })
    })
  })

  it('read-only⇒trigger-only invariant: smokecodetector.muted (controllable Toggle) is also offered in triggers (no controllable filter)', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([SMOKE_DETECTOR_DEVICE])
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={vi.fn()} />)
    await selectOption(user, DEVICE, 'Smoke Detector')

    await user.click(await findEnabled(() => combo(CAPABILITY)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Alarm state' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Muted' })).toBeInTheDocument()
  })
})

describe('StateChangeTriggerForm — canonical-only (no descriptor shows notice)', () => {
  it('shows the "does not support state-change triggers yet" notice when a no-descriptor device is selected', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([VENDOR_KEY_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)

    await selectOption(user, DEVICE, 'Vendor Gadget')

    expect(
      await screen.findByText(/this device does not support state-change triggers yet/i),
    ).toBeInTheDocument()

    expect(screen.queryByLabelText(/capability/i)).not.toBeInTheDocument()

    const latestConfig = lastConfig(onChange)
    expect(latestConfig).not.toHaveProperty('canonicalCapabilityKey')
    expect(latestConfig.deviceId).toBe(VENDOR_KEY_DEVICE.id)
  })

  it('does NOT offer a vendor-capability picker for a no-descriptor device; From/To State are present but permanently disabled', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([VENDOR_KEY_DEVICE])
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={vi.fn()} />)
    await selectOption(user, DEVICE, 'Vendor Gadget')

    const comboboxes = screen.getAllByRole('combobox')
    const comboboxLabels = comboboxes.map((el) => el.getAttribute('aria-labelledby') ?? el.id ?? '')
    const hasCapabilitySelect = comboboxLabels.some((label) => label.includes('capability'))
    expect(hasCapabilitySelect).toBe(false)

    expect(screen.queryByLabelText(/capability/i)).not.toBeInTheDocument()
  })
})

describe('StateChangeTriggerForm — DDM #71 multi-gang channels + OpenEnum', () => {
  it('offers one comparable option per gang for a multi-gang outlet, and not the raw Channels group', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([OUTLET_DEVICE])
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={vi.fn()} />)
    await selectOption(user, DEVICE, 'Balcony Outlet')
    await user.click(await findEnabled(() => combo(CAPABILITY)))

    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Channel 1' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Channel 2' })).toBeInTheDocument()
    expect(within(listbox).getAllByRole('option').map(option => option.getAttribute('data-value'))).not.toContain('outlet.channels[99].isOn')
    expect(within(listbox).queryByRole('option', { name: 'Channels' })).not.toBeInTheDocument()
  })

  it('writes the per-gang canonical key and the canonical "true" for a gang turning on', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([OUTLET_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)
    await chooseDeviceAndCapability(user, 'Balcony Outlet', 'Channel 2')
    await selectOption(user, TO_STATE, 'True')

    expect(lastConfig(onChange)).toEqual({
      deviceId: OUTLET_ID,
      canonicalCapabilityKey: 'outlet.channels[2].isOn',
      toValue: 'true',
    })
  })

  it('does not show the "no state-change capable properties" dead end for a channel-only socket', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CHANNEL_ONLY_OUTLET])
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={vi.fn()} />)
    await selectOption(user, DEVICE, 'Kitchen Socket')

    expect(screen.queryByText(/no state-change capable properties/i)).not.toBeInTheDocument()
    await user.click(await findEnabled(() => combo(CAPABILITY)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Channel 1' })).toBeInTheDocument()
  })

  it('offers an OpenEnum capability and emits the typed string verbatim', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([OUTLET_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)
    await chooseDeviceAndCapability(user, 'Balcony Outlet', 'Indicator mode')
    await user.type(screen.getByRole('textbox', { name: 'To state' }), 'off')

    await waitFor(() => {
      expect(lastConfig(onChange).canonicalCapabilityKey).toBe('outlet.indicatorMode')
      expect(lastConfig(onChange).toValue).toBe('off')
    })
  })

  it('does not offer stateless scene-controller buttons as trigger targets', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([SCENE_CONTROLLER_DEVICE])
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={vi.fn()} />)
    await selectOption(user, DEVICE, 'Bedroom Remote')
    await user.click(await findEnabled(() => combo(CAPABILITY)))

    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).queryByRole('option', { name: 'Button 1' })).not.toBeInTheDocument()
    expect(within(listbox).queryByRole('option', { name: 'Button 2' })).not.toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Battery low' })).toBeInTheDocument()
  })

  it('offers the numeric comparisons for a Number capability', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LIGHT_DEVICE])
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={vi.fn()} />)
    await chooseDeviceAndCapability(user, 'Hall Light', 'Brightness')

    await user.click(await findEnabled(() => combo(OPERATOR)))
    const listbox = await screen.findByRole('listbox')
    const offered = within(listbox).getAllByRole('option').map((o) => o.textContent)
    expect(offered).toEqual(['is (=)', 'is not (≠)', 'is above (>)', 'is at least (≥)', 'is below (<)', 'is at most (≤)'])
  })

  it('does NOT offer the numeric comparisons for an Enum capability', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LOCK_DEVICE])
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={vi.fn()} />)
    await chooseDeviceAndCapability(user, 'Front Door Lock', 'Lock state')

    await user.click(await findEnabled(() => combo(OPERATOR)))
    const listbox = await screen.findByRole('listbox')
    const offered = within(listbox).getAllByRole('option').map((o) => o.textContent)
    expect(offered).toEqual(['is (=)', 'is not (≠)'])
  })

  it('writes the operator and drops the From State when a threshold is chosen', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LIGHT_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)
    await chooseDeviceAndCapability(user, 'Hall Light', 'Brightness')
    await selectOption(user, OPERATOR, 'is below (<)')

    expect(screen.queryByLabelText('From state')).not.toBeInTheDocument()

    await user.type(screen.getByRole('textbox', { name: 'Value' }), '20')

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: LIGHT_DEVICE.id,
        canonicalCapabilityKey: 'light.brightness',
        toValue: '20',
        operator: 'lt',
      })
    })
  })

  it('omits the operator entirely when it is the default, so an existing trigger re-saves unchanged', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LIGHT_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)
    await chooseDeviceAndCapability(user, 'Hall Light', 'Brightness')
    await user.type(screen.getByRole('textbox', { name: 'To state' }), '42')

    await waitFor(() => {
      expect(lastConfig(onChange)).not.toHaveProperty('operator')
    })
  })

  it('resets the operator when the capability changes', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LIGHT_DEVICE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)
    await chooseDeviceAndCapability(user, 'Hall Light', 'Brightness')
    await selectOption(user, OPERATOR, 'is above (>)')
    await user.type(screen.getByRole('textbox', { name: 'Value' }), '50')
    await waitFor(() => expect(lastConfig(onChange).operator).toBe('gt'))

    await selectOption(user, CAPABILITY, 'On')
    await waitFor(() => {
      expect(lastConfig(onChange)).not.toHaveProperty('operator')
    })
    expect(screen.getByLabelText('From state')).toBeInTheDocument()
  })

  it('reads a stored operator back out of the configuration', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LIGHT_DEVICE])
    const configurationJson = JSON.stringify({
      deviceId: LIGHT_DEVICE.id,
      canonicalCapabilityKey: 'light.brightness',
      fromValue: null,
      toValue: '20',
      operator: 'lte',
    })

    render(<StateChangeTriggerForm configurationJson={configurationJson} onChange={vi.fn()} />)

    expect(await screen.findByText('is at most (≤)')).toBeInTheDocument()
    expect(screen.queryByLabelText('From state')).not.toBeInTheDocument()
  })
})

describe('StateChangeTriggerForm camera motion help', () => {
  it('points a trigger on the camera\'s own motion sensor to the source-neutral Camera — motion trigger', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CAMERA_DEVICE, LIGHT_DEVICE])
    const config = { deviceId: CAMERA_ID, canonicalCapabilityKey: 'camera.motion', fromValue: null, toValue: 'true' }

    render(<StateChangeTriggerForm configurationJson={JSON.stringify(config)} onChange={vi.fn()} />)

    expect(await screen.findByText(/camera.s own motion sensor and nothing else/)).toHaveTextContent(
      'use the "Camera — motion" trigger',
    )
  })

  it('says nothing about it for any other capability', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([CAMERA_DEVICE, LIGHT_DEVICE])
    const config = { deviceId: LIGHT_DEVICE.id, canonicalCapabilityKey: 'light.isOn', fromValue: null, toValue: 'true' }

    render(<StateChangeTriggerForm configurationJson={JSON.stringify(config)} onChange={vi.fn()} />)

    await waitFor(() => expect(screen.getAllByRole('combobox').length).toBeGreaterThan(1))
    expect(screen.queryByText(/own motion sensor/)).not.toBeInTheDocument()
  })
})

function FormWithSaveButton() {
  const [submitCount, setSubmitCount] = useState(0)
  return (
    <>
      <StateChangeTriggerForm configurationJson="{}" onChange={() => {}} submitCount={submitCount} />
      <button type="button" onClick={() => setSubmitCount((count) => count + 1)}>Save</button>
    </>
  )
}

describe('StateChangeTriggerForm required target value', () => {
  it('marks a typed To state as required and reports it empty only once the field is left', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([OUTLET_DEVICE])
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={vi.fn()} />)
    await chooseDeviceAndCapability(user, 'Balcony Outlet', 'Indicator mode')

    const toState = screen.getByRole('textbox', { name: 'To state' })
    expect(toState).toBeRequired()
    expect(screen.queryByText('To state is required')).not.toBeInTheDocument()

    await user.click(toState)
    await user.tab()
    expect(await screen.findByText('To state is required')).toBeInTheDocument()

    await user.type(toState, 'off')
    expect(screen.queryByText('To state is required')).not.toBeInTheDocument()
  })

  it('shows the missing To state of a token capability after a save, and clears it once a token is chosen', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LOCK_DEVICE])
    const user = setupUser()

    render(<FormWithSaveButton />)
    await chooseDeviceAndCapability(user, 'Front Door Lock', 'Lock state')
    expect(screen.queryByText('To state is required')).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByText('To state is required')).toBeInTheDocument()

    await selectOption(user, TO_STATE, 'Locked')
    expect(screen.queryByText('To state is required')).not.toBeInTheDocument()
  })

  it('names the comparison value when a threshold has none', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LIGHT_DEVICE])
    const user = setupUser()

    render(<FormWithSaveButton />)
    await chooseDeviceAndCapability(user, 'Hall Light', 'Brightness')
    await selectOption(user, OPERATOR, 'is below (<)')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(screen.getByRole('textbox', { name: 'Value' })).toBeRequired()
    expect(await screen.findByText('Value is required')).toBeInTheDocument()
  })

  it('does not flag the value while no capability is chosen, since the field cannot be filled yet', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([VENDOR_KEY_DEVICE])
    const user = setupUser()

    render(<FormWithSaveButton />)
    await selectOption(user, DEVICE, 'Vendor Gadget')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText(/this device does not support state-change triggers yet/i)).toBeInTheDocument()
    expect(screen.queryByText('To state is required')).not.toBeInTheDocument()
  })
})

function makeHelper(partial: Pick<Helper, 'id' | 'type' | 'name' | 'displayName'> & Partial<Helper>): Helper {
  return {
    valueJson: '0',
    configJson: '{}',
    attachedToLogicalDeviceId: null,
    createdAtUtc: '2026-11-18T00:00:00Z',
    updatedAtUtc: '2026-11-18T00:00:00Z',
    ...partial,
  }
}

const GUESTS_HELPER = makeHelper({
  id: 'abababab-abab-4bab-8bab-abababababab',
  type: 'Counter',
  name: 'guests',
  displayName: 'Guests',
  valueJson: '3',
})
const AWAY_HELPER = makeHelper({
  id: 'cdcdcdcd-cdcd-4dcd-8dcd-cdcdcdcdcdcd',
  type: 'Boolean',
  name: 'away',
  displayName: 'Away mode',
  valueJson: 'false',
})
const MODE_HELPER = makeHelper({
  id: 'efefefef-efef-4fef-8fef-efefefefefef',
  type: 'ExpressionDerived',
  name: 'house_mode',
  displayName: 'House mode',
  valueJson: '"home"',
  resultType: 'String',
})

const VISIT_HELPER = makeHelper({
  id: '12121212-1212-4212-8212-121212121212',
  type: 'DateTime',
  name: 'next_visit',
  displayName: 'Next visit',
  valueJson: '1700000000',
  configJson: '{"precision":"minute"}',
})

const HELPER = 0
const HELPER_OPERATOR = 2
const HELPER_TO_STATE = 3

describe('StateChangeTriggerForm on a helper', () => {
  function serveHelpers() {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LIGHT_DEVICE])
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([GUESTS_HELPER, AWAY_HELPER, MODE_HELPER, VISIT_HELPER])
  }

  function HelperFormWithSaveButton({ configurationJson, onChange }: { configurationJson: string; onChange: (json: string) => void }) {
    const [submitCount, setSubmitCount] = useState(0)
    return (
      <>
        <StateChangeTriggerForm configurationJson={configurationJson} onChange={onChange} submitCount={submitCount} />
        <button type="button" onClick={() => setSubmitCount((count) => count + 1)}>Save</button>
      </>
    )
  }

  it('shows a stored helper trigger as a helper and re-emits it unchanged', async () => {
    serveHelpers()
    const onChange = vi.fn()
    const stored = { helperId: GUESTS_HELPER.id, capabilityKey: 'value', toValue: '5' }

    render(<StateChangeTriggerForm configurationJson={JSON.stringify(stored)} onChange={onChange} />)

    await waitFor(() => expect(combo(HELPER)).toHaveTextContent('Guests'))
    expect(screen.getByRole('button', { name: 'Helper' })).toHaveAttribute('aria-pressed', 'true')
    expect(screen.queryByRole('combobox', { name: 'Device' })).not.toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: 'To state' })).toHaveValue('5')
    expect(lastConfig(onChange)).toEqual(stored)
  })

  it('edits the target value of a stored number helper trigger and keeps the helper', async () => {
    serveHelpers()
    const onChange = vi.fn()
    const user = setupUser()
    const stored = { helperId: GUESTS_HELPER.id, capabilityKey: 'value', toValue: '5' }

    render(<StateChangeTriggerForm configurationJson={JSON.stringify(stored)} onChange={onChange} />)
    const toState = await findEnabled(() => screen.getByRole('textbox', { name: 'To state' }))
    await user.clear(toState)
    await user.type(toState, '6')
    await selectOption(user, HELPER_OPERATOR, 'is at least (≥)')

    await waitFor(() =>
      expect(lastConfig(onChange)).toEqual({ helperId: GUESTS_HELPER.id, capabilityKey: 'value', toValue: '6', operator: 'gte' }),
    )
  })

  it('picks a boolean helper for a new trigger and offers true and false as its states', async () => {
    serveHelpers()
    const onChange = vi.fn()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={onChange} />)
    await user.click(screen.getByRole('button', { name: 'Helper' }))
    await selectOption(user, HELPER, /Away mode/)
    await selectOption(user, HELPER_TO_STATE, 'True')

    await waitFor(() => expect(lastConfig(onChange)).toEqual({ helperId: AWAY_HELPER.id, toValue: 'true' }))
  })

  it('writes a text helper value in the form the helper stores it', async () => {
    serveHelpers()
    const onChange = vi.fn()
    const user = setupUser()
    const stored = { helperId: MODE_HELPER.id, toValue: '"home"' }

    render(<StateChangeTriggerForm configurationJson={JSON.stringify(stored)} onChange={onChange} />)
    const toState = await findEnabled(() => screen.getByRole('textbox', { name: 'To state' }))
    expect(toState).toHaveValue('home')
    await user.clear(toState)
    await user.type(toState, 'away')

    await waitFor(() => expect(lastConfig(onChange)).toEqual({ helperId: MODE_HELPER.id, toValue: '"away"' }))
  })

  it('drops the helper when the trigger is switched back to a device', async () => {
    serveHelpers()
    const onChange = vi.fn()
    const user = setupUser()
    const stored = { helperId: GUESTS_HELPER.id, capabilityKey: 'value', toValue: '5' }

    render(<StateChangeTriggerForm configurationJson={JSON.stringify(stored)} onChange={onChange} />)
    await waitFor(() => expect(combo(HELPER)).toHaveTextContent('Guests'))
    await user.click(screen.getByRole('button', { name: 'Device' }))
    await chooseDeviceAndCapability(user, 'Hall Light', 'On')

    await waitFor(() =>
      expect(lastConfig(onChange)).toEqual({ deviceId: LIGHT_DEVICE.id, canonicalCapabilityKey: 'light.isOn' }),
    )
  })

  it('requires the target value of a helper trigger after a save', async () => {
    serveHelpers()
    const user = setupUser()

    render(<HelperFormWithSaveButton configurationJson={JSON.stringify({ helperId: GUESTS_HELPER.id })} onChange={vi.fn()} />)
    await findEnabled(() => screen.getByRole('textbox', { name: 'To state' }))
    expect(screen.queryByText('To state is required')).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByText('To state is required')).toBeInTheDocument()
  })

  it('refuses a fraction for a counter, which only ever holds whole numbers', async () => {
    serveHelpers()
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson={JSON.stringify({ helperId: GUESTS_HELPER.id, toValue: '5' })} onChange={vi.fn()} />)
    const toState = await findEnabled(() => screen.getByRole('textbox', { name: 'To state' }))
    await user.clear(toState)
    await user.type(toState, '2.5')
    await user.tab()

    expect(await screen.findByText('Enter a whole number')).toBeInTheDocument()
  })

  it('shows a text value the helper stored with escapes as the text itself, and writes typed text back as a JSON string', async () => {
    serveHelpers()
    const onChange = vi.fn()
    const user = setupUser()
    const stored = { helperId: MODE_HELPER.id, toValue: '"pochmurno \\u0026 wietrznie"' }

    render(<StateChangeTriggerForm configurationJson={JSON.stringify(stored)} onChange={onChange} />)
    const toState = await findEnabled(() => screen.getByRole('textbox', { name: 'To state' }))
    expect(toState).toHaveValue('pochmurno & wietrznie')
    await user.clear(toState)
    await user.type(toState, 'zażółć')

    await waitFor(() => expect(lastConfig(onChange)).toEqual({ helperId: MODE_HELPER.id, toValue: '"zażółć"' }))
  })

  it('leaves the date of a new DateTime target empty, and writes the picked instant in epoch seconds', async () => {
    serveHelpers()
    const onChange = vi.fn()
    const user = setupUser()

    render(<HelperFormWithSaveButton configurationJson="{}" onChange={onChange} />)
    await user.click(screen.getByRole('button', { name: 'Helper' }))
    await selectOption(user, HELPER, /Next visit/)
    const toState = await findEnabled(() => screen.getByLabelText(/^To state/))
    expect(toState).toHaveValue('')

    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByText('To state is required')).toBeInTheDocument()
    expect(toState).toHaveValue('')

    fireEvent.change(toState, { target: { value: '2026-11-18T10:30' } })
    expect(toState).toHaveValue('2026-11-18T10:30')
    await waitFor(() =>
      expect(lastConfig(onChange)).toEqual({
        helperId: VISIT_HELPER.id,
        toValue: String(new Date('2026-11-18T10:30').getTime() / 1000),
      }),
    )
    expect(screen.queryByText('To state is required')).not.toBeInTheDocument()

    fireEvent.change(toState, { target: { value: '' } })
    expect(toState).toHaveValue('')
    await waitFor(() => expect(lastConfig(onChange)).toEqual({ helperId: VISIT_HELPER.id }))
  })

  it('keeps a stored threshold readable while the helpers are still loading', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    vi.spyOn(apiClient.helpers, 'list').mockReturnValue(new Promise(() => {}))
    const stored = { helperId: GUESTS_HELPER.id, operator: 'gt', toValue: '5' }

    render(<StateChangeTriggerForm configurationJson={JSON.stringify(stored)} onChange={vi.fn()} />)

    expect(await screen.findByRole('combobox', { name: 'Comparison' })).toHaveTextContent('is above (>)')
    expect(screen.getByRole('textbox', { name: 'Value' })).toHaveValue('5')
  })

  it('says the helpers could not be loaded and still shows the stored trigger', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    vi.spyOn(apiClient.helpers, 'list').mockRejectedValue(new Error('Forbidden'))
    const onChange = vi.fn()
    const stored = { helperId: GUESTS_HELPER.id, capabilityKey: 'value', toValue: '5' }

    render(<StateChangeTriggerForm configurationJson={JSON.stringify(stored)} onChange={onChange} />)

    expect(await screen.findByText(/Helpers could not be loaded/)).toBeInTheDocument()
    expect(combo(HELPER)).toHaveTextContent(GUESTS_HELPER.id)
    expect(screen.getByRole('textbox', { name: 'To state' })).toHaveValue('5')
    expect(lastConfig(onChange)).toEqual(stored)
  })

  it('shows the missing target of a helper it cannot load after a save', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    vi.spyOn(apiClient.helpers, 'list').mockRejectedValue(new Error('Forbidden'))
    const user = setupUser()

    render(<HelperFormWithSaveButton configurationJson={JSON.stringify({ helperId: GUESTS_HELPER.id })} onChange={vi.fn()} />)
    expect(await screen.findByText(/Helpers could not be loaded/)).toBeInTheDocument()
    expect(screen.queryByText('To state is required')).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByText('To state is required')).toBeInTheDocument()
  })

  it('labels a stored From state by the text a string helper holds', async () => {
    serveHelpers()
    const stored = { helperId: MODE_HELPER.id, fromValue: '"home"', toValue: '"away"' }

    render(<StateChangeTriggerForm configurationJson={JSON.stringify(stored)} onChange={vi.fn()} />)

    await waitFor(() => expect(combo(HELPER)).toHaveTextContent('House mode'))
    expect(screen.getByRole('combobox', { name: 'From state' })).toHaveTextContent(/^home$/)
  })

  it('labels a stored From state of a DateTime helper as the instant it names', async () => {
    serveHelpers()
    const stored = { helperId: VISIT_HELPER.id, fromValue: '1700000000', toValue: '1800000000' }

    render(<StateChangeTriggerForm configurationJson={JSON.stringify(stored)} onChange={vi.fn()} />)

    await waitFor(() => expect(combo(HELPER)).toHaveTextContent('Next visit'))
    const from = screen.getByRole('combobox', { name: 'From state' })
    expect(from).toHaveTextContent(formatInstantForDisplay('1700000000', 'minute'))
    expect(from).not.toHaveTextContent('1700000000')
  })

  it('labels a stored true or false From state as True or False while the helpers load', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    vi.spyOn(apiClient.helpers, 'list').mockReturnValue(new Promise(() => {}))
    const stored = { helperId: AWAY_HELPER.id, fromValue: 'true', toValue: 'false' }

    render(<StateChangeTriggerForm configurationJson={JSON.stringify(stored)} onChange={vi.fn()} />)

    expect(await screen.findByRole('combobox', { name: 'From state' })).toHaveTextContent(/^True$/)
  })

  it('says how to get a helper when there is none yet', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([])
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([])
    const user = setupUser()

    render(<StateChangeTriggerForm configurationJson="{}" onChange={vi.fn()} />)
    await user.click(screen.getByRole('button', { name: 'Helper' }))

    expect(await screen.findByText(/No helpers yet/)).toBeInTheDocument()
  })
})

describe('StateChangeTriggerForm stored device keys', () => {
  it('drops the vendor capability key of a device trigger, which only a helper trigger reads', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LIGHT_DEVICE])
    const onChange = vi.fn()
    const stored = { deviceId: LIGHT_DEVICE.id, canonicalCapabilityKey: 'light.isOn', capabilityKey: 'state', toValue: 'true' }

    render(<StateChangeTriggerForm configurationJson={JSON.stringify(stored)} onChange={onChange} />)

    await waitFor(() =>
      expect(lastConfig(onChange)).toEqual({ deviceId: LIGHT_DEVICE.id, canonicalCapabilityKey: 'light.isOn', toValue: 'true' }),
    )
  })
})
