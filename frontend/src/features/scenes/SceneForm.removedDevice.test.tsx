import { screen, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { render } from '../../test/render'
import { SceneForm } from './SceneForm'

const SCENE_ID = '11111111-1111-4111-8111-111111111111'
const REMOVED_DEVICE_ID = '22222222-2222-4222-8222-222222222222'

const removedAction = {
  id: 'a-removed',
  sceneId: SCENE_ID,
  deviceId: REMOVED_DEVICE_ID,
  deviceFriendlyName: null,
  capabilityKey: 'light.isOn',
  targetValueJson: '{"kind":"Toggle","key":"light.isOn","boolValue":true}',
  createdAtUtc: '2026-01-01T00:00:00Z',
  deviceMissing: true,
}

function sceneWith(actions: unknown[]) {
  return {
    id: SCENE_ID,
    name: 'Movie',
    description: null,
    icon: null,
    color: null,
    isEnabled: true,
    bypassExecutorPermissions: true,
    lastActivatedAtUtc: null,
    modelFindingCount: 0,
    modelWarningCount: 0,
    actions,
  }
}

function renderForm(onSave = vi.fn()) {
  render(
    <SceneForm open onClose={() => {}} onSave={onSave} scene={sceneWith([removedAction]) as never} devices={[]} isSaving={false} saveError={null} />,
  )
  return onSave
}

describe('SceneForm — action on a removed device', () => {
  it('names the device as removed instead of an empty picker', () => {
    renderForm()

    const row = screen.getByTestId('scene-action-device-removed')
    expect(within(row).getByText('Removed device')).toBeInTheDocument()
    expect(within(row).getByText(/skipped when the scene runs/)).toBeInTheDocument()
    expect(screen.queryByLabelText('Device')).not.toBeInTheDocument()
  })

  it('keeps the action when the scene is saved unchanged', async () => {
    const user = setupUser()
    const onSave = renderForm()

    await user.click(screen.getByRole('button', { name: /update scene/i }))

    expect(onSave).toHaveBeenCalledWith(expect.objectContaining({
      actions: [expect.objectContaining({ deviceId: REMOVED_DEVICE_ID, capabilityKey: 'light.isOn' })],
    }))
  })

  it('removes the action on request', async () => {
    const user = setupUser()
    renderForm()

    await user.click(screen.getByRole('button', { name: 'Remove action' }))

    expect(screen.queryByTestId('scene-action-device-removed')).not.toBeInTheDocument()
    expect(screen.getByText(/No actions added/)).toBeInTheDocument()
  })
})
