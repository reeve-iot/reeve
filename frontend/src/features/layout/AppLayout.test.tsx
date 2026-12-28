import { act, render as rtlRender, screen, waitFor, within, cleanup } from '@testing-library/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../test/userEvent'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import type { CurrentUser } from '../../contracts/generated/identity'
import { buildUser } from '../../test/fixtures'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { AppThemeProvider } from '../../lib/theme-provider'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { useAuthStore } from '../auth/authStore'
import type { ViewMode } from '../viewMode/viewMode'
import { resetViewModeStore, useViewModeStore, viewModeGuards } from '../viewMode/viewModeStore'
import { notificationCursorKey, readNotificationCursor } from '../notifications/notificationCursor'
import { AppLayout } from './AppLayout'
import { dashboardItem, navigationGroups } from './navConfig'
import { filterNavByMode } from './pluginNav'
import {
  PLUGIN_TABS,
  BLUEPRINT_TABS,
  WIDGET_TABS,
  WORKFLOW_TABS,
  ACCESS_TABS,
  LOGICAL_DEVICE_TABS,
  AUTOMATION_TABS,
} from './pageTabsConfig'

beforeAll(async () => {
  seedViewMode('advanced')
  await warmUpRoute(
    { path: '/app/dashboard', user: buildUser(['devices.view', 'scenes.control'], ['Observer']) },
    (wait) => screen.findByRole('navigation', { name: /primary navigation/i }, wait),
  )
})

function seedViewMode(mode: ViewMode) {
  useViewModeStore.setState({ mode })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () =>
      HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: mode } }),
    ),
  )
}

afterEach(() => {
  resetViewModeStore()
})

const findNav = () => screen.findByRole('navigation', { name: /primary navigation/i })

function groupHeaders(navigation: HTMLElement): string[] {
  return within(navigation)
    .queryAllByRole('button')
    .map((button) => button.textContent ?? '')
}

function navLinkNames(navigation: HTMLElement): string[] {
  return within(navigation)
    .queryAllByRole('link')
    .map((link) => link.textContent ?? '')
}

