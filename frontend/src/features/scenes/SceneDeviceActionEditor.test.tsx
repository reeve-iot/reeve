import { useState, type ReactElement } from 'react'
import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { describe, expect, it } from 'vitest'
import { render as renderApp } from '../../test/render'
import { DecimalGuardHost } from '../../test/decimalGuardHost'
import { SceneDeviceActionEditor } from './SceneDeviceActionEditor'
import { DecimalGuardContext, useDecimalGuard } from '../../lib/decimalGuard'
import { CapabilityKind, CanonicalDeviceType } from '../../contracts/capabilityAvailability'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../../contracts/typedDeviceContracts'

const render = (ui: ReactElement) => renderApp(<DecimalGuardHost>{ui}</DecimalGuardHost>)

const lightDescriptor = {
  deviceType: CanonicalDeviceType.Light,
  capabilities: [
    { key: 'light.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Power' },
    {
      key: 'light.brightness',
      kind: CapabilityKind.Number,
      controllable: true,
      label: 'Brightness',
      unit: 'percent',
      min: 0,
      max: 100,
      step: 1,
    },
    {
      key: 'light.color',
      kind: CapabilityKind.Color,
      controllable: true,
      label: 'Color',
    },
    {
      key: 'light.batteryLevel',
      kind: CapabilityKind.Number,
      controllable: false,
      label: 'Battery',
      unit: 'percent',
    },
  ],
}

const lockDescriptor = {
  deviceType: CanonicalDeviceType.Lock,
  capabilities: [
    {
      key: 'lock.lockState',
      kind: CapabilityKind.Enum,
      controllable: true,
      label: 'Lock state',
      allowedTokens: ['locked', 'unlocked'],
    },
  ],
}

const switchDescriptor = {
  deviceType: CanonicalDeviceType.Switch,
  capabilities: [
    {
      key: 'switch.channels',
      kind: CapabilityKind.Channel,
      controllable: true,
      label: 'Channels',
      channels: [
        { number: 0, sourceId: 'spotlights', label: 'Spotlights', controllable: true },
        { number: 1, sourceId: 'counter', label: 'Counter', controllable: true },
      ],
    },
  ],
}

const sensorDescriptor = {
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
}

const smokeDetectorDescriptor = {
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
}

function lightDevice(): TypedDeviceSummary {
  return {
    id: 'light-1',
    friendlyName: 'Living Room Light',
    roomName: 'Living Room',
    availabilityDescriptor: lightDescriptor,
  } as unknown as TypedDeviceSummary
}

function lockDevice(): TypedDeviceSummary {
  return {
    id: 'lock-1',
    friendlyName: 'Front Door',
    roomName: 'Hallway',
    availabilityDescriptor: lockDescriptor,
  } as unknown as TypedDeviceSummary
}

function switchDevice(): TypedDeviceSummary {
  return {
    id: 'switch-1',
    friendlyName: 'Kitchen Ceiling Spots',
    roomName: 'Kitchen',
    availabilityDescriptor: switchDescriptor,
    canonicalState: {
      'switch.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'switch.channels[1].isOn': { kind: CapabilityKind.Toggle, toggle: false },
    },
  } as unknown as TypedDeviceSummary
}

const duplicateLabelOutletDescriptor = {
  deviceType: CanonicalDeviceType.Outlet,
  capabilities: [
    {
      key: 'outlet.channels',
      kind: CapabilityKind.Channel,
      controllable: true,
      label: 'Channels',
      channels: [
        { number: 1, sourceId: 'one', label: 'State', controllable: true },
        { number: 2, sourceId: 'two', label: 'State', controllable: true },
      ],
    },
  ],
}

function duplicateLabelOutletDevice(): TypedDeviceSummary {
  return {
    id: 'outlet-1',
    friendlyName: 'Balcony Outlet',
    roomName: 'Balcony',
    availabilityDescriptor: duplicateLabelOutletDescriptor,
  } as unknown as TypedDeviceSummary
}

