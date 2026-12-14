import { screen, waitFor, within } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { setupUser } from '../../test/userEvent'
import { render } from '../../test/render'
import { DecimalGuardHost } from '../../test/decimalGuardHost'
import { SceneDeviceActionEditor } from './SceneDeviceActionEditor'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../../contracts/typedDeviceContracts'

function namedDevice(id: string, friendlyName: string, deviceType: string, roomName: string): TypedDeviceSummary {
  return { id, friendlyName, roomName, deviceType } as unknown as TypedDeviceSummary
}

describe('SceneDeviceActionEditor device picker', () => {
  it('lists same-named devices once each, filters to matches and selects by id', async () => {
    const user = setupUser()
    const onChange = vi.fn()
    const devices = [
      namedDevice('a', 'home', 'Light', 'Kitchen'),
      namedDevice('b', 'home', 'Sensor', 'Kitchen'),
      namedDevice('c', 'home', 'Outlet', 'Hall'),
      namedDevice('d', 'sensors', 'Sensor', 'Hall'),
    ]

    render(
      <DecimalGuardHost>
        <SceneDeviceActionEditor
          action={{ deviceId: '', capabilityKey: '', targetValueJson: '' }}
          devices={devices}
          deviceDetailsById={Object.fromEntries(devices.map((d) => [d.id, d as unknown as TypedDeviceDetail]))}
          onChange={onChange}
          onRemove={() => {}}
        />
      </DecimalGuardHost>,
    )

    const input = screen.getByRole('combobox', { name: 'Device' })
    await user.click(input)
    await user.type(input, 'home')

    const listbox = await screen.findByRole('listbox')
    await waitFor(() => expect(within(listbox).getAllByRole('option')).toHaveLength(3))
    expect(within(listbox).queryByRole('option', { name: /sensors/ })).not.toBeInTheDocument()
    expect(within(listbox).getAllByRole('option', { name: /Sensor · Kitchen/ })).toHaveLength(1)

    await user.click(within(listbox).getByRole('option', { name: /Outlet · Hall/ }))

    expect(onChange).toHaveBeenCalledWith(expect.objectContaining({ deviceId: 'c' }))
  })
})
