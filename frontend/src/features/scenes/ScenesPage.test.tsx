import { act, screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest'
import userEvent from '@testing-library/user-event'
import { renderApp, renderWithDataRouter, warmUpRoute } from '../../test/render'
import type { CurrentUser } from '../../contracts/generated/identity'
import { useAuthStore } from '../auth/authStore'
import { ScenesPage } from './ScenesPage'
import { buildUser } from '../../test/fixtures'
import { server } from '../../test/server'
import { queryClient } from '../../lib/queryClient'
import { relayDeviceModelFindingsChanged } from '../../lib/deviceFindingsEvents'
import { findingEditorRoute } from '../alerts/findingLinks'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'

function seedAdvanced() {
  useViewModeStore.setState({ mode: 'advanced' })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () =>
      HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } }),
    ),
  )
}

beforeEach(() => {
  seedAdvanced()
})

afterEach(() => {
  resetViewModeStore()
})

beforeAll(async () => {
  server.use(
    http.get('/api/scenes', () => HttpResponse.json([mockScene])),
    http.get('/api/devices', () => HttpResponse.json([])),
  )
  await warmUpRoute({ path: '/app/scenes' }, (wait) => screen.findByText('Good Morning', {}, wait))
})

const sceneId = '11111111-1111-4111-8111-111111111111'

const mockScene = {
  id: sceneId,
  name: 'Good Morning',
  description: 'Turn on all lights',
  icon: null,
  color: null,
  isEnabled: true,
  actionCount: 2,
  lastActivatedAtUtc: null,
  createdAtUtc: '2026-01-01T00:00:00Z',
  updatedAtUtc: '2026-01-01T00:00:00Z',
}