const sceneControllerDescriptor = {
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
  ],
}

function sceneControllerDevice(): TypedDeviceSummary {
  return {
    id: 'remote-1',
    friendlyName: 'Bedroom Remote',
    roomName: 'Bedroom',
    availabilityDescriptor: sceneControllerDescriptor,
    canonicalState: { 'scenecontroller.batteryLow': { kind: CapabilityKind.Toggle, toggle: false } },
  } as unknown as TypedDeviceSummary
}

function sensorDevice(): TypedDeviceSummary {
  return {
    id: 'sensor-1',
    friendlyName: 'Air Quality Sensor',
    roomName: 'Living Room',
    availabilityDescriptor: sensorDescriptor,
  } as unknown as TypedDeviceSummary
}

function smokeDetectorDevice(): TypedDeviceSummary {
  return {
    id: 'smoke-1',
    friendlyName: 'Smoke Detector',
    roomName: 'Kitchen',
    availabilityDescriptor: smokeDetectorDescriptor,
  } as unknown as TypedDeviceSummary
}

function detail(device: TypedDeviceSummary): TypedDeviceDetail {
  return device as unknown as TypedDeviceDetail
}

function Host({
  initialAction,
  devices,
  deviceDetailsById,
  onActionChange,
}: {
  initialAction: { deviceId: string; capabilityKey: string; targetValueJson: string }
  devices: TypedDeviceSummary[]
  deviceDetailsById: Record<string, TypedDeviceDetail>
  onActionChange: (action: { deviceId: string; capabilityKey: string; targetValueJson: string }) => void
}) {
  const [action, setAction] = useState(initialAction)
  return (
    <>
      <SceneDeviceActionEditor
        action={action}
        devices={devices}
        deviceDetailsById={deviceDetailsById}
        onChange={(updates) => {
          setAction((prev) => {
            const next = { ...prev, ...updates }
            onActionChange(next)
            return next
          })
        }}
        onRemove={() => {}}
      />
    </>
  )
}

async function chooseFromSelect(user: ReturnType<typeof setupUser>, combobox: HTMLElement, optionName: RegExp | string) {
  await user.click(combobox)
  const listbox = await screen.findByRole('listbox')
  await user.click(within(listbox).getByRole('option', { name: optionName }))
}

