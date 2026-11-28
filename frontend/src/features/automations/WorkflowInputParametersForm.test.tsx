import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import { CapabilityKind } from '../../contracts/capabilityAvailability'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { testIds } from '../../test/fixtures'
import { DecimalGuardContext, useDecimalGuard } from '../../lib/decimalGuard'
import { WorkflowInputParametersForm } from './WorkflowInputParametersForm'

const workflowId = '0b6f7d3e-9f0c-4a55-8d5a-6f3f7c0d1e21'

function GuardedForm({ onChange }: { onChange: (json: string) => void }) {
  const guard = useDecimalGuard()
  return (
    <DecimalGuardContext value={guard.registry}>
      <WorkflowInputParametersForm workflowId={workflowId} inputParametersJson={null} onChange={onChange} />
    </DecimalGuardContext>
  )
}

function serveWorkflowWithPropertyParameter(type: string, isRequired = true) {
  server.use(
    http.get(`/api/workflows/${workflowId}`, () =>
      HttpResponse.json({
        id: workflowId,
        name: 'Dim on demand',
        description: null,
        hostMetadata: null,
        definitionJson: '{}',
        inputParametersJson: JSON.stringify([
          { name: 'target', displayName: 'Target', type, isRequired },
        ]),
        outputParametersJson: null,
        isEnabled: true,
        hasImportWarnings: false,
        revision: 3,
        importWarningsJson: null,
        createdByUserId: testIds.adminUser,
        createdAtUtc: '2026-03-31T18:00:00Z',
        updatedAtUtc: '2026-03-31T18:00:00Z',
      }),
    ),
  )
}

const OUTLET_ID = '88888888-8888-4888-8888-888888888888'
const LAMP_ID = '77777777-7777-4777-8777-777777777777'