describe('AppLayout navigation', () => {
  beforeEach(() => {
    seedViewMode('advanced')
  })

  it('shows only navigation items allowed by permissions', async () => {
    const user = buildUser(['devices.view', 'scenes.control'], ['Observer'])
    await renderApp({ path: '/app/dashboard', user })

    const navigation = await findNav()

    expect(within(navigation).getByRole('link', { name: /dashboard/i })).toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: /^physical devices$/i })).not.toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: /geofences/i })).not.toBeInTheDocument()
    expect(within(navigation).getByRole('link', { name: /^scenes$/i })).toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: /integrations/i })).not.toBeInTheDocument()
  })

  it('does not offer Scenes to a user whose only device rights are devices.view and devices.control', async () => {
    await renderApp({ path: '/app/dashboard', user: buildUser(['devices.view', 'devices.control'], ['Observer']) })

    const navigation = await findNav()

    expect(within(navigation).getByRole('link', { name: /dashboard/i })).toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: /^scenes$/i })).not.toBeInTheDocument()
  })

  it('renders the Integrations group with Matter Bridge and OIDC for an integrations admin', async () => {
    const user = setupUser()
    await renderApp({ path: '/app/dashboard' })

    const navigation = await screen.findByRole('navigation', { name: /primary navigation/i })
    await user.click(await within(navigation).findByText('Integrations'))

    expect(await within(navigation).findByRole('link', { name: /matter bridge/i }))
      .toHaveAttribute('href', '/app/admin/matter-bridge')
    expect(within(navigation).getByRole('link', { name: /^oidc$/i }))
      .toHaveAttribute('href', '/app/admin/integrations/oidc')
  })

  it('shows the Matter Bridge nav item even when the component is not deployed, so it can be configured', async () => {
    const interaction = setupUser()
    const user = buildUser(undefined, ['Administrator'], { matterBridge: false })
    await renderApp({ path: '/app/dashboard', user })

    const navigation = await screen.findByRole('navigation', { name: /primary navigation/i })
    await interaction.click(await within(navigation).findByText('Integrations'))

    expect(await within(navigation).findByRole('link', { name: /^oidc$/i }))
      .toHaveAttribute('href', '/app/admin/integrations/oidc')
    expect(within(navigation).getByRole('link', { name: /matter bridge/i }))
      .toHaveAttribute('href', '/app/admin/matter-bridge')
  })

  it('shows the Matter Bridge nav item when the features block is absent', async () => {
    const interaction = setupUser()
    const user = { ...buildUser(undefined, ['Administrator']), features: undefined }
    await renderApp({ path: '/app/dashboard', user })

    const navigation = await screen.findByRole('navigation', { name: /primary navigation/i })
    await interaction.click(await within(navigation).findByText('Integrations'))

    expect(await within(navigation).findByRole('link', { name: /^oidc$/i })).toBeInTheDocument()
    expect(within(navigation).getByRole('link', { name: /matter bridge/i }))
      .toHaveAttribute('href', '/app/admin/matter-bridge')
  })

  it('shows the Matter Bridge nav item when the sidecar is deployed (features.matterBridge true)', async () => {
    const interaction = setupUser()
    const user = buildUser(undefined, ['Administrator'], { matterBridge: true })
    await renderApp({ path: '/app/dashboard', user })

    const navigation = await screen.findByRole('navigation', { name: /primary navigation/i })
    await interaction.click(await within(navigation).findByText('Integrations'))

    expect(await within(navigation).findByRole('link', { name: /matter bridge/i }))
      .toHaveAttribute('href', '/app/admin/matter-bridge')
  })

  it('hides the baby monitor without the household switch or the manage permission, shows it with both', async () => {
    const featureOff = buildUser(['automations.manage', 'babymonitor.manage'], ['Power User'], {
      matterBridge: false,
      babyMonitor: false,
    })
    await renderApp({ path: '/app/dashboard', user: featureOff })
    const navFeatureOff = await findNav()
    expect(within(navFeatureOff).getByRole('link', { name: /workflows/i })).toBeInTheDocument()
    expect(within(navFeatureOff).queryByRole('link', { name: /baby monitor/i })).not.toBeInTheDocument()
    cleanup()

    const noPermission = buildUser(['automations.manage'], ['Power User'], {
      matterBridge: false,
      babyMonitor: true,
    })
    await renderApp({ path: '/app/dashboard', user: noPermission })
    const navNoPermission = await findNav()
    expect(within(navNoPermission).getByRole('link', { name: /workflows/i })).toBeInTheDocument()
    expect(within(navNoPermission).queryByRole('link', { name: /baby monitor/i })).not.toBeInTheDocument()
    cleanup()

    const both = buildUser(['automations.manage', 'babymonitor.manage'], ['Power User'], {
      matterBridge: false,
      babyMonitor: true,
    })
    await renderApp({ path: '/app/dashboard', user: both })
    const navBoth = await findNav()
    expect(await within(navBoth).findByRole('link', { name: /baby monitor/i }))
      .toHaveAttribute('href', '/app/baby-monitor')
  })

  it('renders a plugin-contributed nav entry linking to its view route', async () => {
    server.use(
      http.get('/api/plugins/navigation', () =>
        HttpResponse.json([
          {
            instanceId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
            pluginTypeId: 'matter',
            label: 'Matter Hub',
            viewId: 'status',
            icon: 'Hub',
          },
        ]),
      ),
    )

    const user = setupUser()
    await renderApp({ path: '/app/dashboard' })

    const navigation = await screen.findByRole('navigation', { name: /primary navigation/i })
    await user.click(await within(navigation).findByText('Plugins'))

    const link = await within(navigation).findByRole('link', { name: /matter hub/i })
    expect(link).toHaveAttribute(
      'href',
      '/app/admin/plugins/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/view/status',
    )
  })

  it('does not fetch or render plugin nav entries for a user without integrations.manage', async () => {
    let navFetched = false
    server.use(
      http.get('/api/plugins/navigation', () => {
        navFetched = true
        return HttpResponse.json([
          {
            instanceId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
            pluginTypeId: 'matter',
            label: 'Matter Hub',
            viewId: 'status',
          },
        ])
      }),
    )

    const user = buildUser(['devices.view'], ['Observer'])
    await renderApp({ path: '/app/dashboard', user })

    const navigation = await screen.findByRole('navigation', { name: /primary navigation/i })
    expect(within(navigation).queryByRole('link', { name: /matter hub/i })).not.toBeInTheDocument()
    expect(navFetched).toBe(false)
  })

  it('clears the session and returns to login after a successful logout', async () => {
    const user = setupUser()
    await renderApp({ path: '/app/dashboard' })

    await user.click(await screen.findByRole('button', { name: /sign out/i }))

    await waitFor(() => {
      expect(screen.getByRole('heading', { name: /sign in to reeve/i })).toBeInTheDocument()
    })
  })

  it('tears down the view-mode session on logout, not just the auth store', async () => {
    const user = setupUser()
    seedViewMode('advanced')
    await renderApp({ path: '/app/dashboard' })
    await waitFor(() => expect(viewModeGuards.hasReconciled).toBe(true))
    viewModeGuards.hasDeferredWrite = true

    await user.click(await screen.findByRole('button', { name: /sign out/i }))

    await waitFor(() => {
      expect(screen.getByRole('heading', { name: /sign in to reeve/i })).toBeInTheDocument()
    })
    expect(viewModeGuards).toEqual({
      hasReconciled: false,
      userInteracted: false,
      hasDeferredWrite: false,
    })
    expect(useViewModeStore.getState().mode).toBe('basic')
    expect(queryClient.getQueryData(queryKeys.userPreferences.me)).toBeUndefined()
  })

  it('still clears the session when the logout request fails', async () => {
    const user = setupUser()
    server.use(
      http.post('/api/auth/logout', () =>
        HttpResponse.json({ title: 'Gateway error', detail: 'Logout broker unavailable.', status: 502 }, { status: 502 }),
      ),
    )

    await renderApp({ path: '/app/dashboard' })

    await user.click(await screen.findByRole('button', { name: /sign out/i }))

    await waitFor(() => {
      expect(screen.getByRole('heading', { name: /sign in to reeve/i })).toBeInTheDocument()
    })
  })

  it('clears the previous user’s data out of the shared query cache on logout', async () => {
    const user = setupUser()
    await renderApp({ path: '/app/dashboard' })
    await screen.findByRole('button', { name: /sign out/i })

    const MARKER = 'device-of-operator-a'
    queryClient.setQueryData(queryKeys.typedDevices, [{ id: MARKER, friendlyName: 'A private device' }])
    queryClient.setQueryData(queryKeys.userPreferences.me, {
      favoriteDeviceIds: [MARKER],
      customProperties: { viewMode: 'advanced' },
    })

    await user.click(screen.getByRole('button', { name: /sign out/i }))

    await waitFor(() => {
      expect(screen.getByRole('heading', { name: /sign in to reeve/i })).toBeInTheDocument()
    })

    const survivors = queryClient
      .getQueryCache()
      .getAll()
      .filter((query) => JSON.stringify(query.state.data ?? null).includes(MARKER))
      .map((query) => JSON.stringify(query.queryKey))
    expect(survivors).toEqual([])
  })
})

