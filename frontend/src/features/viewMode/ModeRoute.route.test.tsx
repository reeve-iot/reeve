import { screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'

import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { buildUser } from '../../test/fixtures'
import type { ViewMode } from './viewMode'
import { resetViewModeStore, useViewModeStore } from './viewModeStore'

function seedViewMode(mode: ViewMode) {
  useViewModeStore.setState({ mode })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () =>
      HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: mode } }),
    ),
  )
}

const operator = () =>
  buildUser([
    'devices.view',
    'devices.control',
    'automations.manage',
    'integrations.manage',
    'scenes.manage',
    'geofences.view',
    'geofences.manage',
  ])

beforeAll(async () => {
  seedViewMode('basic')
  vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([] as never)
  await warmUpRoute({ path: '/app/scenes', user: operator() }, (wait) => screen.findByText('No scenes yet', {}, wait))
  vi.restoreAllMocks()
})

afterEach(() => {
  vi.restoreAllMocks()
  resetViewModeStore()
})

describe('/app/scenes dispatches on view mode', () => {
  it('serves the resident list in Basic — no authoring entry point', async () => {
    seedViewMode('basic')
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([] as never)

    await renderApp({ path: '/app/scenes', user: operator() })

    expect(await screen.findByText('No scenes yet')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /new scene/i })).not.toBeInTheDocument()
  })

  it('serves the authoring page in Advanced, unchanged', async () => {
    seedViewMode('advanced')
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([] as never)
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([] as never)

    await renderApp({ path: '/app/scenes', user: operator() })

    expect(await screen.findByRole('button', { name: /new scene/i })).toBeInTheDocument()
  })
})

describe('/app/geofences dispatches on view mode', () => {
  it('serves the read-only Map in Basic', async () => {
    seedViewMode('basic')
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue([] as never)
    vi.spyOn(apiClient.locations, 'getUsersLatest').mockResolvedValue([] as never)

    await renderApp({ path: '/app/geofences', user: operator() })

    expect(await screen.findByRole('heading', { level: 1, name: 'Map' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /new geofence/i })).not.toBeInTheDocument()
  })

  it('serves the geofence editor in Advanced, unchanged', async () => {
    seedViewMode('advanced')
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue([] as never)

    await renderApp({ path: '/app/geofences', user: operator() })

    expect(await screen.findByRole('heading', { level: 1, name: /geofences/i })).toBeInTheDocument()
    expect(await screen.findByText(/click the map to place/i)).toBeInTheDocument()
  })

  it('announces ONE page name in Basic, and it is Map', async () => {
    seedViewMode('basic')
    vi.spyOn(apiClient.geofences, 'list').mockResolvedValue([] as never)
    vi.spyOn(apiClient.locations, 'getUsersLatest').mockResolvedValue([] as never)

    await renderApp({ path: '/app/geofences', user: operator() })
    await screen.findByRole('heading', { level: 1, name: 'Map' })

    const headings = screen.getAllByRole('heading', { level: 1 }).map((h) => h.textContent)
    expect(headings, 'a second level-1 heading, or one naming the Advanced surface').toEqual(['Map'])
  })
})

describe('/app/automations dispatches on view mode', () => {
  it('serves the resident list in Basic — no authoring, no folders, no tabs', async () => {
    seedViewMode('basic')
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([] as never)

    await renderApp({ path: '/app/automations', user: operator() })

    expect(await screen.findByText('No automations yet')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /new automation/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /new folder/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('tab')).not.toBeInTheDocument()
  })

  it('serves the authoring page in Advanced, unchanged', async () => {
    seedViewMode('advanced')
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([] as never)
    vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue([] as never)

    await renderApp({ path: '/app/automations', user: operator() })

    expect(await screen.findByRole('button', { name: /new automation/i })).toBeInTheDocument()
  })

  it.each(['/app/automations/new', '/app/automations/11111111-1111-4111-8111-111111111111'])(
    'redirects the authoring deep link %s back to the list in Basic',
    async (path) => {
      seedViewMode('basic')
      vi.spyOn(apiClient.automations, 'list').mockResolvedValue([] as never)

      await renderApp({ path, user: operator() })

      expect(await screen.findByText('No automations yet')).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: /new automation/i })).not.toBeInTheDocument()
    },
  )
})
