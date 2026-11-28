import { describe, it, expect, vi, afterEach } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import { findEnabled, setupUser } from '../../../../test/userEvent'
import { render } from '../../../../test/render'
import { queryClient } from '../../../../lib/queryClient'
import { apiClient } from '../../../../lib/api'
import { PortValueEditor } from './PortValueEditor'

const SCENES = [
  { id: 's1', name: 'Movie Night', description: null, icon: null, color: null, isEnabled: true, actionCount: 1, lastActivatedAtUtc: null },
  { id: 's2', name: 'Away Mode', description: null, icon: null, color: null, isEnabled: true, actionCount: 2, lastActivatedAtUtc: null },
]

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('PortValueEditor — Scene-typed port', () => {
  it('renders a scene dropdown (combobox) for a Scene-typed port, not a plain text field', async () => {
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue(SCENES as never)
    const user = setupUser()

    render(
      <PortValueEditor
        fieldName="Scene"
        label="Scene"
        rawValue={null}
        fieldType="Scene"
        onChange={() => {}}
        hasConnection={false}
      />,
    )

    const combobox = await screen.findByRole('combobox')
    expect(combobox).toBeInTheDocument()

    await user.click(await findEnabled(() => combobox))
    expect(await screen.findByRole('option', { name: 'Movie Night' })).toBeInTheDocument()
    expect(await screen.findByRole('option', { name: 'Away Mode' })).toBeInTheDocument()
  })

  it('emits the selected scene id via onChange when an option is picked', async () => {
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue(SCENES as never)

    const onChange = vi.fn()
    const user = setupUser()

    render(
      <PortValueEditor
        fieldName="Scene"
        label="Scene"
        rawValue={null}
        fieldType="Scene"
        onChange={onChange}
        hasConnection={false}
      />,
    )

    const combobox = await screen.findByRole('combobox')

    await user.click(await findEnabled(() => combobox))

    await user.click(await screen.findByRole('option', { name: 'Away Mode' }))

    await waitFor(() => {
      expect(onChange).toHaveBeenCalledWith('s2')
    })
  })
})

describe('PortValueEditor — device-typed port', () => {
  const lamp = { id: 'd1', friendlyName: 'Hall Lamp', deviceType: 'Light' }
  const wall = { id: 'd2', friendlyName: 'Wall Switch', deviceType: 'Switch' }

  const renderPort = (fieldType: string, rawValue: unknown = null) => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([lamp, wall] as never)
    render(
      <PortValueEditor fieldName="Lamp" label="Lamp" rawValue={rawValue} fieldType={fieldType as never} onChange={() => {}} hasConnection={false} />,
    )
  }

  it('lists only the devices of the subtype', async () => {
    const user = setupUser()
    renderPort('LightDevice')

    await user.click(await findEnabled(() => screen.getByRole('combobox')))

    expect(await screen.findByRole('option', { name: 'Hall Lamp' })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: 'Wall Switch' })).not.toBeInTheDocument()
  })

  it('lists every device for a plain Device', async () => {
    const user = setupUser()
    renderPort('Device')

    await user.click(await findEnabled(() => screen.getByRole('combobox')))

    expect(await screen.findByRole('option', { name: 'Hall Lamp' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Wall Switch' })).toBeInTheDocument()
  })

  it('keeps a stored device of another type listed, so the server\'s refusal of it has a device to point at', async () => {
    const user = setupUser()
    renderPort('LightDevice', 'd2')

    await user.click(await findEnabled(() => screen.getByRole('combobox')))

    expect(await screen.findByRole('option', { name: 'Wall Switch' })).toBeInTheDocument()
  })

  it('shows a stored id that names no listed device as an unknown device with its id', async () => {
    renderPort('Device', 'd-gone')

    await waitFor(() => expect(screen.getByRole('combobox')).toHaveTextContent('Unknown device d-gone'))
  })
})