describe('SceneDeviceActionEditor (canonical)', () => {
  it('offers the Light device controllable canonical capabilities (and hides read-only ones)', async () => {
    const user = setupUser()
    const device = lightDevice()
    render(
      <Host
        initialAction={{ deviceId: device.id, capabilityKey: '', targetValueJson: '' }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: detail(device) }}
        onActionChange={() => {}}
      />,
    )

    const capability = screen.getByLabelText('Capability')
    await user.click(capability)
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Power' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Brightness' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Color' })).toBeInTheDocument()
    expect(within(listbox).queryByRole('option', { name: 'Battery' })).not.toBeInTheDocument()
  })

  it('selecting light.brightness shows a 0–100 number input; entering 50 writes a canonical Number action', async () => {
    const user = setupUser()
    const device = lightDevice()
    let latest: { capabilityKey: string; targetValueJson: string } = { capabilityKey: '', targetValueJson: '' }
    render(
      <Host
        initialAction={{ deviceId: device.id, capabilityKey: '', targetValueJson: '' }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: detail(device) }}
        onActionChange={(a) => { latest = a }}
      />,
    )

    await chooseFromSelect(user, screen.getByLabelText('Capability'), 'Brightness')
    expect(latest.capabilityKey).toBe('light.brightness')

    const valueInput = screen.getByRole('textbox', { name: /value/i })
    expect(screen.getByText('%')).toBeInTheDocument()
    await user.type(valueInput, '150')
    expect(screen.getByText('Must be between 0 and 100')).toBeInTheDocument()

    await user.clear(valueInput)
    await user.type(valueInput, '50')

    expect(latest.capabilityKey).toBe('light.brightness')
    expect(JSON.parse(latest.targetValueJson)).toEqual({
      key: 'light.brightness',
      kind: CapabilityKind.Number,
      numberValue: 50,
    })
  })

  it.each([['unreadable', '21.5.1'], ['out of range', '150'], ['a fraction of a whole-number step', '50,5']])(
    'blocks the scene save while the value is %s',
    async (_case, typed) => {
      const user = setupUser()
      const device = lightDevice()
      function GuardedHost() {
        const guard = useDecimalGuard()
        return (
          <DecimalGuardContext value={guard.registry}>
            <Host
              initialAction={{ deviceId: device.id, capabilityKey: '', targetValueJson: '' }}
              devices={[device]}
              deviceDetailsById={{ [device.id]: detail(device) }}
              onActionChange={() => {}}
            />
            <button type="button" disabled={guard.blocked}>
              Create scene
            </button>
          </DecimalGuardContext>
        )
      }
      render(<GuardedHost />)

      await chooseFromSelect(user, screen.getByLabelText('Capability'), 'Brightness')
      const valueInput = screen.getByRole('textbox', { name: /value/i })
      await user.type(valueInput, typed)
      await waitFor(() => expect(screen.getByRole('button', { name: 'Create scene' })).toBeDisabled())

      await user.clear(valueInput)
      await user.type(valueInput, '50')
      await waitFor(() => expect(screen.getByRole('button', { name: 'Create scene' })).toBeEnabled())
    },
  )

  it('lock.lockState renders a token Select; choosing Locked writes a canonical Enum action', async () => {
    const user = setupUser()
    const device = lockDevice()
    let latest: { capabilityKey: string; targetValueJson: string } = { capabilityKey: '', targetValueJson: '' }
    render(
      <Host
        initialAction={{ deviceId: device.id, capabilityKey: '', targetValueJson: '' }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: detail(device) }}
        onActionChange={(a) => { latest = a }}
      />,
    )

    expect(latest.capabilityKey).toBe('lock.lockState')
    const value = screen.getByLabelText('Value')
    await chooseFromSelect(user, value, 'Locked')

    expect(JSON.parse(latest.targetValueJson)).toEqual({
      key: 'lock.lockState',
      kind: CapabilityKind.Enum,
      tokenValue: 'locked',
    })
  })

  it('Toggle capability writes a canonical bool action', async () => {
    const user = setupUser()
    const device = lightDevice()
    let latest: { capabilityKey: string; targetValueJson: string } = { capabilityKey: '', targetValueJson: '' }
    render(
      <Host
        initialAction={{ deviceId: device.id, capabilityKey: 'light.isOn', targetValueJson: '' }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: detail(device) }}
        onActionChange={(a) => { latest = a }}
      />,
    )

    await chooseFromSelect(user, screen.getByLabelText('Value'), 'On')

    expect(JSON.parse(latest.targetValueJson)).toEqual({
      key: 'light.isOn',
      kind: CapabilityKind.Toggle,
      boolValue: true,
    })
  })

  it('Color capability writes a canonical sRGB action', async () => {
    const device = lightDevice()
    let latest: { capabilityKey: string; targetValueJson: string } = { capabilityKey: '', targetValueJson: '' }
    render(
      <Host
        initialAction={{ deviceId: device.id, capabilityKey: 'light.color', targetValueJson: '' }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: detail(device) }}
        onActionChange={(a) => { latest = a }}
      />,
    )

    const colorInput = document.querySelector('input[type="color"]') as HTMLInputElement
    expect(colorInput).not.toBeNull()
    const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!
    setter.call(colorInput, '#ff8000')
    colorInput.dispatchEvent(new Event('input', { bubbles: true }))

    const value = JSON.parse(latest.targetValueJson)
    expect(value.key).toBe('light.color')
    expect(value.kind).toBe(CapabilityKind.Color)
    expect(value.colorValue).toMatchObject({ red: 255, green: 128, blue: 0 })
  })

  it('pre-populates inputs from an existing canonical action when editing', async () => {
    const device = lightDevice()
    render(
      <Host
        initialAction={{
          deviceId: device.id,
          capabilityKey: 'light.brightness',
          targetValueJson: JSON.stringify({ key: 'light.brightness', kind: CapabilityKind.Number, numberValue: 42 }),
        }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: detail(device) }}
        onActionChange={() => {}}
      />,
    )

    expect(screen.getByRole('textbox', { name: /value/i })).toHaveValue('42')
  })

  it('read-only sensor.co2 (Number) and sensor.contactOpen (Toggle) are NOT offered as scene actions', async () => {
    const user = setupUser()
    const device = sensorDevice()
    render(
      <Host
        initialAction={{ deviceId: device.id, capabilityKey: '', targetValueJson: '' }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: detail(device) }}
        onActionChange={() => {}}
      />,
    )

    const capability = screen.getByLabelText('Capability')
    await user.click(capability)
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).queryByRole('option', { name: 'Co2' })).not.toBeInTheDocument()
    expect(within(listbox).queryByRole('option', { name: 'Contact open' })).not.toBeInTheDocument()
  })

  it('smokecodetector.muted (Toggle, controllable=true) IS offered as a scene action; renders On/Off; emits canonical boolValue', async () => {
    const user = setupUser()
    const device = smokeDetectorDevice()
    let latest: { capabilityKey: string; targetValueJson: string } = { capabilityKey: '', targetValueJson: '' }
    render(
      <Host
        initialAction={{ deviceId: device.id, capabilityKey: '', targetValueJson: '' }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: detail(device) }}
        onActionChange={(a) => { latest = a }}
      />,
    )

    expect(latest.capabilityKey).toBe('smokecodetector.muted')

    await chooseFromSelect(user, screen.getByLabelText('Value'), 'On')

    expect(JSON.parse(latest.targetValueJson)).toEqual({
      key: 'smokecodetector.muted',
      kind: CapabilityKind.Toggle,
      boolValue: true,
    })

    await user.click(screen.getByLabelText('Capability'))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).queryByRole('option', { name: 'Alarm state' })).not.toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Muted' })).toBeInTheDocument()
  })

  it('expands a multi-gang switch into one On/Off capability per gang (and hides the raw Channels group)', async () => {
    const user = setupUser()
    const device = switchDevice()
    render(
      <Host
        initialAction={{ deviceId: device.id, capabilityKey: '', targetValueJson: '' }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: detail(device) }}
        onActionChange={() => {}}
      />,
    )

    await user.click(screen.getByLabelText('Capability'))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Spotlights' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Counter' })).toBeInTheDocument()
    expect(within(listbox).queryByRole('option', { name: 'Channels' })).not.toBeInTheDocument()
  })

  it('choosing a gang + On writes a canonical switch.channels[i].isOn Toggle action', async () => {
    const user = setupUser()
    const device = switchDevice()
    let latest: { capabilityKey: string; targetValueJson: string } = { capabilityKey: '', targetValueJson: '' }
    render(
      <Host
        initialAction={{ deviceId: device.id, capabilityKey: '', targetValueJson: '' }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: detail(device) }}
        onActionChange={(a) => { latest = a }}
      />,
    )

    await chooseFromSelect(user, screen.getByLabelText('Capability'), 'Counter')
    expect(latest.capabilityKey).toBe('switch.channels[1].isOn')

    await chooseFromSelect(user, screen.getByLabelText('Value'), 'On')
    expect(JSON.parse(latest.targetValueJson)).toEqual({
      key: 'switch.channels[1].isOn',
      kind: CapabilityKind.Toggle,
      boolValue: true,
    })
  })

  it('pre-populates an existing per-gang switch.channels[0].isOn action (capability + value both resolve)', async () => {
    const device = switchDevice()
    render(
      <Host
        initialAction={{
          deviceId: device.id,
          capabilityKey: 'switch.channels[0].isOn',
          targetValueJson: JSON.stringify({ key: 'switch.channels[0].isOn', kind: CapabilityKind.Toggle, boolValue: true }),
        }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: detail(device) }}
        onActionChange={() => {}}
      />,
    )

    expect(screen.getByLabelText('Capability')).toHaveTextContent('Spotlights')
    expect(screen.getByLabelText('Value')).toHaveTextContent('On')
  })

  it('disambiguates gangs that share the same channel label (the real 2-gang outlet)', async () => {
    const user = setupUser()
    const device = duplicateLabelOutletDevice()
    render(
      <Host
        initialAction={{ deviceId: device.id, capabilityKey: '', targetValueJson: '' }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: detail(device) }}
        onActionChange={() => {}}
      />,
    )

    await user.click(screen.getByLabelText('Capability'))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Channel 1' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Channel 2' })).toBeInTheDocument()
  })

  it('choosing the second gang of a duplicate-label outlet writes outlet.channels[2].isOn', async () => {
    const user = setupUser()
    const device = duplicateLabelOutletDevice()
    let latest: { capabilityKey: string; targetValueJson: string } = { capabilityKey: '', targetValueJson: '' }
    render(
      <Host
        initialAction={{ deviceId: device.id, capabilityKey: '', targetValueJson: '' }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: detail(device) }}
        onActionChange={(a) => { latest = a }}
      />,
    )

    await chooseFromSelect(user, screen.getByLabelText('Capability'), 'Channel 2')
    expect(latest.capabilityKey).toBe('outlet.channels[2].isOn')

    await chooseFromSelect(user, screen.getByLabelText('Value'), 'On')
    expect(JSON.parse(latest.targetValueJson)).toEqual({
      key: 'outlet.channels[2].isOn',
      kind: CapabilityKind.Toggle,
      boolValue: true,
    })
  })

  it('does not offer stateless scene-controller buttons as scene actions', async () => {
    const user = setupUser()
    const device = sceneControllerDevice()
    render(
      <Host
        initialAction={{ deviceId: device.id, capabilityKey: '', targetValueJson: '' }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: detail(device) }}
        onActionChange={() => {}}
      />,
    )

    await user.click(screen.getByLabelText('Capability'))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).queryByRole('option', { name: 'Button 1' })).not.toBeInTheDocument()
    expect(within(listbox).queryByRole('option', { name: 'Button 2' })).not.toBeInTheDocument()
  })
})

