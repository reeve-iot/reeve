import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it } from 'vitest'
import type { DeviceCommandLogResponse } from '../../../contracts/generated/devices'
import { useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import { render } from '../../../test/render'
import { RecentCommandsList } from './RecentCommandsList'

const PAYLOAD = '[{"key":"light.isOn","kind":"Toggle","boolValue":true}]'

function command(overrides: Partial<DeviceCommandLogResponse>): DeviceCommandLogResponse {
  return {
    id: '11111111-1111-1111-1111-111111111111',
    commandName: 'light.isOn',
    status: 'Accepted',
    payloadJson: PAYLOAD,
    failureReason: null,
    createdAtUtc: '2026-10-27T09:00:00Z',
    completedAtUtc: null,
    requestedBy: null,
    ...overrides,
  }
}

function signIn(permissions: string[]) {
  useAuthStore.setState({ user: buildUser(permissions), status: 'authenticated' })
}

describe('RecentCommandsList', () => {
  beforeEach(() => signIn(['devices.view']))

  it('says what each command did, with its status, and no JSON', () => {
    render(
      <RecentCommandsList
        commands={[
          command({ id: '11111111-1111-1111-1111-111111111111' }),
          command({
            id: '22222222-2222-2222-2222-222222222222',
            commandName: 'light.brightness',
            status: 'Succeeded',
            payloadJson: '[{"key":"light.brightness","kind":"Number","numberValue":30}]',
          }),
        ]}
        capabilities={[{ key: 'light.brightness', kind: 'Number', controllable: true, label: 'Brightness', unit: 'percent' }]}
      />,
    )

    expect(screen.getByText('Light turned on')).toBeInTheDocument()
    expect(screen.getByText('Accepted')).toBeInTheDocument()
    expect(screen.getByText('Brightness set to 30 %')).toBeInTheDocument()
    expect(screen.getByText('Succeeded')).toBeInTheDocument()
    expect(screen.queryByText(/boolValue|numberValue|"key"/)).not.toBeInTheDocument()
  })

  it('appends the failure reason to the time line of a failed command', () => {
    render(<RecentCommandsList commands={[command({ status: 'Failed', failureReason: 'Device unreachable' })]} />)

    expect(screen.getByText('Failed')).toBeInTheDocument()
    expect(screen.getByText(/· Device unreachable/)).toBeInTheDocument()
  })

  it('says on the time line who sent the command, before the failure reason', () => {
    render(<RecentCommandsList commands={[command({ status: 'Failed', failureReason: 'Device unreachable', requestedBy: 'Alice' })]} />)

    expect(screen.getByText(/· by Alice · Device unreachable/)).toBeInTheDocument()
  })

  it('names nobody when the reader is not told who sent the command', () => {
    render(<RecentCommandsList commands={[command({ requestedBy: null })]} />)

    expect(screen.queryByText(/· by/)).not.toBeInTheDocument()
  })

  it('keeps the payload away from a user who cannot manage devices', () => {
    render(<RecentCommandsList commands={[command({})]} />)

    expect(screen.queryByRole('button', { name: /payload/i })).not.toBeInTheDocument()
  })

  it('lets an administrator open the payload from the row', async () => {
    signIn(['devices.view', 'devices.manage'])
    render(<RecentCommandsList commands={[command({})]} />)

    expect(screen.queryByText(/boolValue/)).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Show payload' }))

    expect(screen.getByText(/"boolValue": true/)).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Hide payload' }))
    await waitFor(() => expect(screen.queryByText(/boolValue/)).not.toBeInTheDocument())
  })

  it('offers no payload for a command that has none', () => {
    signIn(['devices.view', 'devices.manage'])
    render(<RecentCommandsList commands={[command({ payloadJson: null })]} />)

    expect(screen.queryByRole('button', { name: /payload/i })).not.toBeInTheDocument()
  })
})