describe('AppLayout view mode (basic-advanced-view-mode)', () => {
  const viewModeGroups = () => screen.queryAllByRole('group', { name: 'View mode' })

  it('Advanced nav unchanged', async () => {
    seedViewMode('advanced')
    await renderApp({ path: '/app/dashboard' })

    const navigation = await findNav()

    expect(within(navigation).getByRole('link', { name: /dashboard/i })).toBeInTheDocument()
    expect(within(navigation).getByRole('link', { name: /^physical devices$/i })).toBeInTheDocument()
    expect(within(navigation).getByRole('link', { name: /logical devices/i })).toBeInTheDocument()
    expect(within(navigation).getByRole('link', { name: /^scenes$/i })).toBeInTheDocument()
    expect(within(navigation).getByRole('link', { name: /^household$/i })).toBeInTheDocument()
    expect(within(navigation).getByRole('link', { name: /^automations$/i })).toBeInTheDocument()
    expect(within(navigation).getByRole('link', { name: /^geofences$/i })).toBeInTheDocument()
    expect(within(navigation).getByRole('link', { name: /^workflows$/i })).toBeInTheDocument()
    expect(groupHeaders(navigation)).toEqual([
      'Home control',
      'Extensions',
      'Integrations',
      'Access',
      'System',
    ])
  })

  it('basic shows only the Basic set; no Plugins group', async () => {
    server.use(
      http.get('/api/plugins/navigation', () =>
        HttpResponse.json([
          {
            instanceId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
            pluginTypeId: 'matter',
            label: 'Matter Hub',
            viewId: 'status',
            icon: 'Hub',
          },
        ]),
      ),
    )
    seedViewMode('basic')
    await renderApp({ path: '/app/dashboard' })

    const navigation = await findNav()

    expect(within(navigation).getByRole('link', { name: /dashboard/i })).toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: /^physical devices$/i })).not.toBeInTheDocument()
    expect(within(navigation).getByRole('link', { name: /^scenes$/i })).toBeInTheDocument()
    expect(within(navigation).getByRole('link', { name: /^automations$/i })).toBeInTheDocument()

    expect(within(navigation).queryByRole('link', { name: /logical devices/i })).not.toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: /^household$/i })).not.toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: /^geofences$/i })).not.toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: /^workflows$/i })).not.toBeInTheDocument()

    expect(groupHeaders(navigation)).toEqual([])
    expect(navLinkNames(navigation)).toEqual(['Start', 'Dashboard', 'Scenes', 'Automations', 'Map', 'Energy'])
    expect(within(navigation).queryByText('Plugins')).not.toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: /matter hub/i })).not.toBeInTheDocument()

    expect(screen.getAllByRole('group', { name: 'View mode' })).toHaveLength(2)
  })

  it('an integrations.manage user in Basic sees no Plugins group', async () => {
    server.use(
      http.get('/api/plugins/navigation', () =>
        HttpResponse.json([
          {
            instanceId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
            pluginTypeId: 'matter',
            label: 'Matter Hub',
            viewId: 'status',
            icon: 'Hub',
          },
        ]),
      ),
    )
    seedViewMode('basic')
    await renderApp({
      path: '/app/dashboard',
      user: buildUser(['devices.view', 'devices.control', 'integrations.manage'], ['Operator']),
    })

    const navigation = await findNav()

    expect(within(navigation).queryByText('Plugins')).not.toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: /matter hub/i })).not.toBeInTheDocument()
    expect(within(navigation).queryByText('Integrations')).not.toBeInTheDocument()
    expect(within(navigation).queryByText('Extensions')).not.toBeInTheDocument()
  })

  it('mode filter runs before permission filter', async () => {
    seedViewMode('basic')
    await renderApp({ path: '/app/dashboard' })

    let navigation = await findNav()
    expect(within(navigation).queryByRole('link', { name: /^household$/i })).not.toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: /^workflows$/i })).not.toBeInTheDocument()
    expect(groupHeaders(navigation)).toEqual([])
    expect(navLinkNames(navigation)).toEqual(['Start', 'Dashboard', 'Scenes', 'Automations', 'Map', 'Energy'])

    cleanup()

    seedViewMode('advanced')
    await renderApp({
      path: '/app/dashboard',
      user: buildUser(['devices.view', 'devices.control', 'integrations.manage'], ['Operator']),
    })

    navigation = await findNav()
    expect(within(navigation).getByRole('link', { name: /^physical devices$/i })).toBeInTheDocument()
    expect(within(navigation).getByRole('link', { name: /^logical devices$/i })).toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: /^household$/i })).not.toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: /^workflows$/i })).not.toBeInTheDocument()
    expect(groupHeaders(navigation)).toEqual([
      'Home control',
      'Extensions',
      'Integrations',
      'Access',
      'System',
    ])
  })

  it('hides /app/devices in Basic while Start still reaches every device', async () => {
    seedViewMode('basic')
    await renderApp({
      path: '/app',
      user: buildUser(['devices.view', 'devices.control', 'scenes.control'], ['Household Member']),
    })

    const navigation = await findNav()

    expect(within(navigation).queryByRole('link', { name: /^physical devices$/i })).not.toBeInTheDocument()
    expect(within(navigation).getByRole('link', { name: /^scenes$/i })).toBeInTheDocument()

    const tiles = await screen.findAllByTestId('basic-device-tile')
    expect(tiles.length).toBeGreaterThan(0)
  })

  it('logical-devices absent in Basic, present in Advanced', async () => {
    seedViewMode('basic')
    await renderApp({ path: '/app/dashboard' })

    let navigation = await findNav()
    expect(within(navigation).queryByRole('link', { name: /logical devices/i })).not.toBeInTheDocument()

    cleanup()

    seedViewMode('advanced')
    await renderApp({ path: '/app/dashboard' })

    navigation = await findNav()
    expect(within(navigation).getByRole('link', { name: /logical devices/i })).toHaveAttribute(
      'href',
      '/app/logical-devices',
    )
  })

  it('ViewModeToggle precedes ThemeModeToggle at both sites', async () => {
    seedViewMode('basic')
    await renderApp({ path: '/app/dashboard' })

    await findNav()

    const themeToggles = await screen.findAllByRole('button', { name: /toggle color scheme/i })
    expect(themeToggles).toHaveLength(2)
    expect(viewModeGroups()).toHaveLength(2)

    for (const themeToggle of themeToggles) {
      const previous = themeToggle.previousElementSibling
      expect(previous).not.toBeNull()
      expect(previous).toHaveAttribute('role', 'group')
      expect(previous).toHaveAttribute('aria-label', 'View mode')
      expect(within(previous as HTMLElement).getByRole('button', { name: 'Basic view' })).toBeInTheDocument()
      expect(within(previous as HTMLElement).getByRole('button', { name: 'Advanced view' })).toBeInTheDocument()
    }
  })

  for (const permission of ['users.manage', 'roles.manage'] as const) {
    it(`a ${permission}-only user gets the toggle while Users & Roles is hidden in Basic`, async () => {
      seedViewMode('basic')
      await renderApp({ path: '/app/dashboard', user: buildUser([permission], ['User Admin']) })

      const navigation = await findNav()

      expect(within(navigation).queryByRole('link', { name: /users & roles/i })).not.toBeInTheDocument()
      expect(within(navigation).queryByText('Access')).not.toBeInTheDocument()
      expect(viewModeGroups()).toHaveLength(2)
    })
  }

  it('a devices.view-only user has no toggle', async () => {
    seedViewMode('basic')
    await renderApp({
      path: '/app/dashboard',
      user: buildUser(['devices.view'], ['Observer']),
    })

    await findNav()

    expect(viewModeGroups()).toHaveLength(0)
    expect(screen.queryByRole('button', { name: 'Basic view' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Advanced view' })).not.toBeInTheDocument()
    expect(await screen.findAllByRole('button', { name: /toggle color scheme/i })).toHaveLength(2)
  })
})

describe('nav tab config permission codes ⊆ PermissionCodes', () => {
  const KNOWN_PERMISSION_CODES = new Set<string>([
    'rooms.view',
    'rooms.manage',
    'devices.view',
    'devices.control',
    'devices.manage',
    'users.manage',
    'roles.manage',
    'permissions.view',
    'integrations.manage',
    'integrations.read',
    'integrations.view',
    'audit.view',
    'automations.manage',
    'scenes.manage',
    'home.manage',
    'utility.view',
    'utility.manage',
    'dashboards.view',
    'dashboards.edit',
    'dashboards.manage',
    'notifications.send',
    'blueprints.repositories.manage',
    'blueprints.install',
    'widgets.repositories.manage',
    'widgets.install',
    'workflows.versions.rollback',
    'workflows.scripting',
    'helpers.manage',
  ])

  const ALL_TAB_CONFIGS = [
    ...PLUGIN_TABS,
    ...BLUEPRINT_TABS,
    ...WIDGET_TABS,
    ...WORKFLOW_TABS,
    ...ACCESS_TABS,
    ...LOGICAL_DEVICE_TABS,
    ...AUTOMATION_TABS,
  ]

  it('every requiredPermissions code in pageTabsConfig is a known PermissionCodes member', () => {
    const unknown: string[] = []
    for (const tab of ALL_TAB_CONFIGS) {
      for (const code of tab.requiredPermissions ?? []) {
        if (!KNOWN_PERMISSION_CODES.has(code)) {
          unknown.push(`${tab.label} → '${code}'`)
        }
      }
    }
    expect(
      unknown,
      `Unknown permission codes found in nav tab config (not in PermissionCodes.cs): ${unknown.join(', ')}`,
    ).toHaveLength(0)
  })
})

const ALL_STATIC_NAV_FEATURES: NonNullable<CurrentUser['features']> = {
  matterBridge: true,
  ...Object.fromEntries(
    navigationGroups
      .flatMap((group) => group.items)
      .map((item) => item.requiredFeature)
      .filter((feature): feature is NonNullable<typeof feature> => feature !== undefined)
      .map((feature) => [feature, true]),
  ),
}

describe('AppLayout nav config extraction', () => {
  const allStaticNavPermissions = [
    ...(dashboardItem.requiredPermissions ?? []),
    ...navigationGroups.flatMap((group) =>
      group.items.flatMap((item) => item.requiredPermissions ?? []),
    ),
  ]

  it('renders exactly the groups and items held in navConfig, in navConfig order', async () => {
    seedViewMode('advanced')
    await renderApp({
      path: '/app/dashboard',
      user: buildUser(allStaticNavPermissions, ['Administrator'], ALL_STATIC_NAV_FEATURES),
    })

    const navigation = await findNav()

    expect(groupHeaders(navigation)).toEqual([
      'Home control',
      'Energy',
      'Extensions',
      'Integrations',
      'Access',
      'System',
    ])
    expect(groupHeaders(navigation)).toEqual(navigationGroups.map((group) => group.label))

    const homeControl = filterNavByMode(navigationGroups, 'advanced')[0]
    expect(homeControl.label).toBe('Home control')
    expect(homeControl.items.length).toBeLessThan(navigationGroups[0].items.length)
    for (const item of homeControl.items) {
      expect(
        within(navigation).getByRole('link', { name: item.label }),
        `nav item '${item.label}' from navConfig is not rendered`,
      ).toHaveAttribute('href', item.to)
    }

    expect(within(navigation).getByRole('link', { name: dashboardItem.label })).toHaveAttribute(
      'href',
      dashboardItem.to,
    )
  })
})

function renderLayoutAt(path: string, user: CurrentUser) {
  useAuthStore.setState({ user, status: 'authenticated' })
  return rtlRender(
    <AppThemeProvider>
      <QueryClientProvider client={queryClient}>
        <MemoryRouter initialEntries={[path]}>
          <AppLayout />
        </MemoryRouter>
      </QueryClientProvider>
    </AppThemeProvider>,
  )
}

const ALL_STATIC_NAV_PERMISSIONS = [
  ...(dashboardItem.requiredPermissions ?? []),
  ...navigationGroups.flatMap((group) => group.items.flatMap((item) => item.requiredPermissions ?? [])),
]

const ALL_NAV_ITEMS = navigationGroups.flatMap((group) => group.items)
const ALL_NAV_TARGETS = ALL_NAV_ITEMS.map((item) => item.to)
const MATCH_PATH_CASES = ALL_NAV_ITEMS.filter((item) => item.matchPaths)
  .flatMap((item) => item.matchPaths!.flatMap((base) => [base, `${base}/child-route`].map((path) => [item.label, path] as const)))
const PREFIX_CASES = ALL_NAV_ITEMS.filter((item) => !item.matchPaths && !item.exact && !item.basicOnly)
  .map((item) => [item.label, `${item.to}/child-route`] as const)
const START_CHILD_ROUTES = ['/app/energy/detail', '/app/devices/some-device-id', '/app/admin/plugins']

describe('AppLayout — Basic-only nav items', () => {
  describe('the Start item is exact', () => {
    it('is asserted over a domain that holds the destinations at stake', () => {
      expect(ALL_NAV_TARGETS, 'Start must be in the domain it is asserted over').toContain('/app')
      expect(ALL_NAV_TARGETS, 'the new Basic energy destination must be in the domain').toContain('/app/energy')
      expect(MATCH_PATH_CASES.length, 'the matchPaths population must not be empty').toBeGreaterThan(0)
    })

    it.each(ALL_NAV_TARGETS)('is active on its own route only: %s', async (path) => {
      seedViewMode('basic')
      renderLayoutAt(path, buildUser(['devices.view', 'devices.control', 'scenes.control'], ['Household Member']))

      const start = within(await findNav()).getByRole('link', { name: 'Start' })

      if (path === '/app') {
        expect(start, 'Start must be active on its own route').toHaveClass('active')
      } else {
        expect(start, `Start must NOT be active on ${path} — /app prefixes every route`).not.toHaveClass('active')
      }
    })

    it.each(START_CHILD_ROUTES)('is not active on the child route %s', async (path) => {
      seedViewMode('basic')
      renderLayoutAt(path, buildUser(['devices.view', 'devices.control', 'scenes.control'], ['Household Member']))

      expect(within(await findNav()).getByRole('link', { name: 'Start' })).not.toHaveClass('active')
    })
  })

  describe('prefix matching is unchanged for every other item', () => {
    const admin = () => buildUser(ALL_STATIC_NAV_PERMISSIONS, ['Administrator'], ALL_STATIC_NAV_FEATURES)

    it.each(MATCH_PATH_CASES)("keeps '%s' highlighted on %s", async (label, path) => {
      seedViewMode('advanced')
      renderLayoutAt(path, admin())

      expect(within(await findNav()).getByRole('link', { name: label })).toHaveClass('active')
    })

    it.each(PREFIX_CASES)("keeps '%s' highlighted on %s", async (label, path) => {
      seedViewMode('advanced')
      renderLayoutAt(path, admin())

      expect(within(await findNav()).getByRole('link', { name: label })).toHaveClass('active')
    })
  })

  it('Basic reaches the energy overview, Advanced keeps the utility group and redirects the route', async () => {
    const stubAnalytics = () =>
      server.use(http.get('/api/analytics/properties', () => HttpResponse.json([])))

    stubAnalytics()
    seedViewMode('basic')
    const resident = buildUser(['devices.view', 'devices.control', 'scenes.control'], ['Household Member'])
    await renderApp({ path: '/app', user: resident })

    let navigation = await findNav()
    expect(within(navigation).getByRole('link', { name: 'Energy' })).toHaveAttribute('href', '/app/energy')
    expect(within(navigation).getByRole('link', { name: 'Start' })).toHaveAttribute('href', '/app')
    expect(groupHeaders(navigation)).toEqual([])
    expect(navLinkNames(navigation)).toEqual(['Start', 'Dashboard', 'Scenes', 'Map', 'Energy'])

    cleanup()

    stubAnalytics()
    seedViewMode('basic')
    await renderApp({ path: '/app/energy', user: resident })

    expect(await screen.findByText('Current draw')).toBeInTheDocument()

    cleanup()

    stubAnalytics()
    seedViewMode('advanced')
    const admin = buildUser(ALL_STATIC_NAV_PERMISSIONS, ['Administrator'])
    const { router } = await renderApp({ path: '/app/energy', user: admin })

    await waitFor(() => expect(router.state.location.pathname).toBe('/app/dashboard'))
    expect(screen.queryByText('Current draw')).not.toBeInTheDocument()

    navigation = await findNav()
    expect(within(navigation).queryByRole('link', { name: 'Energy' })).not.toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: 'Start' })).not.toBeInTheDocument()

    const interaction = setupUser()
    await interaction.click(await within(navigation).findByText('Energy'))
    expect(await within(navigation).findByRole('link', { name: /utility meters/i })).toHaveAttribute(
      'href',
      '/app/utility/meters',
    )
    expect(within(navigation).getByRole('link', { name: /tariff plans/i })).toHaveAttribute(
      'href',
      '/app/utility/tariffs',
    )

    cleanup()

    stubAnalytics()
    seedViewMode('advanced')
    expect(useViewModeStore.getState().mode, 'the RAW store must say advanced for this arm').toBe('advanced')
    const { router: clampedRouter } = await renderApp({ path: '/app/energy', user: resident })

    expect(await screen.findByText('Current draw')).toBeInTheDocument()
    expect(clampedRouter.state.location.pathname).toBe('/app/energy')
  }, 60_000)
})

