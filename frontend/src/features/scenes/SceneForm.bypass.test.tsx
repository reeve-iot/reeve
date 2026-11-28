import { screen } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { render } from '../../test/render'
import { SceneForm } from './SceneForm'

const minimalDevice = {
  id: 'device-1',
  displayName: 'Test Device',
  roomId: null,
  roomName: null,
  typeName: 'light',
  isOnline: true,
  isEnabled: true,
  logicalDeviceId: null,
  capabilities: [],
}

const bypassToggle = () => screen.getByLabelText('Bypass executor permissions')

describe('SceneForm — bypass executor permissions toggle', () => {
  it('defaults the toggle off for a new scene, so it runs with the runner’s own device permissions', () => {
    render(
      <SceneForm open onClose={() => {}} onSave={() => {}} devices={[minimalDevice as never]} isSaving={false} saveError={null} />,
    )
    expect(bypassToggle()).not.toBeChecked()
    expect(screen.getByText(/each device action runs with the runner’s own device permissions/)).toBeInTheDocument()
  })

  it('passes the toggled-off value to onSave', async () => {
    const user = setupUser()
    const onSave = vi.fn()
    const scene = {
      id: '11111111-1111-4111-8111-111111111111',
      name: 'Movie',
      description: null,
      icon: null,
      color: null,
      isEnabled: true,
      bypassExecutorPermissions: true,
      lastActivatedAtUtc: null,
      actions: [
        {
          id: 'a1',
          sceneId: '11111111-1111-4111-8111-111111111111',
          deviceId: 'device-1',
          deviceFriendlyName: 'Test Device',
          capabilityKey: 'light.isOn',
          targetValueJson: '{"kind":0,"boolValue":true}',
          createdAtUtc: '2026-01-01T00:00:00Z',
        },
      ],
    }
    render(
      <SceneForm open onClose={() => {}} onSave={onSave} scene={scene as never} devices={[minimalDevice as never]} isSaving={false} saveError={null} />,
    )

    expect(bypassToggle()).toBeChecked()
    await user.click(bypassToggle())
    await user.click(screen.getByRole('button', { name: /update scene/i }))

    expect(onSave).toHaveBeenCalledWith(expect.objectContaining({ bypassExecutorPermissions: false }))
  })

  it('prefills the toggle from an existing scene', () => {
    const scene = {
      id: '11111111-1111-4111-8111-111111111111',
      name: 'Movie',
      description: null,
      icon: null,
      color: null,
      isEnabled: true,
      bypassExecutorPermissions: false,
      lastActivatedAtUtc: null,
      actions: [],
    }
    render(
      <SceneForm open onClose={() => {}} onSave={() => {}} scene={scene as never} devices={[minimalDevice as never]} isSaving={false} saveError={null} />,
    )
    expect(bypassToggle()).not.toBeChecked()
  })
})
