import { act, cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { renderApp, renderWithDataRouter, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { buildUser, testIds } from '../../test/fixtures'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { changesFrom } from '../../test/changes'
import { useAuthStore } from '../auth/authStore'
import { navigationGroups } from '../layout/navConfig'
import type { ViewMode } from '../viewMode/viewMode'
import { useViewModeStore, viewModeGuards } from '../viewMode/viewModeStore'
import { runModeSwitchGuards, resetModeSwitchGuards } from '../viewMode/modeSwitchGuard'
import { useDashboardStore } from './store/dashboardStore'
import { DashboardPage } from './DashboardPage'
import { RESIZE_HANDLE_TESTID } from './components/ResizeHandle'
import { DASHBOARD_TAB_BAR_TESTID } from './components/DashboardTabBar'

describe('DashboardPage', () => {
  beforeAll(async () => {
    server.use(
      http.get('/api/dashboards/tabs', () => HttpResponse.json([])),
      http.get('/api/dashboards/personal', () => HttpResponse.json([])),
      http.get('/api/dashboards/shared', () => HttpResponse.json([])),
    )
    await warmUpRoute({ path: '/app/dashboard' }, (wait) => screen.findByText(/you don't have any dashboards yet/i, {}, wait))
  })

  it('renders empty state when no tabs exist', async () => {
    server.use(
      http.get('/api/dashboards/tabs', () => HttpResponse.json([])),
      http.get('/api/dashboards/personal', () => HttpResponse.json([])),
      http.get('/api/dashboards/shared', () => HttpResponse.json([])),
    )

    await renderApp({ path: '/app/dashboard' })

    expect(await screen.findByText(/you don't have any dashboards yet/i)).toBeInTheDocument()
    expect(screen.getByText('Browse the shared dashboards to pin one.')).toBeInTheDocument()
    expect(screen.queryByText(/click the "\+" button/i)).not.toBeInTheDocument()
  })

  it('asks nothing about shared dashboards of a user who may not view them', async () => {
    let sharedReads = 0
    server.use(
      http.get('/api/dashboards/tabs', () => HttpResponse.json([])),
      http.get('/api/dashboards/personal', () => HttpResponse.json([])),
      http.get('/api/dashboards/shared', () => {
        sharedReads += 1
        return HttpResponse.json({ status: 403 }, { status: 403 })
      }),
    )

    await renderApp({ path: '/app/dashboard', user: buildUser(['devices.view', 'devices.control'], ['Guest']) })

    expect(await screen.findByText(/you don't have any dashboards yet/i)).toBeInTheDocument()
    expect(screen.queryByText(/shared dashboards/i)).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /browse shared dashboards/i })).not.toBeInTheDocument()
    expect(sharedReads).toBe(0)
  })

  it('renders personal dashboard when tabs exist', async () => {
    const dashboardId = '550e8400-e29b-41d4-a716-446655440000'
    server.use(
      http.get('/api/dashboards/tabs', () =>
        HttpResponse.json([
          { dashboardId, dashboardType: 'personal', sortOrder: 0 }
        ])
      ),
      http.get('/api/dashboards/personal', () =>
        HttpResponse.json([
          {
            id: dashboardId,
            name: 'My Dashboard',
            definitionJson: JSON.stringify({
              version: 1,
              rootContainer: {
                id: 'root',
                layout: 'leaf',
                sizes: [],
                children: [],
                widgets: [
                  { id: 'welcome-widget', type: 'text', label: 'Welcome', content: 'Hello World', fontSize: 'medium', fontStyle: 'normal' }
                ]
              }
            }),
            sortOrder: 0,
            updatedAtUtc: new Date().toISOString()
          }
        ])
      ),
      http.get('/api/dashboards/shared', () => HttpResponse.json([])),
    )

    await renderApp({ path: '/app/dashboard' })

    expect(await screen.findByText('My Dashboard')).toBeInTheDocument()
    expect(await screen.findByText('Welcome')).toBeInTheDocument()
    expect(screen.getByText('Hello World')).toBeInTheDocument()
  })
})

describe('DashboardPage — a stale draft never renders against another dashboard', () => {
  const VIEWERS_DASHBOARD_ID = '11111111-1111-4111-8111-111111111111'
  const OTHER_DASHBOARD_ID = '22222222-2222-4222-8222-222222222222'

  function serveViewersDashboard() {
    server.use(
      http.get('/api/dashboards/tabs', () =>
        HttpResponse.json([{ dashboardId: VIEWERS_DASHBOARD_ID, dashboardType: 'personal', sortOrder: 0 }]),
      ),
      http.get('/api/dashboards/personal', () =>
        HttpResponse.json([
          {
            id: VIEWERS_DASHBOARD_ID,
            name: "Resident B's Dashboard",
            definitionJson: JSON.stringify({
              version: 1,
              rootContainer: {
                id: 'root',
                layout: 'leaf',
                sizes: [],
                children: [],
                widgets: [
                  { id: 'b-widget', type: 'text', label: 'B Widget', content: "Resident B's own content", fontSize: 'medium', fontStyle: 'normal' },
                ],
              },
            }),
            sortOrder: 0,
            updatedAtUtc: new Date().toISOString(),
          },
        ]),
      ),
      http.get('/api/dashboards/shared', () => HttpResponse.json([])),
    )
  }

  function armForeignDraft() {
    useDashboardStore.getState().enterEditMode(OTHER_DASHBOARD_ID, {
      version: 1,
      rootContainer: {
        id: 'root',
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: [
          { id: 'leaked-widget', type: 'text', label: 'Operator A private note', content: 'alarm code 1234', fontSize: 'medium', fontStyle: 'normal' },
        ],
      },
    } as never)
    expect(useDashboardStore.getState().isEditMode).toBe(true)
  }

  beforeEach(() => {
    viewModeGuards.hasReconciled = true
    viewModeGuards.userInteracted = true
    useViewModeStore.setState({ mode: 'advanced' })
    server.use(
      http.get('/api/users/me/preferences', () =>
        HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } }),
      ),
    )
  })

  afterEach(() => {
    useDashboardStore.getState().exitEditMode()
    resetModeSwitchGuards()
  })

  it("renders the selected tab's own definition, not a draft armed for a different dashboard", async () => {
    serveViewersDashboard()
    armForeignDraft()

    await renderApp({ path: '/app/dashboard' })

    expect(await screen.findByText('B Widget')).toBeInTheDocument()
    expect(screen.getByText("Resident B's own content")).toBeInTheDocument()
    expect(screen.queryByText('Operator A private note')).not.toBeInTheDocument()
    expect(screen.queryByText('alarm code 1234')).not.toBeInTheDocument()
  })

  it('still renders the draft when it belongs to the dashboard actually being viewed', async () => {
    serveViewersDashboard()
    useDashboardStore.getState().enterEditMode(VIEWERS_DASHBOARD_ID, {
      version: 1,
      rootContainer: {
        id: 'root',
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: [
          { id: 'b-draft-widget', type: 'text', label: 'B Draft Widget', content: 'unsaved edit', fontSize: 'medium', fontStyle: 'normal' },
        ],
      },
    } as never)

    await renderApp({ path: '/app/dashboard' })

    expect(await screen.findByText('B Draft Widget')).toBeInTheDocument()
    expect(screen.getByText('unsaved edit')).toBeInTheDocument()
  })
})

const PERSONAL_ID = '11111111-1111-4111-8111-111111111111'
const SHARED_ID = '22222222-2222-4222-8222-222222222222'
const PERSONAL_NAME = 'My Dashboard'
const SHARED_NAME = 'Team Board'

type Json = Record<string, unknown>

const textWidget = (id: string, label: string, content: string): Json => ({
  id,
  type: 'text',
  label,
  content,
  fontSize: 'medium',
  fontStyle: 'normal',
})

const leaf = (id: string, widgets: Json[] = []): Json => ({
  id,
  layout: 'leaf',
  sizes: [],
  children: [],
  widgets,
})

const definition = (rootContainer: Json): Json => ({ version: 1, rootContainer })

const TWO_CHILD_DEFINITION = definition({
  id: 'root',
  layout: 'columns',
  sizes: [50, 50],
  children: [
    leaf('left', [textWidget('w1', 'Alpha', 'Saved alpha'), textWidget('w2', 'Beta', 'Saved beta')]),
    leaf('right', []),
  ],
  widgets: [],
})

const SHARED_DEFINITION = definition(leaf('shared-root', [textWidget('sw1', 'Shared tile', 'Shared content')]))

interface ServeOptions {
  tabs?: Json[] | 'pending' | 'error'
  personal?: Json[] | 'pending' | 'error'
  shared?: Json[] | 'error'
  personalDefinitionJson?: string
}

function serveDashboards(options: ServeOptions = {}) {
  const {
    tabs = [
      { dashboardId: PERSONAL_ID, dashboardType: 'personal', sortOrder: 0 },
      { dashboardId: SHARED_ID, dashboardType: 'shared', sortOrder: 1 },
    ],
    personal,
    shared,
    personalDefinitionJson = JSON.stringify(TWO_CHILD_DEFINITION),
  } = options

  const personalList: Json[] | 'pending' | 'error' =
    personal ?? [
      {
        id: PERSONAL_ID,
        name: PERSONAL_NAME,
        definitionJson: personalDefinitionJson,
        sortOrder: 0,
        updatedAtUtc: '2026-08-04T10:00:00Z',
      },
    ]

  const sharedList: Json[] | 'error' =
    shared ?? [
      {
        id: SHARED_ID,
        name: SHARED_NAME,
        definitionJson: JSON.stringify(SHARED_DEFINITION),
        sortOrder: 0,
        isDefault: true,
        updatedAtUtc: '2026-08-04T10:00:00Z',
      },
    ]

  server.use(
    http.get('/api/dashboards/tabs', () => {
      if (tabs === 'pending') return new Promise<never>(() => {})
      if (tabs === 'error') return new HttpResponse(null, { status: 500 })
      return HttpResponse.json(tabs)
    }),
    http.get('/api/dashboards/personal', () => {
      if (personalList === 'pending') return new Promise<never>(() => {})
      if (personalList === 'error') return new HttpResponse(null, { status: 500 })
      return HttpResponse.json(personalList)
    }),
    http.get('/api/dashboards/shared', () => {
      if (sharedList === 'error') return new HttpResponse(null, { status: 500 })
      return HttpResponse.json(sharedList)
    }),
    http.get('/api/widgets/installed', () => HttpResponse.json([])),
    http.get('/api/widgets/gallery', () => HttpResponse.json({ items: [], total: 0, page: 1, pageSize: 200 })),
    http.get('/api/helpers', () => HttpResponse.json([])),
  )
}

function seedSession(mode: ViewMode, permissions: string[] = ['dashboards.view', 'dashboards.edit', 'dashboards.manage']) {
  useAuthStore.setState({ user: buildUser(permissions), status: 'authenticated' })
  viewModeGuards.hasReconciled = true
  viewModeGuards.userInteracted = true
  useViewModeStore.setState({ mode })
  server.use(
    http.get('/api/users/me/preferences', () =>
      HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: mode } }),
    ),
  )
}