const colourSpaceLightDescriptor = {
  deviceType: CanonicalDeviceType.Light,
  capabilities: [
    ...lightDescriptor.capabilities,
    {
      key: 'light.colorMode',
      kind: CapabilityKind.OpenEnum,
      controllable: false,
      label: 'Color mode',
      allowedTokens: ['hs', 'xy', 'color_temp'],
    },
  ],
}

function colourSpaceLightDevice(): TypedDeviceSummary {
  return {
    id: 'light-2',
    friendlyName: 'Bedroom Bulb',
    roomName: 'Bedroom',
    availabilityDescriptor: colourSpaceLightDescriptor,
  } as unknown as TypedDeviceSummary
}

function renderColourAction(
  device: TypedDeviceSummary,
  targetValueJson: string,
  onActionChange: (a: { capabilityKey: string; targetValueJson: string }) => void = () => {},
) {
  return render(
    <Host
      initialAction={{ deviceId: device.id, capabilityKey: 'light.color', targetValueJson }}
      devices={[device]}
      deviceDetailsById={{ [device.id]: detail(device) }}
      onActionChange={onActionChange}
    />,
  )
}

describe('SceneDeviceActionEditor device picker', () => {
  const twin = (id: string, deviceType: string, roomName: string | null) =>
    ({ id, friendlyName: 'Lamp', deviceType, roomName, availabilityDescriptor: lightDescriptor }) as unknown as TypedDeviceSummary

  it('lists devices with the same name as distinct options showing their type and room', async () => {
    const user = setupUser()
    const first = twin('lamp-1', 'ColorTemperatureLight', 'Kitchen')
    const second = twin('lamp-2', 'DimmableLight', null)
    render(
      <Host
        initialAction={{ deviceId: first.id, capabilityKey: '', targetValueJson: '' }}
        devices={[first, second]}
        deviceDetailsById={{ [first.id]: detail(first), [second.id]: detail(second) }}
        onActionChange={() => {}}
      />,
    )

    await user.click(screen.getByLabelText('Device'))
    const listbox = await screen.findByRole('listbox')
    const options = within(listbox).getAllByRole('option')

    expect(options).toHaveLength(2)
    expect(options[0]).toHaveTextContent('Color Temperature Light · Kitchen')
    expect(options[1]).toHaveTextContent('Dimmable Light · No room')
  })

  it('selects the device that was clicked when two share a name', async () => {
    const user = setupUser()
    const first = twin('lamp-1', 'ColorTemperatureLight', 'Kitchen')
    const second = twin('lamp-2', 'DimmableLight', 'Hall')
    const changes: { deviceId: string }[] = []
    render(
      <Host
        initialAction={{ deviceId: first.id, capabilityKey: '', targetValueJson: '' }}
        devices={[first, second]}
        deviceDetailsById={{ [first.id]: detail(first), [second.id]: detail(second) }}
        onActionChange={(next) => changes.push(next)}
      />,
    )

    await user.click(screen.getByLabelText('Device'))
    await user.click(within(await screen.findByRole('listbox')).getByRole('option', { name: /Dimmable Light · Hall/ }))

    await waitFor(() => expect(changes.at(-1)?.deviceId).toBe('lamp-2'))
  })
})

