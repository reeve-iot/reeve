import { useState } from 'react'
import { screen } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { SceneDeviceActionEditor } from './SceneDeviceActionEditor'
import { CapabilityKind, CanonicalDeviceType } from '../../contracts/capabilityAvailability'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../../contracts/typedDeviceContracts'

const Rooms = ['Kuchnia', 'Salon', 'Przedpokój']

const vacuumDescriptor = {
  deviceType: CanonicalDeviceType.Vacuum,
  capabilities: [
    {
      key: 'vacuum.selectedAreas',
      kind: CapabilityKind.TokenSet,
      controllable: true,
      label: 'Selected areas',
      allowedTokens: Rooms,
    },
  ],
}

describe('SceneDeviceActionEditor — TokenSet', () => {
  it('offers one option per advertised room', () => {
    renderAction('')

    for (const room of Rooms) {
      expect(screen.getByTestId(`scene-token-${slug(room)}`)).toBeInTheDocument()
    }
  })

  it('says the selection is not chosen yet, so an untouched action is not mistaken for "the whole home"', () => {
    renderAction('')

    expect(screen.getByTestId('scene-tokenset-summary')).toHaveTextContent('Not chosen yet')
  })

  it('offers an explicit way to author "the whole home"', async () => {
    const user = setupUser()
    const onActionChange = vi.fn()
    renderAction('', onActionChange)

    await user.click(screen.getByTestId('scene-tokenset-all'))

    expect(JSON.parse(lastJson(onActionChange))).toEqual({
      key: 'vacuum.selectedAreas',
      kind: 'TokenSet',
      tokensValue: [],
    })
  })

  it('reads a stored empty set as All rather than as nothing chosen', () => {
    renderAction(JSON.stringify({ key: 'vacuum.selectedAreas', kind: 'TokenSet', tokensValue: [] }))

    expect(screen.getByTestId('scene-tokenset-summary')).toHaveTextContent('All')
  })

  it('shows a stored room the device no longer advertises, and leaves it out of the next write', async () => {
    const user = setupUser()
    const onActionChange = vi.fn()
    renderAction(
      JSON.stringify({ key: 'vacuum.selectedAreas', kind: 'TokenSet', tokensValue: ['Strych'] }),
      onActionChange,
    )

    expect(screen.getByTestId(`scene-token-${slug('Strych')}`)).toBeInTheDocument()
    expect(screen.getByTestId('scene-tokenset-stale')).toHaveTextContent('Strych')

    await user.click(screen.getByTestId('scene-token-salon'))

    expect(JSON.parse(lastJson(onActionChange)).tokensValue).toEqual(['Salon'])
  })

  it('refuses a click that would leave nothing but rooms the device no longer offers', async () => {
    const user = setupUser()
    const onActionChange = vi.fn()
    renderAction(
      JSON.stringify({ key: 'vacuum.selectedAreas', kind: 'TokenSet', tokensValue: ['Strych', 'Kuchnia'] }),
      onActionChange,
    )

    await user.click(screen.getByTestId('scene-token-kuchnia'))

    expect(onActionChange).not.toHaveBeenCalled()
  })

  it('stores the chosen rooms as a canonical TokenSet action', async () => {
    const user = setupUser()
    const onActionChange = vi.fn()
    renderAction('', onActionChange)

    await user.click(screen.getByTestId('scene-token-kuchnia'))

    expect(JSON.parse(lastJson(onActionChange))).toEqual({
      key: 'vacuum.selectedAreas',
      kind: 'TokenSet',
      tokensValue: ['Kuchnia'],
    })
  })

  it('adds to the stored set rather than replacing it', async () => {
    const user = setupUser()
    const onActionChange = vi.fn()
    renderAction(
      JSON.stringify({ key: 'vacuum.selectedAreas', kind: 'TokenSet', tokensValue: ['Kuchnia'] }),
      onActionChange,
    )

    await user.click(screen.getByTestId('scene-token-salon'))

    expect(JSON.parse(lastJson(onActionChange)).tokensValue).toEqual(['Kuchnia', 'Salon'])
  })

  it('an emptied selection is still a stored action, because it means the whole home', async () => {
    const user = setupUser()
    const onActionChange = vi.fn()
    renderAction(
      JSON.stringify({ key: 'vacuum.selectedAreas', kind: 'TokenSet', tokensValue: ['Kuchnia'] }),
      onActionChange,
    )

    await user.click(screen.getByTestId('scene-token-kuchnia'))

    expect(JSON.parse(lastJson(onActionChange)).tokensValue).toEqual([])
  })

  it('names a vacuum area the way its owner does, while the stored value stays the device\'s own', async () => {
    server.use(http.get('/api/devices/vacuum-1/area-labels', () => HttpResponse.json({ labels: { 'Area 11001': 'Nursery' } })))
    const user = setupUser()
    const onActionChange = vi.fn()
    renderAction('', onActionChange, ['Area 11001', 'Area 11002'])

    await screen.findByText('Nursery')
    expect(screen.getByText('Unnamed area 2')).toBeInTheDocument()

    await user.click(screen.getByText('Nursery'))
    expect(lastJson(onActionChange)).toContain('Area 11001')
    expect(lastJson(onActionChange)).not.toContain('Nursery')
  })
})

function slug(room: string): string {
  return room.normalize('NFD').replace(/[̀-ͯ]/g, '').toLowerCase()
}

function lastJson(onActionChange: ReturnType<typeof vi.fn>): string {
  const calls = onActionChange.mock.calls
  return (calls[calls.length - 1][0] as { targetValueJson: string }).targetValueJson
}

function renderAction(
  targetValueJson: string,
  onActionChange: (a: unknown) => void = () => {},
  rooms: string[] = Rooms,
) {
  const device = {
    id: 'vacuum-1',
    friendlyName: 'Dreame X50',
    roomName: 'Hall',
    availabilityDescriptor: {
      ...vacuumDescriptor,
      capabilities: [{ ...vacuumDescriptor.capabilities[0], allowedTokens: rooms }],
    },
  } as unknown as TypedDeviceSummary

  return render(
    <Host
      initialAction={{ deviceId: device.id, capabilityKey: 'vacuum.selectedAreas', targetValueJson }}
      devices={[device]}
      deviceDetailsById={{ 'vacuum-1': device as unknown as TypedDeviceDetail }}
      onActionChange={onActionChange}
    />,
  )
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
  onActionChange: (action: unknown) => void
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
      />
    </>
  )
}
