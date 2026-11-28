import { screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { render } from '../../test/render'
import { SceneForm } from './SceneForm'
import { ApiError } from '../../lib/http'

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

describe('SceneForm 409 error display', () => {
  it('shows no error when saveError is null', () => {
    render(
      <SceneForm
        open={true}
        onClose={() => {}}
        onSave={() => {}}
        devices={[minimalDevice as never]}
        isSaving={false}
        saveError={null}
      />,
    )
    expect(screen.queryByTestId('scene-save-error')).not.toBeInTheDocument()
  })

  it('renders the error message inline when saveError is provided', () => {
    const error = new ApiError('A scene with that name already exists.', 409)
    render(
      <SceneForm
        open={true}
        onClose={() => {}}
        onSave={() => {}}
        devices={[minimalDevice as never]}
        isSaving={false}
        saveError={error}
      />,
    )
    const alert = screen.getByTestId('scene-save-error')
    expect(alert).toBeInTheDocument()
    expect(alert).toHaveTextContent('A scene with that name already exists.')
  })

  it('renders a generic ApiError message inline', () => {
    const error = new ApiError('Something went wrong', 500)
    render(
      <SceneForm
        open={true}
        onClose={() => {}}
        onSave={() => {}}
        devices={[minimalDevice as never]}
        isSaving={false}
        saveError={error}
      />,
    )
    expect(screen.getByTestId('scene-save-error')).toHaveTextContent('Something went wrong')
  })
})