describe('ScenesPage', () => {
  it('renders Scenes heading', async () => {
    server.use(
      http.get('/api/scenes', () => HttpResponse.json([])),
      http.get('/api/devices', () => HttpResponse.json([])),
    )

    await renderApp({ path: '/app/scenes' })
    expect(await screen.findByRole('heading', { level: 1, name: 'Scenes' })).toBeInTheDocument()
  })

  it('renders empty state when no scenes exist', async () => {
    server.use(
      http.get('/api/scenes', () => HttpResponse.json([])),
      http.get('/api/devices', () => HttpResponse.json([])),
    )

    await renderApp({ path: '/app/scenes' })

    expect(await screen.findByText('No scenes yet')).toBeInTheDocument()
  })

  it('renders scenes list when scenes exist', async () => {
    server.use(
      http.get('/api/scenes', () => HttpResponse.json([mockScene])),
      http.get('/api/devices', () => HttpResponse.json([])),
    )

    await renderApp({ path: '/app/scenes' })

    expect(await screen.findByText('Good Morning')).toBeInTheDocument()
  })

  it('renders New scene button', async () => {
    server.use(
      http.get('/api/scenes', () => HttpResponse.json([])),
      http.get('/api/devices', () => HttpResponse.json([])),
    )

    await renderApp({ path: '/app/scenes' })

    expect(await screen.findByRole('button', { name: /new scene/i })).toBeInTheDocument()
  })

  it('still deletes a scene when what uses it cannot be read', async () => {
    const deleted: string[] = []
    server.use(
      http.get('/api/scenes', () => HttpResponse.json([mockScene])),
      http.get('/api/devices', () => HttpResponse.json([])),
      http.get('/api/scenes/:id/dependents', () => new HttpResponse(null, { status: 500 })),
      http.delete('/api/scenes/:id', ({ params }) => {
        deleted.push(String(params.id))
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const user = userEvent.setup()
    await renderApp({ path: '/app/scenes' })
    await user.click(await screen.findByRole('button', { name: 'Delete Good Morning' }))
    const dialog = await screen.findByRole('dialog', { name: 'Delete scene' })

    expect(await within(dialog).findByText('What uses this could not be checked.')).toBeInTheDocument()
    await user.click(within(dialog).getByRole('button', { name: 'Delete' }))

    await waitFor(() => expect(deleted).toHaveLength(1))
  })

  describe('permissions', () => {
    const RUNNER = buildUser(['rooms.view', 'devices.view', 'devices.control', 'scenes.control'], ['Family Member'])

    function renderPage(user: CurrentUser, path = '/app/scenes') {
      useAuthStore.setState({ user, status: 'authenticated' })
      return renderWithDataRouter(<ScenesPage />, { path })
    }

    it('lets a scenes.control holder run and preview a scene but offers no authoring control', async () => {
      server.use(
        http.get('/api/scenes', () => HttpResponse.json([mockScene])),
        http.get('/api/devices', () => HttpResponse.json([])),
      )

      renderPage(RUNNER)

      expect(await screen.findByRole('button', { name: 'Activate Good Morning' })).toBeInTheDocument()
      expect(screen.getByRole('button', { name: 'Preview Good Morning' })).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: /new scene/i })).not.toBeInTheDocument()
      expect(screen.queryByRole('button', { name: 'Edit Good Morning' })).not.toBeInTheDocument()
      expect(screen.queryByRole('button', { name: 'Delete Good Morning' })).not.toBeInTheDocument()
      expect(screen.queryByRole('switch', { name: /(enable|disable) scene good morning/i })).not.toBeInTheDocument()
    })

    it('shows the activation outcome inside the activated scene\'s card', async () => {
      server.use(
        http.get('/api/scenes', () => HttpResponse.json([mockScene])),
        http.get('/api/devices', () => HttpResponse.json([])),
        http.post('/api/scenes/:id/activate', () => HttpResponse.json({ dispatchedActionCount: 1, skippedActions: [] })),
      )

      renderPage(RUNNER)

      await userEvent.click(await screen.findByRole('button', { name: 'Activate Good Morning' }))

      const status = await screen.findByTestId('scene-activation-status')
      expect(status).toHaveTextContent(/scene activated/i)
      const card = screen.getByRole('button', { name: 'Activate Good Morning' }).closest('.MuiCard-root')
      expect(card).not.toBeNull()
      expect(card).toContainElement(status)
    })

    it('offers no way to create a first scene to a scenes.control holder', async () => {
      server.use(
        http.get('/api/scenes', () => HttpResponse.json([])),
        http.get('/api/devices', () => HttpResponse.json([])),
      )

      renderPage(RUNNER)

      expect(await screen.findByText('No scenes yet')).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: /create your first scene/i })).not.toBeInTheDocument()
      expect(screen.queryByRole('button', { name: /new scene/i })).not.toBeInTheDocument()
    })

    it('does not open the editor from a finding link for a user who cannot manage scenes', async () => {
      server.use(
        http.get('/api/scenes', () => HttpResponse.json([mockScene])),
        http.get('/api/devices', () => HttpResponse.json([])),
      )

      renderPage(RUNNER, findingEditorRoute({ objectType: 'scene', objectId: sceneId }))

      await screen.findByText('Good Morning')
      expect(screen.queryByText('Edit scene')).not.toBeInTheDocument()
    })

    it('shows every authoring control to a scenes.manage holder', async () => {
      server.use(
        http.get('/api/scenes', () => HttpResponse.json([mockScene])),
        http.get('/api/devices', () => HttpResponse.json([])),
      )

      renderPage(buildUser(['devices.view', 'devices.control', 'scenes.manage'], ['Power User']))

      expect(await screen.findByRole('button', { name: 'Edit Good Morning' })).toBeInTheDocument()
      expect(screen.getByRole('button', { name: /new scene/i })).toBeInTheDocument()
      expect(screen.getByRole('button', { name: 'Delete Good Morning' })).toBeInTheDocument()
      expect(screen.getByRole('switch', { name: /(enable|disable) scene good morning/i })).toBeInTheDocument()
    })
  })

  describe('device-model findings', () => {
    const deviceId = '99999999-9999-4999-8999-999999999999'
    const finding = {
      id: '12121212-1212-4121-8121-121212121212', deviceId, objectType: 'scene', objectId: sceneId, reference: 'action:1',
      code: 'device.channel.missing', message: 'Channel 2 no longer exists', severity: 'Error', modelEventId: null,
      createdAtUtc: '2026-04-09T10:00:00Z', clearedAtUtc: null,
    }

    it('badges a scene from its list row, drops the badge when a push finds none, and never queries findings per card', async () => {
      let counts = { modelFindingCount: 1, modelWarningCount: 2 }
      let findingRequests = 0
      server.use(
        http.get('/api/scenes', () => HttpResponse.json([{ ...mockScene, ...counts }])),
        http.get('/api/devices', () => HttpResponse.json([])),
        http.get('/api/model-findings', () => { findingRequests += 1; return HttpResponse.json([finding]) }),
      )

      await renderApp({ path: '/app/scenes' })

      expect(await screen.findByText('Device model: 1 error, 2 warnings')).toBeInTheDocument()

      counts = { modelFindingCount: 0, modelWarningCount: 0 }
      act(() => relayDeviceModelFindingsChanged({ deviceId, objects: [{ objectType: 'scene', objectId: sceneId }] }))

      await waitFor(() => expect(screen.queryByTestId('model-finding-badge')).not.toBeInTheDocument())
      expect(findingRequests).toBe(0)
    })

    it('badges a warning-only scene', async () => {
      server.use(
        http.get('/api/scenes', () => HttpResponse.json([{ ...mockScene, modelWarningCount: 1 }])),
        http.get('/api/devices', () => HttpResponse.json([])),
      )

      await renderApp({ path: '/app/scenes' })

      expect(await screen.findByText('Device model: 1 warning')).toBeInTheDocument()
    })

    it('lists a warning-only scene\'s findings in its edit form', async () => {
      server.use(
        http.get('/api/scenes', () => HttpResponse.json([{ ...mockScene, modelWarningCount: 1 }])),
        http.get('/api/scenes/:id', () => HttpResponse.json({ ...mockScene, bypassExecutorPermissions: true, createdAtUtc: '2026-01-01T00:00:00Z',
          updatedAtUtc: '2026-01-01T00:00:00Z', actions: [], modelFindingCount: 0, modelWarningCount: 1 })),
        http.get('/api/devices', () => HttpResponse.json([])),
        http.get('/api/model-findings', () => HttpResponse.json([{ ...finding, severity: 'Warning', message: 'Channel 2 is unconfirmed' }])),
      )

      await renderApp({ path: '/app/scenes' })
      await userEvent.click(await screen.findByRole('button', { name: 'Edit Good Morning' }))

      expect(await screen.findByText('Channel 2 is unconfirmed')).toBeInTheDocument()
    })

    it('opens the scene editor from a finding link and names the scene and the device in the entry', async () => {
      server.use(
        http.get('/api/scenes', () => HttpResponse.json([{ ...mockScene, modelFindingCount: 1 }])),
        http.get('/api/scenes/:id', () => HttpResponse.json({ ...mockScene, bypassExecutorPermissions: true, createdAtUtc: '2026-01-01T00:00:00Z',
          updatedAtUtc: '2026-01-01T00:00:00Z', actions: [], modelFindingCount: 1, modelWarningCount: 0 })),
        http.get('/api/devices', () => HttpResponse.json([])),
        http.get('/api/model-findings', () => HttpResponse.json([{
          ...finding, objectName: 'Good Morning', message: "Channel 2 (Lamp) of device 'Hall' is no longer declared.",
        }])),
      )

      await renderApp({ path: findingEditorRoute({ objectType: 'scene', objectId: sceneId }) })

      expect(await screen.findByText('Edit scene')).toBeInTheDocument()
      expect(await screen.findByText(/Channel 2 \(Lamp\) of device 'Hall' is no longer declared/)).toBeInTheDocument()
      const findings = screen.getByRole('region', { name: 'Model findings' })
      expect(within(findings).getByText('Good Morning')).toBeInTheDocument()
      expect(within(findings).queryByRole('link')).not.toBeInTheDocument()
    })

    it('says Edit Scene while the scene loads, and says so when it cannot be loaded', async () => {
      server.use(
        http.get('/api/scenes', () => HttpResponse.json([mockScene])),
        http.get('/api/scenes/:id', () => new HttpResponse(null, { status: 500 })),
        http.get('/api/devices', () => HttpResponse.json([])),
      )

      await renderApp({ path: findingEditorRoute({ objectType: 'scene', objectId: sceneId }) })

      expect(await screen.findByText('Edit scene')).toBeInTheDocument()
      expect(await screen.findByText('The scene could not be loaded.')).toBeInTheDocument()
      expect(screen.queryByText('Create scene')).not.toBeInTheDocument()
    })

    it('drops ?edit when the editor is closed, so a reload does not open it again', async () => {
      server.use(
        http.get('/api/scenes', () => HttpResponse.json([mockScene])),
        http.get('/api/scenes/:id', () => HttpResponse.json({ ...mockScene, bypassExecutorPermissions: true, createdAtUtc: '2026-01-01T00:00:00Z',
          updatedAtUtc: '2026-01-01T00:00:00Z', actions: [], modelFindingCount: 0, modelWarningCount: 0 })),
        http.get('/api/devices', () => HttpResponse.json([])),
      )
      const { router } = await renderApp({ path: findingEditorRoute({ objectType: 'scene', objectId: sceneId }) })
      await screen.findByText('Edit scene')

      await userEvent.click(screen.getByRole('button', { name: 'Cancel' }))

      await waitFor(() => expect(router.state.location.search).toBe(''))
      expect(screen.queryByText('Edit scene')).not.toBeInTheDocument()
    })

    it('neither requests nor shows findings for a user without devices.view', async () => {
      let findingRequests = 0
      server.use(
        http.get('/api/scenes', () => HttpResponse.json([mockScene])),
        http.get('/api/scenes/:id', () => HttpResponse.json({ ...mockScene, bypassExecutorPermissions: true, createdAtUtc: '2026-01-01T00:00:00Z',
          updatedAtUtc: '2026-01-01T00:00:00Z', actions: [], modelFindingCount: 1, modelWarningCount: 0 })),
        http.get('/api/devices', () => HttpResponse.json([])),
        http.get('/api/model-findings', () => { findingRequests += 1; return HttpResponse.json([], { status: 403 }) }),
      )

      await renderApp({ path: '/app/scenes', user: buildUser(['devices.control', 'scenes.manage', 'automations.manage']) })
      await userEvent.click(await screen.findByRole('button', { name: 'Edit Good Morning' }))
      await screen.findByLabelText(/name/i)

      expect(screen.queryByLabelText('Model findings')).not.toBeInTheDocument()
      expect(screen.queryByText('Findings could not be loaded.')).not.toBeInTheDocument()
      expect(findingRequests).toBe(0)
    })

    it('shows no badge for a scene without findings', async () => {
      server.use(
        http.get('/api/scenes', () => HttpResponse.json([mockScene])),
        http.get('/api/devices', () => HttpResponse.json([])),
      )

      await renderApp({ path: '/app/scenes' })

      await screen.findByText('Good Morning')
      expect(screen.queryByTestId('model-finding-badge')).not.toBeInTheDocument()
    })
  })
})