describe('automation notification toast: camera media', () => {
  const DEVICE = '6f4d2b10-0000-4000-8000-000000000001'
  const DETECTION = '1755940123.456789-abc123'

  function notify(cameraMedia: unknown) {
    window.dispatchEvent(new CustomEvent('reeve:notification', {
      detail: { title: 'Gate', message: 'Someone is at the gate.', level: 'warning', timestamp: '2026-08-31T10:00:00Z', cameraMedia },
    }))
  }

  it('shows the detection the notification names', async () => {
    await renderApp({ path: '/app/dashboard' })

    notify({ deviceId: DEVICE, eventId: DETECTION, kind: 'Snapshot' })

    const picture = await screen.findByTestId('camera-event-snapshot')
    expect(picture).toHaveAttribute(
      'src', `/api/devices/${DEVICE}/camera/events/${DETECTION}/snapshot.jpg`)
  }, 60_000)

  it('shows text only for a notification about nothing visual', async () => {
    await renderApp({ path: '/app/dashboard' })

    notify(null)

    expect(await screen.findByText('Someone is at the gate.')).toBeInTheDocument()
    expect(screen.queryByTestId('camera-event-snapshot')).not.toBeInTheDocument()
    expect(screen.queryByTestId('camera-event-clip')).not.toBeInTheDocument()
  }, 60_000)
})