describe('SceneDeviceActionEditor colour actions', () => {
  it('offers no colour-space selector and no raw xy inputs', () => {
    renderColourAction(colourSpaceLightDevice(), '')
    expect(screen.queryByTestId('scene-color-space-selector')).toBeNull()
    expect(screen.queryByTestId('scene-color-xy-x-input')).toBeNull()
    expect(screen.queryByTestId('scene-color-xy-y-input')).toBeNull()
  })

  it('shows the picker and the hue/saturation sliders together when the device advertises hs', () => {
    renderColourAction(colourSpaceLightDevice(), '')
    expect(document.querySelector('input[type="color"]')).not.toBeNull()
    expect(screen.getByTestId('scene-color-hue-slider')).toBeInTheDocument()
    expect(screen.getByTestId('scene-color-saturation-slider')).toBeInTheDocument()
  })

  it('shows the picker alone when nothing advertises hs', () => {
    renderColourAction(lightDevice(), '')
    expect(document.querySelector('input[type="color"]')).not.toBeNull()
    expect(screen.queryByTestId('scene-color-hue-slider')).toBeNull()
  })

  it('an HS action stores model 1 with hue and saturation, and the ordinal is a NUMBER on disk', async () => {
    const user = setupUser()
    let latest: { capabilityKey: string; targetValueJson: string } = { capabilityKey: '', targetValueJson: '' }
    renderColourAction(colourSpaceLightDevice(), '', (a) => { latest = a })

    const hue = within(screen.getByTestId('scene-color-hue-slider')).getByRole('slider')
    hue.focus()
    await user.keyboard('{ArrowRight}')

    const stored = JSON.parse(latest.targetValueJson)
    expect(stored.key).toBe('light.color')
    expect(typeof stored.colorValue.model).toBe('number')
    expect(stored.colorValue.model).toBe(1)
    expect(stored.colorValue.hue).toBeGreaterThan(0)
    expect(stored.colorValue.red).toEqual(expect.any(Number))
  })

  it('the picker still stores model 0 and NO x/y', async () => {
    let latest: { capabilityKey: string; targetValueJson: string } = { capabilityKey: '', targetValueJson: '' }
    renderColourAction(colourSpaceLightDevice(), '', (a) => { latest = a })

    const colorInput = document.querySelector('input[type="color"]') as HTMLInputElement
    const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!
    setter.call(colorInput, '#ff8000')
    colorInput.dispatchEvent(new Event('input', { bubbles: true }))

    const stored = JSON.parse(latest.targetValueJson)
    expect(stored.colorValue).toEqual({ red: 255, green: 128, blue: 0, model: 0 })
  })

  it('a saved HS action seeds the sliders from its stored components', () => {
    const savedHsAction = JSON.stringify({
      key: 'light.color',
      kind: CapabilityKind.Color,
      colorValue: { red: 128, green: 255, blue: 255, model: 1, hue: 180, saturation: 50 },
    })
    renderColourAction(colourSpaceLightDevice(), savedHsAction)

    expect(within(screen.getByTestId('scene-color-hue-slider')).getByRole('slider')).toHaveValue('180')
    expect(within(screen.getByTestId('scene-color-saturation-slider')).getByRole('slider')).toHaveValue('50')
  })

  it('a saved xy action still round-trips — the contract keeps xy, only the input is gone', () => {
    const savedXyAction = JSON.stringify({
      key: 'light.color',
      kind: CapabilityKind.Color,
      colorValue: { red: 255, green: 0, blue: 0, model: 2, x: 0.64, y: 0.33 },
    })
    renderColourAction(colourSpaceLightDevice(), savedXyAction)
    expect(document.querySelector('input[type="color"]')).toHaveValue('#ff0000')
  })
  it('mixed switch: filters read-only gangs from the picker (only controllable ones offered)', async () => {
    const user = setupUser()
    const mixedSwitchDescriptor = {
      deviceType: CanonicalDeviceType.Switch,
      capabilities: [
        {
          key: 'switch.channels',
          kind: CapabilityKind.Channel,
          controllable: true,
          label: 'Channels',
          channels: [
            { number: 0, sourceId: undefined, label: 'Left', controllable: true },
            { number: 1, sourceId: undefined, label: 'Right', controllable: false },
          ],
        },
      ],
    }

    const device = switchDevice()
    render(
      <Host
        initialAction={{ deviceId: device.id, capabilityKey: '', targetValueJson: '' }}
        devices={[device]}
        deviceDetailsById={{ [device.id]: { ...detail(device), availabilityDescriptor: mixedSwitchDescriptor } }}
        onActionChange={() => {}}
      />,
    )

    const capability = screen.getByLabelText('Capability')
    await user.click(capability)
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Left' })).toBeInTheDocument()
    expect(within(listbox).queryByRole('option', { name: 'Right' })).not.toBeInTheDocument()
  })
})