async function flipTo(mode: ViewMode) {
  await act(async () => {
    useViewModeStore.setState({ mode })
  })
}

async function setStoreEditMode(state: {
  isEditMode: boolean
  editingDashboardId?: string | null
  draftDefinition?: unknown
  isDirty?: boolean
}) {
  await act(async () => {
    useDashboardStore.setState({
      isEditMode: state.isEditMode,
      editingDashboardId: state.editingDashboardId ?? null,
      draftDefinition: (state.draftDefinition ?? null) as never,
      isDirty: state.isDirty ?? false,
    })
  })
}

const mountDashboard = () => renderWithDataRouter(<DashboardPage />, { path: '/app/dashboard' })

function tabBarButtonNames(): string[] {
  const bar = screen.getByTestId(DASHBOARD_TAB_BAR_TESTID)
  return within(bar)
    .queryAllByRole('button')
    .map((button) => button.getAttribute('aria-label') ?? (button.textContent ?? '').trim())
    .sort()
}

function dashboardActionButtonNames(): string[] {
  return within(screen.getByTestId('dashboard-actions'))
    .queryAllByRole('button')
    .map((button) => button.getAttribute('aria-label') ?? (button.textContent ?? '').trim())
    .sort()
}

describe('DashboardPage — read-only in Basic', () => {
  beforeEach(() => {
    if (!Element.prototype.scrollIntoView) {
      Element.prototype.scrollIntoView = function scrollIntoView() {}
    }
  })

  afterEach(() => {
    useDashboardStore.getState().exitEditMode()
    useViewModeStore.setState({ mode: 'basic' })
  })

  it('switching to Basic on one mounted tree removes every edit surface and keeps the two the design names', async () => {
    seedSession('advanced')
    serveDashboards()

    mountDashboard()
    expect(await screen.findByText('Saved alpha')).toBeInTheDocument()

    expect(useDashboardStore.getState().isEditMode).toBe(false)
    expect(dashboardActionButtonNames()).toEqual(['Edit dashboard'])
    expect(screen.getAllByText('No widgets yet.').length).toBeGreaterThan(0)
    expect(screen.getAllByTestId(RESIZE_HANDLE_TESTID)).toHaveLength(1)

    await setStoreEditMode({
      isEditMode: true,
      editingDashboardId: PERSONAL_ID,
      draftDefinition: JSON.parse(JSON.stringify(TWO_CHILD_DEFINITION)),
      isDirty: true,
    })
    expect(useDashboardStore.getState().isEditMode).toBe(true)

    expect(screen.getByRole('button', { name: 'Save' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Publish/ })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Exit' })).toBeInTheDocument()
    expect(screen.getByText('Unsaved changes')).toBeInTheDocument()

    expect(screen.getAllByTestId('container-split-vertical').length).toBeGreaterThan(0)
    expect(screen.getAllByTestId('container-split-horizontal').length).toBeGreaterThan(0)
    expect(screen.getAllByTestId('container-remove').length).toBeGreaterThan(0)
    expect(screen.getAllByTestId('widget-configure-button').length).toBeGreaterThan(0)
    expect(screen.getAllByTestId('widget-delete-button').length).toBeGreaterThan(0)
    expect(screen.getAllByRole('button', { name: 'Add widget' }).length).toBeGreaterThan(0)
    expect(document.querySelectorAll('.drag-handle')).toHaveLength(2)

    expect(screen.getAllByTestId(RESIZE_HANDLE_TESTID)).toHaveLength(1)

    expect(screen.getByText('Next steps')).toBeInTheDocument()

    expect(tabBarButtonNames()).toEqual(
      [`Close ${PERSONAL_NAME}`, `Unpin ${SHARED_NAME}`, 'Create personal dashboard', 'Browse shared dashboards'].sort(),
    )

    fireEvent.click(screen.getAllByTestId('widget-configure-button')[0])
    expect(await screen.findByRole('dialog', { name: 'Configure widget' })).toBeInTheDocument()
    fireEvent.click(screen.getAllByRole('button', { name: 'Add widget', hidden: true })[0])
    expect(await screen.findByRole('dialog', { name: 'Add widget' })).toBeInTheDocument()

    await flipTo('basic')

    expect(useDashboardStore.getState().isEditMode).toBe(true)
    expect(useDashboardStore.getState().isDirty).toBe(true)

    expect(screen.queryAllByRole('dialog', { hidden: true })).toHaveLength(0)
    expect(screen.queryByRole('dialog', { name: 'Add widget', hidden: true })).toBeNull()
    expect(screen.queryByRole('dialog', { name: 'Configure widget', hidden: true })).toBeNull()

    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull()
    expect(screen.queryByRole('button', { name: /Publish/ })).toBeNull()
    expect(screen.queryByRole('button', { name: 'Exit' })).toBeNull()
    expect(screen.queryByText('Publish')).toBeNull()
    expect(screen.queryByText('Unsaved changes')).toBeNull()
    expect(screen.queryByText('Saved')).toBeNull()

    expect(screen.queryAllByTestId('container-split-vertical')).toHaveLength(0)
    expect(screen.queryAllByTestId('container-split-horizontal')).toHaveLength(0)
    expect(screen.queryAllByTestId('container-remove')).toHaveLength(0)
    expect(screen.queryAllByTestId('widget-configure-button')).toHaveLength(0)
    expect(screen.queryAllByTestId('widget-delete-button')).toHaveLength(0)
    expect(screen.queryAllByRole('button', { name: 'Add widget' })).toHaveLength(0)
    expect(document.querySelectorAll('.drag-handle')).toHaveLength(0)

    expect(screen.queryAllByTestId(RESIZE_HANDLE_TESTID)).toHaveLength(0)

    expect(screen.queryByText('Next steps')).toBeNull()

    expect(tabBarButtonNames()).toEqual([`Unpin ${SHARED_NAME}`, 'Browse shared dashboards'].sort())

    expect(screen.getByText('Saved alpha')).toBeInTheDocument()

    fireEvent.click(screen.getAllByTestId('dashboard-tab')[1])
    expect(await screen.findByText('Shared content')).toBeInTheDocument()

    await setStoreEditMode({ isEditMode: false })
    fireEvent.click(screen.getAllByTestId('dashboard-tab')[0])
    await screen.findByText('Saved alpha')

    expect(screen.getByTestId('dashboard-actions')).toBeInTheDocument()
    expect(dashboardActionButtonNames()).toEqual([])

    expect(screen.queryAllByText('No widgets yet.')).toHaveLength(0)
  })

  it('the read-only flag comes from the CLAMPED mode, not the raw view-mode store', async () => {
    seedSession('advanced', ['devices.view', 'dashboards.view'])
    useViewModeStore.setState({ mode: 'advanced' })
    serveDashboards()

    mountDashboard()
    expect(await screen.findByText('Saved alpha')).toBeInTheDocument()

    expect(useViewModeStore.getState().mode).toBe('advanced')

    expect(dashboardActionButtonNames()).toEqual([])
    expect(screen.queryAllByTestId(RESIZE_HANDLE_TESTID)).toHaveLength(0)
    expect(screen.queryByText('Next steps')).toBeNull()
    expect(tabBarButtonNames()).toEqual([`Unpin ${SHARED_NAME}`, 'Browse shared dashboards'].sort())
  })

  it('the tab element keeps switching while losing drag and rename', async () => {
    seedSession('basic')
    serveDashboards()
    const updateTabs = vi.spyOn(apiClient.dashboards, 'updateTabs')

    mountDashboard()
    expect(await screen.findByText('Saved alpha')).toBeInTheDocument()

    fireEvent.click(screen.getAllByTestId('dashboard-tab')[1])
    expect(await screen.findByText('Shared content')).toBeInTheDocument()
    fireEvent.click(screen.getAllByTestId('dashboard-tab')[0])
    expect(await screen.findByText('Saved alpha')).toBeInTheDocument()

    await act(async () => {
      fireEvent.doubleClick(screen.getAllByTestId('dashboard-tab')[0])
    })
    expect(screen.queryByRole('textbox')).toBeNull()

    await act(async () => {
      const tab = screen.getAllByTestId('dashboard-tab')[0]
      tab.focus()
      fireEvent.keyDown(tab, { key: ' ', code: 'Space' })
    })
    expect(screen.getAllByTestId('dashboard-tab')[0]).not.toHaveAttribute('aria-pressed')
    expect(updateTabs).not.toHaveBeenCalled()

    await flipTo('advanced')

    fireEvent.click(screen.getAllByTestId('dashboard-tab')[1])
    expect(await screen.findByText('Shared content')).toBeInTheDocument()
    fireEvent.click(screen.getAllByTestId('dashboard-tab')[0])
    expect(await screen.findByText('Saved alpha')).toBeInTheDocument()

    await act(async () => {
      fireEvent.doubleClick(screen.getAllByTestId('dashboard-tab')[0])
    })
    expect(screen.getByRole('textbox')).toBeInTheDocument()
    await act(async () => {
      fireEvent.keyDown(screen.getByRole('textbox'), { key: 'Escape', code: 'Escape' })
    })

    await act(async () => {
      const tab = screen.getAllByTestId('dashboard-tab')[0]
      tab.focus()
      fireEvent.keyDown(tab, { key: ' ', code: 'Space' })
    })
    expect(screen.getAllByTestId('dashboard-tab')[0]).toHaveAttribute('aria-pressed', 'true')
    await act(async () => {
      fireEvent.keyDown(screen.getAllByTestId('dashboard-tab')[0], { key: 'Escape', code: 'Escape' })
    })
  })

  it('the widget sortable is disarmed in Basic — no handle, unchanged order, still not dirty', async () => {
    seedSession('advanced')
    serveDashboards()

    mountDashboard()
    expect(await screen.findByText('Saved alpha')).toBeInTheDocument()

    await setStoreEditMode({
      isEditMode: true,
      editingDashboardId: PERSONAL_ID,
      draftDefinition: JSON.parse(JSON.stringify(TWO_CHILD_DEFINITION)),
      isDirty: false,
    })

    const widgetOrder = () => screen.getAllByTestId('widget-header-title').map((node) => node.textContent)

    expect(document.querySelectorAll('.drag-handle')).toHaveLength(2)
    expect(widgetOrder()).toEqual(['Alpha', 'Beta'])

    await flipTo('basic')

    expect(document.querySelectorAll('.drag-handle')).toHaveLength(0)
    await act(async () => {
      const tile = screen.getAllByTestId('dashboard-widget-text')[0]
      fireEvent.pointerDown(tile, { clientX: 0, clientY: 0 })
      fireEvent.pointerMove(tile, { clientX: 0, clientY: 200 })
      fireEvent.pointerUp(tile, { clientX: 0, clientY: 200 })
    })
    expect(widgetOrder()).toEqual(['Alpha', 'Beta'])
    expect(useDashboardStore.getState().isDirty).toBe(false)
  })

  it('a widget action still fires in Basic', async () => {
    seedSession('basic', ['dashboards.edit', 'dashboards.manage', 'scenes.control'])
    serveDashboards({
      personalDefinitionJson: JSON.stringify(
        definition(leaf('root', [{ id: 'scene-1', type: 'scene', label: 'Relax tile', sceneId: testIds.sceneRelax }])),
      ),
    })
    const activate = vi.spyOn(apiClient.scenes, 'activate')

    mountDashboard()

    const trigger = await screen.findByRole('button', { name: 'Relax' })
    expect(trigger).not.toBeDisabled()

    await act(async () => {
      fireEvent.click(trigger)
    })
    await waitFor(() => expect(activate).toHaveBeenCalledWith(testIds.sceneRelax))
  })

  it('author widget content is not filtered in Basic', async () => {
    const MISSING_DEVICE_ID = '99999999-9999-4999-8999-999999999901'
    seedSession('basic')
    serveDashboards({
      personalDefinitionJson: JSON.stringify(
        definition(
          leaf('root', [
            {
              id: 'device-1',
              type: 'device',
              label: 'Ghost device',
              deviceId: MISSING_DEVICE_ID,
              hiddenCapabilities: [],
            },
          ]),
        ),
      ),
    })
    server.use(http.get('/api/devices/bulk', () => new HttpResponse(null, { status: 500 })))

    mountDashboard()

    expect(await screen.findByText(`ID: ${MISSING_DEVICE_ID}`)).toBeInTheDocument()
    expect(screen.getByText(/Device not found|Error loading device/)).toBeInTheDocument()
  })

  it('says what a dashboard shows that was removed', async () => {
    const REMOVED_DEVICE_ID = '99999999-9999-4999-8999-999999999902'
    seedSession('advanced')
    serveDashboards({
      personal: [
        {
          id: PERSONAL_ID,
          name: PERSONAL_NAME,
          definitionJson: JSON.stringify(TWO_CHILD_DEFINITION),
          sortOrder: 0,
          updatedAtUtc: '2026-08-04T10:00:00Z',
          missingReferences: [
            { location: 'widget:root/a', kind: 'device', targetId: REMOVED_DEVICE_ID },
            { location: 'widget:root/b/series[0]', kind: 'device', targetId: REMOVED_DEVICE_ID },
            { location: 'widget:root/c', kind: 'helper', targetId: '99999999-9999-4999-8999-999999999903' },
          ],
        },
      ],
    })

    mountDashboard()

    const banner = await screen.findByTestId('dashboard-missing-references')
    expect(banner).toHaveTextContent('This dashboard shows 1 removed device and 1 removed helper. Edit the dashboard to remove their widgets.')
  })

  it('shows no removed-device banner on a whole dashboard', async () => {
    seedSession('advanced')
    serveDashboards()

    mountDashboard()

    expect(await screen.findByText('Saved alpha')).toBeInTheDocument()
    expect(screen.queryByTestId('dashboard-missing-references')).not.toBeInTheDocument()
  })

  describe('who may edit a shared dashboard', () => {
    const sharedOnly = { tabs: [{ dashboardId: SHARED_ID, dashboardType: 'shared', sortOrder: 0 }] }

    it('offers editing to a holder of dashboards.manage whatever the role is called', async () => {
      seedSession('advanced')
      useAuthStore.setState({ user: buildUser(['dashboards.view', 'dashboards.edit', 'dashboards.manage'], ['Power User']), status: 'authenticated' })
      serveDashboards(sharedOnly)

      mountDashboard()

      expect(await screen.findByText('Shared content')).toBeInTheDocument()
      expect(screen.getByRole('button', { name: 'Edit dashboard' })).toBeInTheDocument()
    })

    it('does not offer editing to a viewer without dashboards.manage', async () => {
      seedSession('advanced')
      useAuthStore.setState({ user: buildUser(['dashboards.view', 'dashboards.edit'], ['Administrator']), status: 'authenticated' })
      serveDashboards(sharedOnly)

      mountDashboard()

      expect(await screen.findByText('Shared content')).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: 'Edit dashboard' })).not.toBeInTheDocument()
    })
  })

  describe('removed devices on the widgets that name them', () => {
    const REMOVED_A = '99999999-9999-4999-8999-999999999911'
    const REMOVED_B = '99999999-9999-4999-8999-999999999912'
    const chart = (id: string, deviceId: string): Json => ({
      id,
      type: 'historicalChart',
      label: `Chart ${id}`,
      timeRangeHours: 24,
      series: [{ id: 's1', deviceId, metricName: 'temperature', color: null }],
    })
    const CHARTS = definition({
      id: 'root',
      layout: 'columns',
      sizes: [50, 50],
      children: [leaf('left', [chart('c1', REMOVED_A)]), leaf('right', [chart('c2', REMOVED_B)])],
      widgets: [],
    })
    const referenceTo = (widget: string, side: number, container: string, targetId: string) =>
      ({ location: `widget:root/root/child[${side}]/${container}/${widget}/s1`, kind: 'device', targetId })
    const personalRecord = (missingReferences?: Json[]): Json => ({
      id: PERSONAL_ID,
      name: PERSONAL_NAME,
      definitionJson: JSON.stringify(CHARTS),
      sortOrder: 0,
      updatedAtUtc: '2026-08-04T10:00:00Z',
      ...(missingReferences ? { missingReferences } : {}),
    })

    beforeEach(() => {
      vi.spyOn(apiClient.analytics, 'getChartData').mockReturnValue(new Promise(() => {}))
    })

    afterEach(() => {
      vi.restoreAllMocks()
    })

    it('marks the widgets, keeps the banner while editing, and tells the truth after a save', async () => {
      seedSession('advanced')
      serveDashboards({ personal: [personalRecord([referenceTo('c1', 0, 'left', REMOVED_A), referenceTo('c2', 1, 'right', REMOVED_B)])] })
      server.use(
        http.put(`/api/dashboards/personal/${PERSONAL_ID}`, async ({ request }) => {
          const { definitionJson } = (await request.json()) as { definitionJson: string }
          return HttpResponse.json({ ...personalRecord([referenceTo('c2', 1, 'right', REMOVED_B)]), definitionJson })
        }),
      )

      mountDashboard()

      const banner = await screen.findByTestId('dashboard-missing-references')
      expect(banner).toHaveTextContent('This dashboard shows 2 removed devices. Edit the dashboard to remove their widgets.')
      expect(screen.getAllByTestId('widget-target-removed').map((strip) => strip.textContent)).toEqual([
        '1 series on a removed device',
        '1 series on a removed device',
      ])

      fireEvent.click(screen.getByRole('button', { name: 'Edit dashboard' }))
      expect(screen.getByTestId('dashboard-missing-references')).toHaveTextContent('The widgets that name them are marked')
      const removeButtons = await screen.findAllByRole('button', { name: 'Remove widget' })
      expect(removeButtons).toHaveLength(2)

      fireEvent.click(removeButtons[0])
      fireEvent.click(screen.getByRole('button', { name: 'Save' }))
      await waitFor(() => expect(useDashboardStore.getState().isDirty).toBe(false))
      fireEvent.click(screen.getByRole('button', { name: 'Exit' }))

      await waitFor(() =>
        expect(screen.getByTestId('dashboard-missing-references')).toHaveTextContent('This dashboard shows 1 removed device.'),
      )
      expect(screen.getAllByTestId('widget-target-removed')).toHaveLength(1)
    })

    it('leaves out the edit instruction for a viewer who cannot edit the dashboard', async () => {
      seedSession('advanced')
      useAuthStore.setState({ user: buildUser(['dashboards.view'], ['Member']), status: 'authenticated' })
      serveDashboards({
        tabs: [{ dashboardId: SHARED_ID, dashboardType: 'shared', sortOrder: 0 }],
        shared: [{
          id: SHARED_ID,
          name: SHARED_NAME,
          definitionJson: JSON.stringify(CHARTS),
          isDefault: true,
          updatedAtUtc: '2026-08-04T10:00:00Z',
          missingReferences: [referenceTo('c1', 0, 'left', REMOVED_A)],
        }],
      })

      mountDashboard()

      const banner = await screen.findByTestId('dashboard-missing-references')
      expect(banner).toHaveTextContent('This dashboard shows 1 removed device.')
      expect(banner).not.toHaveTextContent('Edit the dashboard')
    })
  })

  it('switching to Basic leaves no unsaved draft on screen', async () => {
    seedSession('advanced')
    serveDashboards()

    mountDashboard()
    expect(await screen.findByText('Saved alpha')).toBeInTheDocument()

    const dirtyDraft = definition(leaf('root', [textWidget('d1', 'Draft tile', 'Unsaved draft content')]))
    await setStoreEditMode({
      isEditMode: true,
      editingDashboardId: PERSONAL_ID,
      draftDefinition: dirtyDraft,
      isDirty: true,
    })
    expect(await screen.findByText('Unsaved draft content')).toBeInTheDocument()

    await flipTo('basic')

    expect(await screen.findByText('Saved alpha')).toBeInTheDocument()
    expect(screen.queryByText('Unsaved draft content')).toBeNull()
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull()
    expect(screen.queryByRole('button', { name: 'Exit' })).toBeNull()

    expect(useDashboardStore.getState().isEditMode).toBe(true)
    expect(useDashboardStore.getState().isDirty).toBe(true)
    expect(useDashboardStore.getState().draftDefinition).not.toBeNull()

    await flipTo('advanced')
    expect(await screen.findByText('Unsaved draft content')).toBeInTheDocument()
    expect(useDashboardStore.getState().isDirty).toBe(true)
  })

  it('Basic offers no destination the Basic nav hides', async () => {
    seedSession('advanced')
    serveDashboards()

    const { container } = mountDashboard()
    expect(await screen.findByText('Saved alpha')).toBeInTheDocument()

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Expand next steps' }))
    })

    const renderedHrefs = () =>
      Array.from(container.querySelectorAll('a[href]')).map((a) => a.getAttribute('href') ?? '')

    const NEXT_STEPS_TARGETS = ['/app/admin/users', '/app/admin/plugins', '/app/blueprints', '/app/dashboard']
    for (const target of NEXT_STEPS_TARGETS) {
      expect(renderedHrefs()).toContain(target)
    }

    await flipTo('basic')

    expect(screen.queryByText('Next steps')).toBeNull()
    for (const target of NEXT_STEPS_TARGETS) {
      expect(renderedHrefs()).not.toContain(target)
    }

    const basicHiddenTargets = new Set(
      navigationGroups.flatMap((group) => group.items.filter((item) => item.basicHidden).map((item) => item.to)),
    )
    expect(basicHiddenTargets.size).toBeGreaterThan(0)
    for (const href of renderedHrefs()) {
      expect(basicHiddenTargets.has(href)).toBe(false)
    }
  })

  describe('renders the contracted string for each dashboard state', () => {
    it('(a) tab configuration loading — a full-screen spinner and no tab bar', async () => {
      seedSession('basic')
      serveDashboards({ tabs: 'pending' })

      mountDashboard()

      expect(await screen.findByRole('progressbar')).toBeInTheDocument()
      expect(screen.queryByTestId(DASHBOARD_TAB_BAR_TESTID)).toBeNull()
      expect(screen.queryByText('This dashboard could not be displayed.')).toBeNull()
    })

    it('(b) tab configuration error — Failed to load dashboard configuration', async () => {
      seedSession('basic')
      serveDashboards({ tabs: 'error' })

      mountDashboard()

      expect(
        await screen.findByText(/^Failed to load dashboard configuration:/),
      ).toBeInTheDocument()
    })

    it('(c) dashboard CONTENT loading on the HEALTHY path — spinner in the canvas, tab bar mounted', async () => {
      seedSession('basic')
      serveDashboards({ personal: 'pending' })

      mountDashboard()

      expect(await screen.findByTestId(DASHBOARD_TAB_BAR_TESTID)).toBeInTheDocument()
      expect(screen.getByRole('progressbar')).toBeInTheDocument()
      expect(screen.queryByText('This dashboard could not be displayed.')).toBeNull()
    })

    it('(d) no dashboards — the Basic copy names an affordance Basic HAS, the Advanced copy is unchanged', async () => {
      seedSession('basic')
      serveDashboards({ tabs: [], personal: [], shared: [] })

      mountDashboard()

      expect(await screen.findByText("You don't have any dashboards yet.")).toBeInTheDocument()
      expect(screen.getByText('Browse the shared dashboards to pin one.')).toBeInTheDocument()
      expect(screen.queryByText(/click the "\+" button/i)).toBeNull()
      expect(screen.queryByText(/ask an administrator/i)).toBeNull()

      await flipTo('advanced')
      expect(await screen.findByText(/click the "\+" button/i)).toBeInTheDocument()
      expect(screen.queryByText('Browse the shared dashboards to pin one.')).toBeNull()
    })

    it('no dashboards — Basic points at Start, Advanced builds a dashboard from the rooms only on a click', async () => {
      seedSession('basic')
      serveDashboards({ tabs: [], personal: [], shared: [] })
      let created: { name: string; definitionJson: string } | null = null
      server.use(
        http.get('/api/rooms', () =>
          HttpResponse.json([
            { id: testIds.kitchenRoom, name: 'Kitchen', sortOrder: 0, icon: null, deviceCount: 2, utilityMeterCount: 0 },
          ]),
        ),
        http.post('/api/dashboards/personal', async ({ request }) => {
          created = (await request.json()) as { name: string; definitionJson: string }
          return HttpResponse.json({ id: PERSONAL_ID, name: created.name, definitionJson: created.definitionJson, sortOrder: 0, updatedAtUtc: '2026-08-04T10:00:00Z' })
        }),
      )

      mountDashboard()

      expect(await screen.findByRole('link', { name: 'Open Start' })).toHaveAttribute('href', '/app')
      expect(screen.queryByRole('button', { name: /from my rooms/i })).toBeNull()

      await flipTo('advanced')
      const build = await screen.findByRole('button', { name: 'Create a dashboard from my rooms' })
      expect(created).toBeNull()
      fireEvent.click(build)
      await waitFor(() => expect(created).not.toBeNull())
      expect(JSON.parse(created!.definitionJson).rootContainer.widgets).toHaveLength(1)
    })

    it('no dashboards — Advanced offers no rooms dashboard without dashboards.edit or without rooms', async () => {
      serveDashboards({ tabs: [], personal: [], shared: [] })
      let roomsAsked = 0
      let rooms: Json[] = [{ id: testIds.kitchenRoom, name: 'Kitchen', sortOrder: 0, icon: null, deviceCount: 2, utilityMeterCount: 0 }]
      server.use(http.get('/api/rooms', () => { roomsAsked += 1; return HttpResponse.json(rooms) }))

      seedSession('advanced', ['dashboards.manage'])
      mountDashboard()
      expect(await screen.findByText(/click the "\+" button/i)).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: /from my rooms/i })).toBeNull()
      expect(roomsAsked).toBe(0)
      cleanup()

      rooms = []
      seedSession('advanced')
      mountDashboard()
      expect(await screen.findByText(/click the "\+" button/i)).toBeInTheDocument()
      await waitFor(() => expect(roomsAsked).toBeGreaterThan(0))
      expect(screen.queryByRole('button', { name: /from my rooms/i })).toBeNull()
    })

    it('(e) a leaf container with no widgets renders empty space in Basic, and the no-widgets placeholder in Advanced', async () => {
      seedSession('basic')
      serveDashboards()

      mountDashboard()
      expect(await screen.findByText('Saved alpha')).toBeInTheDocument()

      expect(useDashboardStore.getState().isEditMode).toBe(false)
      expect(screen.queryAllByText('No widgets yet.')).toHaveLength(0)

      await flipTo('advanced')
      expect(screen.getAllByText('No widgets yet.').length).toBeGreaterThan(0)
    })

    it('(f) a custom widget with no configuration says This widget is not set up yet. in Basic', async () => {
      seedSession('basic')
      serveDashboards({
        personalDefinitionJson: JSON.stringify(
          definition(
            leaf('root', [
              { id: 'custom-1', type: 'custom', label: 'Blank custom', config: {}, dataBindings: {} },
            ]),
          ),
        ),
      })

      mountDashboard()

      expect(await screen.findByText('This widget is not set up yet.')).toBeInTheDocument()
      expect(
        screen.queryByText('No widget selected — open the widget configuration to pick an installed widget.'),
      ).toBeNull()

      await flipTo('advanced')
      expect(
        await screen.findByText('No widget selected — open the widget configuration to pick an installed widget.'),
      ).toBeInTheDocument()
      expect(screen.queryByText('This widget is not set up yet.')).toBeNull()
    })

    it('(g) an unparsable definition says This dashboard could not be displayed. in BOTH modes', async () => {
      seedSession('basic')
      serveDashboards({ personalDefinitionJson: '{ this is not json' })

      mountDashboard()

      expect(await screen.findByText('This dashboard could not be displayed.')).toBeInTheDocument()
      expect(screen.getByTestId(DASHBOARD_TAB_BAR_TESTID)).toBeInTheDocument()
      expect(screen.getByRole('button', { name: 'Browse shared dashboards' })).toBeInTheDocument()
      const message = screen.getByText('This dashboard could not be displayed.').textContent ?? ''
      expect(message.toLowerCase()).not.toContain('unpin')
      expect(message.toLowerCase()).not.toContain('close')

      await flipTo('advanced')
      expect(await screen.findByText('This dashboard could not be displayed.')).toBeInTheDocument()
    })

    it('(g) a definition that is valid JSON but fails the schema takes the same branch', async () => {
      seedSession('basic')
      serveDashboards({ personalDefinitionJson: JSON.stringify({ version: 7, rootContainer: {} }) })

      mountDashboard()
      expect(await screen.findByText('This dashboard could not be displayed.')).toBeInTheDocument()
    })

    it('(g) the healthy loading path still shows the spinner and NOT the error sentence', async () => {
      seedSession('basic')
      serveDashboards({ personal: 'pending' })

      mountDashboard()

      expect(await screen.findByRole('progressbar')).toBeInTheDocument()
      expect(screen.queryByText('This dashboard could not be displayed.')).toBeNull()
    })

    it('(h) a widget dropped by the tolerant parser leaves the other tiles and no Unknown widget type', async () => {
      seedSession('basic')
      serveDashboards({
        personalDefinitionJson: JSON.stringify(
          definition(
            leaf('root', [
              textWidget('keep-1', 'Kept tile', 'Kept content'),
              { id: 'alien-1', type: 'somethingFromTheFuture', label: 'Alien' },
            ]),
          ),
        ),
      })

      mountDashboard()

      expect(await screen.findByText('Kept content')).toBeInTheDocument()
      expect(screen.queryByText('Unknown widget type')).toBeNull()
      expect(screen.queryByText('This dashboard could not be displayed.')).toBeNull()
    })

    it('(i) a tab pointing at a dashboard the list does not contain says it could not be loaded', async () => {
      seedSession('basic')
      serveDashboards({ personal: [] })

      mountDashboard()

      expect(await screen.findByText('This dashboard could not be loaded.')).toBeInTheDocument()
      expect(screen.queryByText('This dashboard could not be displayed.')).toBeNull()
      expect(screen.queryByRole('progressbar')).toBeNull()

      expect(screen.getByTestId(DASHBOARD_TAB_BAR_TESTID)).toBeInTheDocument()
      expect(screen.getByRole('button', { name: 'Browse shared dashboards' })).toBeInTheDocument()
      const message = screen.getByText('This dashboard could not be loaded.').textContent ?? ''
      expect(message.toLowerCase()).not.toContain('unpin')
      expect(message.toLowerCase()).not.toContain('close')
    })

    it('(i) does NOT condemn a dashboard while its list is still REFETCHING — the create race', async () => {
      seedSession('advanced')
      serveDashboards({ tabs: [{ dashboardId: PERSONAL_ID, dashboardType: 'personal', sortOrder: 0 }] })

      mountDashboard()
      expect(await screen.findByText('Saved alpha')).toBeInTheDocument()

      const NEW_ID = '99999999-9999-4999-8999-999999999999'
      let releasePersonal: (() => void) | null = null
      const personalRefetched = new Promise<void>((resolve) => { releasePersonal = resolve })
      server.use(
        http.post('/api/dashboards/personal', () =>
          HttpResponse.json({
            id: NEW_ID,
            name: 'Fresh',
            definitionJson: JSON.stringify(TWO_CHILD_DEFINITION),
            sortOrder: 1,
            updatedAtUtc: new Date().toISOString(),
          }),
        ),
        http.get('/api/dashboards/tabs', () =>
          HttpResponse.json([
            { dashboardId: PERSONAL_ID, dashboardType: 'personal', sortOrder: 0 },
            { dashboardId: NEW_ID, dashboardType: 'personal', sortOrder: 1 },
          ]),
        ),
        http.get('/api/dashboards/personal', async () => {
          await personalRefetched
          return HttpResponse.json([
            { id: PERSONAL_ID, name: 'Personal', definitionJson: JSON.stringify(TWO_CHILD_DEFINITION), sortOrder: 0 },
            { id: NEW_ID, name: 'Fresh', definitionJson: JSON.stringify(TWO_CHILD_DEFINITION), sortOrder: 1 },
          ])
        }),
      )

      await act(async () => {
        fireEvent.click(screen.getByRole('button', { name: 'Create personal dashboard' }))
      })
      await act(async () => {
        fireEvent.change(await screen.findByLabelText('Dashboard name'), { target: { value: 'Fresh' } })
      })
      await act(async () => {
        fireEvent.click(screen.getByRole('button', { name: 'Create' }))
      })

      await waitFor(() => expect(screen.getAllByRole('tab')).toHaveLength(2))
      expect(
        screen.queryByText('This dashboard could not be loaded.'),
        'a dashboard created a second ago is not "unavailable" — its list is merely still in flight',
      ).toBeNull()

      await act(async () => { releasePersonal?.() })
      await waitFor(() => expect(screen.queryByText('This dashboard could not be loaded.')).toBeNull())
    })

    it('(i) the same branch fires when the list REQUEST fails, not only when it comes back short', async () => {
      seedSession('basic')
      serveDashboards({ personal: 'error' })

      mountDashboard()

      expect(
        await screen.findByText('This dashboard could not be loaded.'),
      ).toBeInTheDocument()
    })

    it('(i) NEGATIVE CONTROL — the in-flight list still shows the spinner, never this sentence', async () => {
      seedSession('basic')
      serveDashboards({ personal: 'pending' })

      mountDashboard()

      expect(await screen.findByTestId(DASHBOARD_TAB_BAR_TESTID)).toBeInTheDocument()
      expect(screen.getByRole('progressbar')).toBeInTheDocument()
      expect(screen.queryByText('This dashboard could not be loaded.')).toBeNull()
    })

    it('(i) a failure of the OTHER list does not condemn a dashboard that is right here', async () => {
      seedSession('basic')
      serveDashboards({ shared: 'error' })

      mountDashboard()
      expect(await screen.findByText('Saved alpha')).toBeInTheDocument()

      fireEvent.click(screen.getAllByTestId('dashboard-tab')[1])
      expect(
        await screen.findByText('This dashboard could not be loaded.'),
      ).toBeInTheDocument()

      fireEvent.click(screen.getAllByTestId('dashboard-tab')[0])
      expect(await screen.findByText('Saved alpha')).toBeInTheDocument()
      expect(screen.queryByText('This dashboard could not be loaded.')).toBeNull()
    })

    it('(i) the branch is IDENTICAL in Advanced — the operator is equally stuck', async () => {
      seedSession('advanced')
      serveDashboards({ personal: [] })

      mountDashboard()
      expect(await screen.findByText('This dashboard could not be loaded.')).toBeInTheDocument()

      await flipTo('basic')
      expect(screen.getByText('This dashboard could not be loaded.')).toBeInTheDocument()
    })
  })

  describe('read-only dashboard chrome — dark-theme parity and a11y', () => {
    it('gives the canvas spinner an accessible name, so a loading dashboard is not silent', async () => {
      seedSession('basic')
      serveDashboards({ personal: 'pending' })

      mountDashboard()

      expect(await screen.findByTestId(DASHBOARD_TAB_BAR_TESTID)).toBeInTheDocument()
      expect(screen.getByRole('progressbar', { name: 'Loading dashboard' })).toBeInTheDocument()
    })
  })

  describe('unsaved-changes prompt on the way into Basic', () => {
    async function armDirtyEditSession() {
      seedSession('advanced')
      serveDashboards()
      mountDashboard()
      expect(await screen.findByText('Saved alpha')).toBeInTheDocument()
      await setStoreEditMode({
        isEditMode: true,
        editingDashboardId: PERSONAL_ID,
        draftDefinition: JSON.parse(JSON.stringify(TWO_CHILD_DEFINITION)),
        isDirty: true,
      })
    }

    function beginSwitchToBasic() {
      let settled: boolean | null = null
      const done = runModeSwitchGuards('basic').then((proceed) => {
        settled = proceed
        return proceed
      })
      return { done, read: () => settled }
    }

    it('does not ask when there is nothing to lose — a clean edit session switches straight through', async () => {
      seedSession('advanced')
      serveDashboards()
      mountDashboard()
      expect(await screen.findByText('Saved alpha')).toBeInTheDocument()
      await setStoreEditMode({
        isEditMode: true,
        editingDashboardId: PERSONAL_ID,
        draftDefinition: JSON.parse(JSON.stringify(TWO_CHILD_DEFINITION)),
        isDirty: false,
      })

      await expect(runModeSwitchGuards('basic')).resolves.toBe(true)
      expect(screen.queryByRole('dialog', { name: /save changes before switching/i })).toBeNull()
    })

    it('does not ask on the way INTO Advanced — that direction destroys nothing', async () => {
      await armDirtyEditSession()

      await expect(runModeSwitchGuards('advanced')).resolves.toBe(true)
      expect(screen.queryByRole('dialog', { name: /save changes before switching/i })).toBeNull()
    })

    it('Cancel abandons the switch and leaves the draft untouched, so the user stays in Advanced', async () => {
      await armDirtyEditSession()
      const { done, read } = beginSwitchToBasic()

      const dialog = await screen.findByRole('dialog', { name: /save changes before switching/i })
      expect(read()).toBeNull()

      await act(async () => {
        fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
      })

      await expect(done).resolves.toBe(false)
      expect(useDashboardStore.getState().isDirty).toBe(true)
      expect(useDashboardStore.getState().isEditMode).toBe(true)
      expect(useDashboardStore.getState().draftDefinition).not.toBeNull()
    })

    it('Discard drops the draft and lets the switch proceed', async () => {
      await armDirtyEditSession()
      const { done } = beginSwitchToBasic()
      const dialog = await screen.findByRole('dialog', { name: /save changes before switching/i })

      await act(async () => {
        fireEvent.click(within(dialog).getByRole('button', { name: 'Discard' }))
      })

      await expect(done).resolves.toBe(true)
      expect(useDashboardStore.getState().isEditMode).toBe(false)
      expect(useDashboardStore.getState().isDirty).toBe(false)
      expect(useDashboardStore.getState().draftDefinition).toBeNull()
    })

    it('Save writes the draft to the server before the switch proceeds', async () => {
      await armDirtyEditSession()
      const updatePersonal = vi
        .spyOn(apiClient.dashboards, 'updatePersonal')
        .mockResolvedValue({ id: PERSONAL_ID, name: 'Personal', sortOrder: 0 } as never)
      const { done } = beginSwitchToBasic()
      const dialog = await screen.findByRole('dialog', { name: /save changes before switching/i })

      await act(async () => {
        fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }))
      })

      await expect(done).resolves.toBe(true)
      expect(updatePersonal, 'Save must actually PUT the draft, not merely close the dialog').toHaveBeenCalled()
      expect(updatePersonal).toHaveBeenCalledWith(
        PERSONAL_ID,
        expect.objectContaining({ definitionJson: JSON.stringify(TWO_CHILD_DEFINITION) }),
      )
      expect(useDashboardStore.getState().isEditMode).toBe(false)
      expect(useDashboardStore.getState().isDirty).toBe(false)
      updatePersonal.mockRestore()
    })

    it('a FAILED save abandons the switch, so the work is never destroyed by an error', async () => {
      await armDirtyEditSession()
      const updatePersonal = vi
        .spyOn(apiClient.dashboards, 'updatePersonal')
        .mockRejectedValue(new Error('save failed'))
      const { done } = beginSwitchToBasic()
      const dialog = await screen.findByRole('dialog', { name: /save changes before switching/i })

      await act(async () => {
        fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }))
      })

      await expect(done).resolves.toBe(false)
      expect(useDashboardStore.getState().isDirty).toBe(true)
      expect(useDashboardStore.getState().draftDefinition).not.toBeNull()
      updatePersonal.mockRestore()
    })
  })
})