describe('messages missed while offline', () => {
  const missed = { id: 8, title: 'Washer', message: 'The laundry is done.', level: 'info', createdAtUtc: '2026-08-31T10:00:00Z' }

  function serveNotifications() {
    server.use(http.get('/api/notifications', ({ request }) =>
      HttpResponse.json(new URL(request.url).searchParams.has('after')
        ? { items: [missed], latestId: 8 }
        : { items: [], latestId: 7 })))
  }

  it('shows a missed message once the notification on screen is closed', async () => {
    const interaction = setupUser()
    const user = buildUser()
    window.localStorage.setItem(notificationCursorKey(user.id), JSON.stringify({ latestId: 7, seenIds: [] }))
    serveNotifications()
    renderLayoutAt('/app/dashboard', user)
    act(() => {
      window.dispatchEvent(new CustomEvent('reeve:notification', {
        detail: { title: 'Gate', message: 'Someone is at the gate.', level: 'warning', timestamp: '2026-08-31T12:00:00Z' },
      }))
    })
    await waitFor(() => expect(readNotificationCursor(user.id).latestId).toBe(8))
    expect(screen.queryByText('The laundry is done.')).not.toBeInTheDocument()

    await interaction.click(screen.getByRole('button', { name: 'Close' }))

    expect(await screen.findByText('The laundry is done.')).toBeInTheDocument()
  })

  it('forgets where the user had read to when they sign out', async () => {
    const interaction = setupUser()
    const user = buildUser()
    serveNotifications()
    renderLayoutAt('/app/dashboard', user)
    await waitFor(() => expect(readNotificationCursor(user.id).latestId).toBe(7))

    await interaction.click(screen.getByRole('button', { name: 'Sign out' }))

    await waitFor(() => expect(readNotificationCursor(user.id).latestId).toBeUndefined())
  })
})