describe('SceneDeviceActionEditor device picker', () => {
  function namedDevice(id: string, friendlyName: string, deviceType: string, roomName: string | null) {
    return { id, friendlyName, deviceType, roomName, availabilityDescriptor: lightDescriptor } as unknown as TypedDeviceSummary
  }

  it('lists devices sharing a friendly name as distinct options and filters to the matches', async () => {
    const user = setupUser()
    const devices = [
      namedDevice('home-1', 'home', 'Sensor', 'Kitchen'),
      namedDevice('home-2', 'home', 'Light', null),
      namedDevice('tv-1', 'tv', 'MediaPlayer', 'Lounge'),
    ]
    render(
      <Host
        initialAction={{ deviceId: '', capabilityKey: '', targetValueJson: '' }}
        devices={devices}
        deviceDetailsById={{}}
        onActionChange={() => {}}
      />,
    )

    const input = screen.getByRole('combobox', { name: 'Device' })
    await user.click(input)
    expect(within(await screen.findByRole('listbox')).getAllByRole('option')).toHaveLength(3)

    await user.type(input, 'home')
    const options = within(screen.getByRole('listbox')).getAllByRole('option')
    expect(options).toHaveLength(2)
    expect(options[0]).toHaveTextContent('Sensor · Kitchen')
    expect(options[1]).toHaveTextContent('Light · No room')
    expect(screen.queryByText(/Media Player/)).not.toBeInTheDocument()
  })
})