function typedDevice(partial: Record<string, unknown>) {
  return {
    sourceId: 'src-1',
    availability: 'Online',
    roomId: null,
    roomName: null,
    capturedAtUtc: null,
    lastSeenAtUtc: null,
    freshness: 'Fresh',
    isControllable: true,
    unmappedProperties: [],
    effectiveAccess: { deviceId: partial.id, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    ...partial,
  }
}

const OUTLET = typedDevice({
  id: OUTLET_ID,
  deviceType: 'Outlet',
  friendlyName: 'Balcony Outlet',
  availabilityDescriptor: {
    deviceType: 'Outlet',
    capabilities: [
      {
        key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels',
        channels: [{ number: 1, sourceId: 'one', label: 'State', controllable: true }, { number: 2, sourceId: 'two', label: 'State', controllable: true }],
      },
      { key: 'outlet.power.power', kind: CapabilityKind.Number, controllable: false, label: 'Power', unit: 'watt' },
      { key: 'outlet.indicatorMode', kind: CapabilityKind.OpenEnum, controllable: true, label: 'Indicator mode', allowedTokens: ['eco'] },
    ],
  },
})
const LAMP = typedDevice({ id: LAMP_ID, deviceType: 'Light', friendlyName: 'Old Lamp' })

function serveDevices() {
  server.use(http.get('/api/devices', () => HttpResponse.json([OUTLET, LAMP])))
}

function renderForm(type: string, saved: unknown, onChange = vi.fn(), isRequired = true, removedDeviceIds?: ReadonlySet<string>) {
  serveWorkflowWithPropertyParameter(type, isRequired)
  render(
    <WorkflowInputParametersForm
      workflowId={workflowId}
      inputParametersJson={JSON.stringify(saved === undefined ? {} : { target: saved })}
      onChange={onChange}
      removedDeviceIds={removedDeviceIds}
    />,
  )
  return onChange
}

const deviceSelect = () => screen.getByRole('combobox', { name: /Target \(device\)/ })
const propertySelect = () => screen.getByRole('combobox', { name: /Target \(property\)/ })

async function openPropertySelect() {
  const user = setupUser()
  await screen.findByText('Target (device)', { selector: 'label' })
  await waitFor(() => expect(propertySelect()).not.toHaveAttribute('aria-disabled', 'true'))
  await user.click(propertySelect())
  return { user, listbox: within(await screen.findByRole('listbox')) }
}

function lastBinding(onChange: ReturnType<typeof vi.fn>) {
  return JSON.parse(onChange.mock.calls.at(-1)![0] as string).target as unknown
}

describe('WorkflowInputParametersForm — Property parameter', () => {
  it('offers only the keys whose kind gives the parameter\'s T, one per gang, and stores the binding object', async () => {
    serveDevices()
    const onChange = renderForm('Property<Boolean>', { deviceId: OUTLET_ID, key: '' })

    const { user, listbox } = await openPropertySelect()
    expect(listbox.getAllByRole('option').map((o) => o.textContent)).toEqual(['Channel 1', 'Channel 2'])

    await user.click(listbox.getByRole('option', { name: 'Channel 2' }))
    await waitFor(() => expect(lastBinding(onChange)).toEqual({ deviceId: OUTLET_ID, key: 'outlet.channels[2].isOn' }))
  })

  it('offers a read-only key to a Number parameter, since a binding names a property, not a command', async () => {
    serveDevices()
    const onChange = renderForm('Property<Number>', { deviceId: OUTLET_ID, key: '' })

    const { user, listbox } = await openPropertySelect()
    expect(listbox.getAllByRole('option').map((o) => o.textContent)).toEqual(['Power'])
    await user.click(listbox.getByRole('option', { name: 'Power' }))
    await waitFor(() => expect(lastBinding(onChange)).toEqual({ deviceId: OUTLET_ID, key: 'outlet.power.power' }))
  })

  it('restarts the pick when the device changes, and stores nothing until a property is picked', async () => {
    serveDevices()
    const onChange = renderForm('Property<String>', { deviceId: LAMP_ID, key: 'light.isOn' })
    const user = setupUser()

    await screen.findByText('Target (device)', { selector: 'label' })
    await waitFor(() => expect(deviceSelect()).not.toHaveAttribute('aria-disabled', 'true'))
    await user.click(deviceSelect())
    await user.click(await screen.findByRole('option', { name: 'Balcony Outlet' }))
    await waitFor(() => expect(propertySelect()).not.toHaveTextContent('light.isOn'))
    expect(lastBinding(onChange)).toEqual({ deviceId: LAMP_ID, key: 'light.isOn' })

    await user.click(propertySelect())
    await user.click(await screen.findByRole('option', { name: 'Indicator mode' }))
    await waitFor(() => expect(lastBinding(onChange)).toEqual({ deviceId: OUTLET_ID, key: 'outlet.indicatorMode' }))
  })

  it('unbinds an optional parameter when None is picked', async () => {
    serveDevices()
    const onChange = renderForm('Property<Boolean>', { deviceId: OUTLET_ID, key: 'outlet.channels[1].isOn' }, vi.fn(), false)
    const user = setupUser()

    await screen.findByText('Target (device)', { selector: 'label' })
    await waitFor(() => expect(deviceSelect()).not.toHaveAttribute('aria-disabled', 'true'))
    await user.click(deviceSelect())
    await user.click(await screen.findByRole('option', { name: 'None' }))
    await waitFor(() => expect(lastBinding(onChange)).toBeUndefined())
  })

  it('offers no None for a required parameter', async () => {
    serveDevices()
    renderForm('Property<Boolean>', { deviceId: OUTLET_ID, key: 'outlet.channels[1].isOn' })
    const user = setupUser()

    await screen.findByText('Target (device)', { selector: 'label' })
    await waitFor(() => expect(deviceSelect()).not.toHaveAttribute('aria-disabled', 'true'))
    await user.click(deviceSelect())
    expect(within(await screen.findByRole('listbox')).queryByRole('option', { name: 'None' })).not.toBeInTheDocument()
  })

  it.each([['a bare string', `${OUTLET_ID}:outlet.channels[1].isOn`], ['an object with a third member', { deviceId: OUTLET_ID, key: 'k', channel: 1 }]])(
    'warns that a stored binding of %s is unreadable instead of showing it blank', async (_, saved) => {
      serveDevices()
      const onChange = renderForm('Property<Boolean>', saved)

      expect(await screen.findByTestId('property-parameter-unreadable')).toBeInTheDocument()
      await waitFor(() => expect(lastBinding(onChange)).toEqual(saved))
    })

  it('keeps a saved key the device does not offer for this T, and says so', async () => {
    serveDevices()
    const onChange = renderForm('Property<Boolean>', { deviceId: OUTLET_ID, key: 'outlet.power.power' })

    expect(await screen.findByText(/not one of this device's current capabilities/i)).toBeInTheDocument()
    expect(propertySelect()).toHaveTextContent('outlet.power.power')
    await waitFor(() => expect(lastBinding(onChange)).toEqual({ deviceId: OUTLET_ID, key: 'outlet.power.power' }))
  })

  it('says a device with no descriptor declares no canonical properties', async () => {
    serveDevices()
    renderForm('Property<Boolean>', { deviceId: LAMP_ID, key: '' })

    expect(await screen.findByText('This device declares no canonical properties.')).toBeInTheDocument()
  })

  it('shows a saved binding as stored, without judging it, while the device list loads', async () => {
    server.use(http.get('/api/devices', () => new Promise(() => {})))
    renderForm('Property<Boolean>', { deviceId: OUTLET_ID, key: 'outlet.channels[2].isOn' })

    expect(await screen.findByText('Loading properties…')).toBeInTheDocument()
    expect(propertySelect()).toHaveTextContent('outlet.channels[2].isOn')
    expect(screen.queryByText(/not one of this device's current capabilities/i)).not.toBeInTheDocument()
  })

  it('says a device missing from the device list is missing, not that its saved key is foreign', async () => {
    server.use(http.get('/api/devices', () => HttpResponse.json([LAMP])))
    renderForm('Property<Boolean>', { deviceId: OUTLET_ID, key: 'outlet.channels[2].isOn' })

    expect(await screen.findByText('This device is not in the device list.')).toBeInTheDocument()
    expect(screen.queryByText(/not one of this device's current capabilities/i)).not.toBeInTheDocument()
  })

  it('says a bound device the automation reports deleted was removed', async () => {
    server.use(http.get('/api/devices', () => HttpResponse.json([LAMP])))
    renderForm('Property<Boolean>', { deviceId: OUTLET_ID, key: 'outlet.channels[2].isOn' }, vi.fn(), true, new Set([OUTLET_ID]))

    expect(await screen.findByText('Removed device. Pick a current one.')).toBeInTheDocument()
    expect(screen.queryByText('This device is not in the device list.')).not.toBeInTheDocument()
  })
})

describe('WorkflowInputParametersForm — channel parameter', () => {
  it('lists only devices of the atom\'s type and offers their gangs, storing the binding object', async () => {
    serveDevices()
    const onChange = renderForm('OutletChannel', { deviceId: OUTLET_ID, key: '' })
    const user = setupUser()

    await screen.findByText('Target (device)', { selector: 'label' })
    await waitFor(() => expect(deviceSelect()).not.toHaveAttribute('aria-disabled', 'true'))
    await user.click(deviceSelect())
    expect(within(await screen.findByRole('listbox')).getAllByRole('option').map((o) => o.textContent)).toEqual(['Balcony Outlet'])
    await user.keyboard('{Escape}')

    await waitFor(() => expect(propertySelect()).not.toHaveAttribute('aria-disabled', 'true'))
    await user.click(propertySelect())
    const listbox = within(await screen.findByRole('listbox'))
    expect(listbox.getAllByRole('option').map((o) => o.textContent)).toEqual(['Channel 1', 'Channel 2'])
    await user.click(listbox.getByRole('option', { name: 'Channel 2' }))
    await waitFor(() => expect(lastBinding(onChange)).toEqual({ deviceId: OUTLET_ID, key: 'outlet.channels[2].isOn' }))
  })
})

describe('WorkflowInputParametersForm — device subtype parameter', () => {
  const openTarget = async () => {
    const user = setupUser()
    await user.click(await screen.findByRole('combobox', { name: /Target/ }))
    return within(await screen.findByRole('listbox'))
  }

  it('lists only the devices of the subtype', async () => {
    serveDevices()
    renderForm('LightDevice', undefined)

    const listbox = await openTarget()

    await waitFor(() => expect(listbox.getByRole('option', { name: 'Old Lamp' })).toBeInTheDocument())
    expect(listbox.queryByRole('option', { name: 'Balcony Outlet' })).not.toBeInTheDocument()
  })

  it('lists the devices of another subtype for that subtype, and every device for a plain Device', async () => {
    serveDevices()
    renderForm('OutletDevice', undefined)
    const outlets = await openTarget()
    await waitFor(() => expect(outlets.getByRole('option', { name: 'Balcony Outlet' })).toBeInTheDocument())
    expect(outlets.queryByRole('option', { name: 'Old Lamp' })).not.toBeInTheDocument()
  })

  it('lists every device for a plain Device parameter', async () => {
    serveDevices()
    renderForm('Device', undefined)

    const listbox = await openTarget()

    await waitFor(() => expect(listbox.getByRole('option', { name: 'Old Lamp' })).toBeInTheDocument())
    expect(listbox.getByRole('option', { name: 'Balcony Outlet' })).toBeInTheDocument()
  })

  it('stores the picked device id as the bare id string', async () => {
    serveDevices()
    const onChange = renderForm('LightDevice?', undefined, vi.fn(), false)
    const user = setupUser()

    await user.click(await screen.findByRole('combobox', { name: /Target/ }))
    await user.click(await screen.findByRole('option', { name: 'Old Lamp' }))

    expect(lastBinding(onChange)).toBe(LAMP_ID)
  })

  it('keeps a saved device of another type visible and says it is not the subtype', async () => {
    serveDevices()
    renderForm('LightDevice', OUTLET_ID)

    expect(await screen.findByTestId('device-parameter-foreign')).toHaveTextContent('Balcony Outlet has type Outlet, but this parameter takes a LightDevice')
  })

  it('says nothing about a saved device of the subtype', async () => {
    serveDevices()
    renderForm('LightDevice', LAMP_ID)

    await screen.findByRole('combobox', { name: /Target/ })
    await waitFor(() => expect(screen.getByRole('combobox', { name: /Target/ })).toHaveTextContent('Old Lamp'))
    expect(screen.queryByTestId('device-parameter-foreign')).not.toBeInTheDocument()
  })

  it('offers None for a nullable subtype and clears the binding to null', async () => {
    serveDevices()
    const onChange = renderForm('LightDevice?', LAMP_ID, vi.fn(), false)
    const user = setupUser()

    await user.click(await screen.findByRole('combobox', { name: /Target/ }))
    await user.click(await screen.findByRole('option', { name: 'None' }))

    expect(lastBinding(onChange)).toBeNull()
  })

  it('offers None for a nullable plain Device', async () => {
    serveDevices()
    renderForm('Device?', LAMP_ID, vi.fn(), false)
    const user = setupUser()
    await user.click(await screen.findByRole('combobox', { name: /Target/ }))
    expect(await screen.findByRole('option', { name: 'None' })).toBeInTheDocument()
  })

  it('offers no None for a subtype that takes no null', async () => {
    serveDevices()
    renderForm('LightDevice', undefined)
    const user = setupUser()
    await user.click(await screen.findByRole('combobox', { name: /Target/ }))
    await screen.findByRole('option', { name: 'Old Lamp' })
    expect(screen.queryByRole('option', { name: 'None' })).not.toBeInTheDocument()
  })

  it('shows a stored id that names no listed device as an unknown device with its id, never blank', async () => {
    serveDevices()
    const gone = '99999999-9999-4999-8999-999999999999'
    renderForm('LightDevice', gone)

    await waitFor(() => expect(screen.getByRole('combobox', { name: /Target/ })).toHaveTextContent(`Unknown device ${gone}`))
  })

  it('shows a stored id the automation reports deleted as a removed device, without its id', async () => {
    serveDevices()
    const gone = '99999999-9999-4999-8999-999999999999'
    renderForm('LightDevice', gone, vi.fn(), true, new Set([gone]))

    await waitFor(() => expect(screen.getByRole('combobox', { name: /Target/ })).toHaveTextContent('Removed device'))
    expect(screen.getByRole('combobox', { name: /Target/ })).not.toHaveTextContent(gone)
  })
})

describe('WorkflowInputParametersForm — what it emits is what it shows', () => {
  function serveParameters(parameters: Array<{ name: string; displayName: string; type: string; isRequired: boolean }>) {
    serveWorkflowWithPropertyParameter('string')
    server.use(
      http.get(`/api/workflows/${workflowId}`, () =>
        HttpResponse.json({
          id: workflowId, name: 'W', description: null, hostMetadata: null, definitionJson: '{}',
          inputParametersJson: JSON.stringify(parameters), outputParametersJson: null, isEnabled: true,
          hasImportWarnings: false, revision: 3, importWarningsJson: null, createdByUserId: testIds.adminUser,
          createdAtUtc: '2026-03-31T18:00:00Z', updatedAtUtc: '2026-03-31T18:00:00Z',
        }),
      ),
    )
  }

  const lastEmitted = (onChange: ReturnType<typeof vi.fn>) => JSON.parse(onChange.mock.calls.at(-1)![0] as string) as Record<string, unknown>

  it('sends false for a required Boolean left untouched, as the switch shows off', async () => {
    serveParameters([{ name: 'armed', displayName: 'Armed', type: 'boolean', isRequired: true }])
    const onChange = vi.fn()
    render(<WorkflowInputParametersForm workflowId={workflowId} inputParametersJson={null} onChange={onChange} />)

    await screen.findByText('Armed')

    await waitFor(() => expect(lastEmitted(onChange)).toEqual({ armed: false }))
  })

  it('keeps a stored true for a Boolean it fills in', async () => {
    serveParameters([{ name: 'armed', displayName: 'Armed', type: 'boolean', isRequired: true }])
    const onChange = vi.fn()
    render(<WorkflowInputParametersForm workflowId={workflowId} inputParametersJson={'{"armed":true}'} onChange={onChange} />)

    await screen.findByText('Armed')

    expect(lastEmitted(onChange)).toEqual({ armed: true })
  })

  it('sends no key for an optional number that was typed and then cleared', async () => {
    serveParameters([{ name: 'count', displayName: 'Count', type: 'int', isRequired: false }])
    const onChange = vi.fn()
    const user = setupUser()
    render(<WorkflowInputParametersForm workflowId={workflowId} inputParametersJson={null} onChange={onChange} />)

    const field = await screen.findByRole('spinbutton', { name: /Count/ })
    await user.type(field, '7')
    await waitFor(() => expect(lastEmitted(onChange)).toEqual({ count: 7 }))
    await user.clear(field)

    await waitFor(() => expect(lastEmitted(onChange)).toEqual({}))
  })

  it('sends no key, not null, for a required number that was typed and then cleared', async () => {
    serveParameters([{ name: 'rate', displayName: 'Rate', type: 'number', isRequired: true }])
    const onChange = vi.fn()
    const user = setupUser()
    render(<GuardedForm onChange={onChange} />)

    const field = await screen.findByRole('textbox', { name: /Rate/ })
    await user.type(field, '7')
    await waitFor(() => expect(lastEmitted(onChange)).toEqual({ rate: 7 }))
    await user.clear(field)

    await waitFor(() => expect(lastEmitted(onChange)).toEqual({}))
  })

  it('sends no key for a string that was typed and then cleared', async () => {
    serveParameters([{ name: 'label', displayName: 'Label', type: 'string', isRequired: false }])
    const onChange = vi.fn()
    const user = setupUser()
    render(<WorkflowInputParametersForm workflowId={workflowId} inputParametersJson={null} onChange={onChange} />)

    const field = await screen.findByRole('textbox', { name: /Label/ })
    await user.type(field, 'x')
    await waitFor(() => expect(lastEmitted(onChange)).toEqual({ label: 'x' }))
    await user.clear(field)

    await waitFor(() => expect(lastEmitted(onChange)).toEqual({}))
  })

  describe('an optional Boolean', () => {
    const optional = [{ name: 'armed', displayName: 'Armed', type: 'boolean', isRequired: false }]

    it('shows not set and sends no key until it is chosen', async () => {
      serveParameters(optional)
      const onChange = vi.fn()
      render(<WorkflowInputParametersForm workflowId={workflowId} inputParametersJson={null} onChange={onChange} />)

      expect(await screen.findByRole('combobox', { name: /Armed/ })).toHaveTextContent('Not set')

      expect(lastEmitted(onChange)).toEqual({})
    })

    it('sends false once it is set to off, and no key again when it is set back to not set', async () => {
      serveParameters(optional)
      const onChange = vi.fn()
      const user = setupUser()
      render(<WorkflowInputParametersForm workflowId={workflowId} inputParametersJson={null} onChange={onChange} />)

      await user.click(await screen.findByRole('combobox', { name: /Armed/ }))
      await user.click(await screen.findByRole('option', { name: 'Off' }))
      await waitFor(() => expect(lastEmitted(onChange)).toEqual({ armed: false }))

      await user.click(screen.getByRole('combobox', { name: /Armed/ }))
      await user.click(await screen.findByRole('option', { name: 'Not set' }))
      await waitFor(() => expect(lastEmitted(onChange)).toEqual({}))
    })

    it('shows and sends a stored true as stored', async () => {
      serveParameters(optional)
      const onChange = vi.fn()
      render(<WorkflowInputParametersForm workflowId={workflowId} inputParametersJson={'{"armed":true}'} onChange={onChange} />)

      expect(await screen.findByRole('combobox', { name: /Armed/ })).toHaveTextContent('On')

      expect(lastEmitted(onChange)).toEqual({ armed: true })
    })

    it('shows and sends a stored false as stored', async () => {
      serveParameters(optional)
      const onChange = vi.fn()
      render(<WorkflowInputParametersForm workflowId={workflowId} inputParametersJson={'{"armed":false}'} onChange={onChange} />)

      expect(await screen.findByRole('combobox', { name: /Armed/ })).toHaveTextContent('Off')

      expect(lastEmitted(onChange)).toEqual({ armed: false })
    })
  })
})