describe('DashboardPage — editing while the dashboards change elsewhere', () => {
  const personalRecord = (definitionJson: string, name = PERSONAL_NAME): Json =>
    ({ id: PERSONAL_ID, name, definitionJson, sortOrder: 0, updatedAtUtc: '2026-08-04T10:00:00Z' })
  const withText = (content: string) => JSON.stringify(definition(leaf('root', [textWidget('w1', 'Alpha', content)])))

  function served() {
    const state = {
      record: personalRecord(withText('First layout')),
      tabs: [{ dashboardId: PERSONAL_ID, dashboardType: 'personal', sortOrder: 0 }] as Json[],
      held: null as Promise<void> | null,
      failing: false,
      saved: [] as { id: string; name: string; definitionJson: string }[],
    }
    seedSession('advanced')
    serveDashboards()
    server.use(
      http.get('/api/dashboards/tabs', () => HttpResponse.json(state.tabs)),
      http.get('/api/dashboards/personal', async () => {
        await state.held
        return state.failing ? new HttpResponse(null, { status: 500 }) : HttpResponse.json([state.record])
      }),
      http.put('/api/dashboards/personal/:id', async ({ request, params }) => {
        const body = (await request.json()) as { name: string; definitionJson: string }
        state.saved.push({ id: String(params.id), ...body })
        return HttpResponse.json({ ...state.record, ...body })
      }),
    )
    return state
  }

  function hold(state: ReturnType<typeof served>) {
    let release = () => {}
    state.held = new Promise<void>((resolve) => { release = resolve })
    return release
  }

  const edit = () => screen.getByRole('button', { name: 'Edit dashboard' })

  it('does not start editing from a layout that is being read again', async () => {
    const state = served()
    mountDashboard()
    await screen.findByText('First layout')
    const release = hold(state)
    state.record = personalRecord(withText('Changed elsewhere'))

    await changesFrom()('Preferences')

    await waitFor(() => expect(edit()).toBeDisabled())
    release()
    await screen.findByText('Changed elsewhere')
    expect(edit()).toBeEnabled()
  })

  it('keeps the held layout with a way to try again when it cannot be read again', async () => {
    const state = served()
    mountDashboard()
    await screen.findByText('First layout')
    state.failing = true

    await changesFrom()('Preferences')

    const retry = await screen.findByRole('button', { name: 'Try again' }, { timeout: 10_000 })
    expect(screen.getByText('First layout')).toBeInTheDocument()
    expect(edit()).toBeDisabled()

    state.failing = false
    fireEvent.click(retry)
    await waitFor(() => expect(edit()).toBeEnabled())
  })

  it('keeps the edited layout on its own dashboard when the tabs are reordered elsewhere', async () => {
    const state = served()
    mountDashboard()
    await screen.findByText('First layout')
    await waitFor(() => expect(edit()).toBeEnabled())
    fireEvent.click(edit())
    expect(useDashboardStore.getState().isEditMode).toBe(true)
    act(() => useDashboardStore.getState().removeWidget('root', 'w1'))
    state.tabs = [
      { dashboardId: SHARED_ID, dashboardType: 'shared', sortOrder: 0 },
      { dashboardId: PERSONAL_ID, dashboardType: 'personal', sortOrder: 1 },
    ]
    state.record = personalRecord(withText('Changed elsewhere'))

    await changesFrom()('Preferences')
    await waitFor(() => expect(queryClient.getQueryData<Json[]>(queryKeys.dashboards.tabs)?.[0]?.dashboardId).toBe(SHARED_ID))

    expect(screen.queryByText('First layout')).not.toBeInTheDocument()
    expect(screen.queryByText('Shared content')).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(state.saved).toHaveLength(1))
    expect(state.saved[0].id).toBe(PERSONAL_ID)
    expect(state.saved[0].definitionJson).not.toContain('Changed elsewhere')
  })

  it('renames a tab without writing back the layout held before a change elsewhere', async () => {
    const state = served()
    mountDashboard()
    await screen.findByText('First layout')
    const release = hold(state)
    state.record = personalRecord(withText('Changed elsewhere'))
    await changesFrom()('Preferences')
    await waitFor(() => expect(edit()).toBeDisabled())

    fireEvent.doubleClick(within(screen.getByTestId(DASHBOARD_TAB_BAR_TESTID)).getByText(PERSONAL_NAME))
    const field = screen.getByDisplayValue(PERSONAL_NAME)
    fireEvent.change(field, { target: { value: 'Renamed' } })
    fireEvent.keyDown(field, { key: 'Enter' })
    release()

    await waitFor(() => expect(state.saved).toHaveLength(1))
    expect(state.saved[0]).toMatchObject({ name: 'Renamed', definitionJson: withText('Changed elsewhere') })
  })
})
