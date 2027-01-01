import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { beforeEach, describe, it, expect, vi } from 'vitest'
import { render } from '../../../test/render'
import { buildUser, testIds } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import { apiClient } from '../../../lib/api'
import type { SceneWidget as SceneWidgetType } from '../types'
import { SceneWidget } from './SceneWidget'

describe('SceneWidget', () => {
  beforeEach(() => {
    useAuthStore.setState({ user: buildUser(['scenes.control']), status: 'authenticated' })
  })

  const widget: SceneWidgetType = {
    id: 'test-widget',
    type: 'scene',
    label: null,
    sceneId: testIds.sceneRelax,
  }

  it('renders scene name as button', async () => {
    render(<SceneWidget widget={widget} />)

    expect(await screen.findByRole('button', { name: /Relax/i })).toBeInTheDocument()
  })

  it('draws nothing for a viewer who may not run scenes, and does not ask the server', async () => {
    useAuthStore.setState({ user: buildUser(['devices.view', 'devices.control']), status: 'authenticated' })
    const listSpy = vi.spyOn(apiClient.scenes, 'list')
    const { container } = render(<SceneWidget widget={widget} />)

    expect(container).toBeEmptyDOMElement()
    expect(listSpy).not.toHaveBeenCalled()
  })

  it('shows loading state initially', () => {
    render(<SceneWidget widget={widget} />)

    expect(screen.getByRole('progressbar')).toBeInTheDocument()
  })

  it('shows error when scene not found', async () => {
    const invalidWidget: SceneWidgetType = {
      ...widget,
      sceneId: 'nonexistent-scene-id',
    }

    render(<SceneWidget widget={invalidWidget} />)

    expect(await screen.findByText(/Scene not found/i)).toBeInTheDocument()
    expect(screen.getByText('ID: nonexistent-scene-id')).toBeInTheDocument()
  })

  it('says the scene was not found when the scenes cannot be read', async () => {
    vi.spyOn(apiClient.scenes, 'list').mockRejectedValue(new Error('unreachable'))

    render(<SceneWidget widget={widget} />)

    expect(await screen.findByText(/Scene not found/i)).toBeInTheDocument()
  })

  it('spins in a locked button while the scene is activated', async () => {
    vi.spyOn(apiClient.scenes, 'activate').mockReturnValue(new Promise(() => {}))
    render(<SceneWidget widget={widget} />)
    const button = await screen.findByRole('button', { name: /Relax/i })

    await setupUser().click(button)

    await waitFor(() => expect(button).toBeDisabled())
    expect(within(button).getByRole('progressbar')).toBeInTheDocument()
    expect(button).not.toHaveTextContent('Relax')
  })

  it('reports a second failure after the first was dismissed', async () => {
    vi.spyOn(apiClient.scenes, 'activate')
      .mockRejectedValueOnce(new Error('first'))
      .mockRejectedValueOnce(new Error('second'))
    const user = setupUser()
    render(<SceneWidget widget={widget} />)
    const button = await screen.findByRole('button', { name: /Relax/i })

    await user.click(button)
    expect(await screen.findByText('Failed to activate scene: first')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /close/i }))
    await user.click(button)

    expect(await screen.findByText('Failed to activate scene: second')).toBeInTheDocument()
  })

  it('calls activate when button clicked', async () => {
    const activateSpy = vi.spyOn(apiClient.scenes, 'activate').mockResolvedValue({
      dispatchedActionCount: 2,
      skippedActions: [],
    })
    const user = setupUser()
    render(<SceneWidget widget={widget} />)

    const button = await screen.findByRole('button', { name: /Relax/i })
    await user.click(button)

    expect(activateSpy).toHaveBeenCalledWith(testIds.sceneRelax)
  })

  it('shows success snackbar when scene activates with no skipped actions', async () => {
    vi.spyOn(apiClient.scenes, 'activate').mockResolvedValue({
      dispatchedActionCount: 2,
      skippedActions: [],
    })
    const user = setupUser()
    render(<SceneWidget widget={widget} />)

    const button = await screen.findByRole('button', { name: /Relax/i })
    await user.click(button)

    expect(await screen.findByText('Scene activated successfully')).toBeInTheDocument()
  })

  it('shows warning snackbar when scene activates with skipped actions', async () => {
    vi.spyOn(apiClient.scenes, 'activate').mockResolvedValue({
      dispatchedActionCount: 1,
      skippedActions: [
        { deviceId: 'dev-1', capabilityKey: 'onOff', reason: 'DeviceUnavailable', detail: null },
        { deviceId: 'dev-2', capabilityKey: 'brightness', reason: 'ValidationFailed', detail: 'out of range' },
      ],
    })
    const user = setupUser()
    render(<SceneWidget widget={widget} />)

    const button = await screen.findByRole('button', { name: /Relax/i })
    await user.click(button)

    expect(await screen.findByText(/Scene partly activated — 2 of 3 actions skipped/)).toBeInTheDocument()
  })

  it('shows warning snackbar with singular wording for a single skipped action', async () => {
    vi.spyOn(apiClient.scenes, 'activate').mockResolvedValue({
      dispatchedActionCount: 2,
      skippedActions: [
        { deviceId: 'dev-1', capabilityKey: 'onOff', reason: 'DeviceUnavailable', detail: null },
      ],
    })
    const user = setupUser()
    render(<SceneWidget widget={widget} />)

    const button = await screen.findByRole('button', { name: /Relax/i })
    await user.click(button)

    expect(await screen.findByText(/Scene partly activated — 1 of 3 actions skipped/)).toBeInTheDocument()
  })

  it('does not call the scene activated when no action reached its device', async () => {
    vi.spyOn(apiClient.scenes, 'activate').mockResolvedValue({
      dispatchedActionCount: 0,
      skippedActions: [
        { deviceId: 'dev-1', capabilityKey: 'light.isOn', reason: 'CommandFailed', detail: 'not delivered (outcome=NoSession)' },
        { deviceId: 'dev-2', capabilityKey: 'light.isOn', reason: 'DeviceOffline', detail: 'The device is offline.' },
      ],
    })
    const user = setupUser()
    render(<SceneWidget widget={widget} />)

    await user.click(await screen.findByRole('button', { name: /Relax/i }))

    expect(await screen.findByText('Scene not activated — all 2 actions skipped (1 not carried out, 1 offline)')).toBeInTheDocument()
    expect(screen.queryByText(/Scene activated/)).not.toBeInTheDocument()
  })

  it('shows error snackbar when activation fails', async () => {
    vi.spyOn(apiClient.scenes, 'activate').mockRejectedValue(new Error('Network error'))
    const user = setupUser()
    render(<SceneWidget widget={widget} />)

    const button = await screen.findByRole('button', { name: /Relax/i })
    await user.click(button)

    expect(await screen.findByText(/Failed to activate scene: Network error/i)).toBeInTheDocument()
  })
})