describe('AppLayout — phone bottom navigation', () => {
  function stubViewport(phone: boolean) {
    vi.stubGlobal('matchMedia', (query: string) => ({
      matches: phone && query.includes('max-width'),
      media: query,
      addEventListener: () => {},
      removeEventListener: () => {},
      addListener: () => {},
      removeListener: () => {},
    }))
  }
  afterEach(() => vi.unstubAllGlobals())

  const resident = () => buildUser(['devices.view', 'devices.control', 'scenes.control'], ['Household Member'])
  const barLinks = async () =>
    within(await screen.findByTestId('basic-bottom-nav')).getAllByRole('link').map((link) => link.textContent)

  it('offers a resident the places they may see, and More', async () => {
    stubViewport(true)
    seedViewMode('basic')
    renderLayoutAt('/app', resident())

    expect(await barLinks()).toEqual(['Start', 'Scenes', 'Energy'])
    expect(within(screen.getByTestId('basic-bottom-nav')).getByRole('button', { name: 'More' })).toBeInTheDocument()
  })

  it('adds Automations for someone who may manage them', async () => {
    stubViewport(true)
    seedViewMode('basic')
    renderLayoutAt('/app', buildUser(undefined, ['Administrator']))

    expect(await barLinks()).toEqual(['Start', 'Scenes', 'Automations', 'Energy'])
  })

  it('is absent in Advanced', async () => {
    stubViewport(true)
    seedViewMode('advanced')
    renderLayoutAt('/app/dashboard', buildUser(undefined, ['Administrator']))

    await findNav()
    expect(screen.queryByTestId('basic-bottom-nav')).not.toBeInTheDocument()
  })

  it('is absent from a wider window', async () => {
    stubViewport(false)
    seedViewMode('basic')
    renderLayoutAt('/app', resident())

    await findNav()
    expect(screen.queryByTestId('basic-bottom-nav')).not.toBeInTheDocument()
  })

  it('moves focus into the navigation from More and back when it closes', async () => {
    const user = setupUser()
    stubViewport(true)
    seedViewMode('basic')
    renderLayoutAt('/app', resident())
    const more = within(await screen.findByTestId('basic-bottom-nav')).getByRole('button', { name: 'More' })

    await user.click(more)
    expect(more).toHaveAttribute('aria-expanded', 'true')
    expect(within(await findNav()).getAllByRole('link')[0]).toHaveFocus()

    await user.keyboard('{Escape}')
    expect(more).toHaveAttribute('aria-expanded', 'false')
    expect(more).toHaveFocus()
  })

  it('shows only More as active while the navigation is open on a page the bar lists', async () => {
    const user = setupUser()
    stubViewport(true)
    seedViewMode('basic')
    renderLayoutAt('/app', resident())
    const bar = within(await screen.findByTestId('basic-bottom-nav'))
    const activeEntries = () => bar.getAllByRole('link').concat(bar.getAllByRole('button')).filter((e) => e.dataset.active === 'true')

    expect(activeEntries().map((e) => e.textContent)).toEqual(['Start'])

    await user.click(bar.getByRole('button', { name: 'More' }))
    expect(activeEntries().map((e) => e.textContent)).toEqual(['More'])
  })

  it('moves focus to the page content when a link is followed from the navigation More opened', async () => {
    const user = setupUser()
    stubViewport(true)
    seedViewMode('basic')
    renderLayoutAt('/app', resident())
    await user.click(within(await screen.findByTestId('basic-bottom-nav')).getByRole('button', { name: 'More' }))

    const target = within(await findNav())
      .getAllByRole('link')
      .find((link) => link.getAttribute('aria-current') !== 'page')!
    await user.click(target)

    await waitFor(() => expect(document.getElementById('main-content')).toHaveFocus())
    expect(within(screen.getByTestId('basic-bottom-nav')).getByRole('button', { name: 'More' })).not.toHaveFocus()
  })
})
