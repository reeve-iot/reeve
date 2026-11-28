import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../test/userEvent'
import { MemoryRouter, useLocation } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import type { UserPreferencesResponse } from '../contracts/generated/dashboards'
import { apiClient } from '../lib/api'
import { useAuthStore } from '../features/auth/authStore'
import type { NavigationGroup, NavigationItem } from '../features/layout/pluginNav'
import { resetViewModeStore, useViewModeStore } from '../features/viewMode/viewModeStore'
import { buildUser } from '../test/fixtures'
import { ViewModeToggle } from './ViewModeToggle'

function createMemoryStorage(): Storage {
  const map = new Map<string, string>()
  return {
    get length() {
      return map.size
    },
    clear: () => map.clear(),
    getItem: (key: string) => (map.has(key) ? (map.get(key) as string) : null),
    key: (index: number) => Array.from(map.keys())[index] ?? null,
    removeItem: (key: string) => {
      map.delete(key)
    },
    setItem: (key: string, value: string) => {
      map.set(key, value)
    },
  }
}

function createClient() {
  return new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
}

const prefs = (customProperties: Record<string, unknown>): UserPreferencesResponse => ({
  favoriteDeviceIds: [],
  customProperties,
})

const item = (to: string, label: string, extra: Partial<NavigationItem> = {}): NavigationItem => ({
  to,
  label,
  icon: null,
  ...extra,
})

const dashboardItem: NavigationItem = item('/app/dashboard', 'Dashboard', {
  requiredPermissions: ['rooms.view', 'devices.view'],
})

const navGroups: NavigationGroup[] = [
  {
    label: 'Home',
    items: [item('/app/devices', 'Devices', { requiredPermissions: ['devices.view'] })],
  },
  {
    label: 'System',
    items: [
      item('/app/admin/plugins', 'Integrations', {
        basicHidden: true,
        advancedOnly: true,
        requiredPermissions: ['integrations.manage'],
      }),
      item('/app/logical-devices', 'Logical Devices', { basicHidden: true, advancedOnly: true }),
    ],
  },
]

function signInOperator() {
  useAuthStore.getState().setAuthenticated(buildUser(['devices.view', 'integrations.manage']))
}

function signInResident() {
  useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
}

function renderToggle(initialPath = '/app/devices', compact = false) {
  const seen: string[] = []
  const view = render(
    <MemoryRouter initialEntries={[initialPath]}>
      <QueryClientProvider client={createClient()}>
        <ViewModeToggle navGroups={navGroups} dashboardItem={dashboardItem} compact={compact} />
        <LocationProbe onLocation={(path) => seen.push(path)} />
      </QueryClientProvider>
    </MemoryRouter>,
  )
  return { ...view, path: () => seen[seen.length - 1] }
}

function LocationProbe({ onLocation }: { onLocation: (path: string) => void }) {
  const location = useLocation()
  onLocation(location.pathname)
  return null
}

const serverBag = { viewMode: 'basic', onboarding: { checklistDismissed: true } }

function stubPreferences() {
  const read = vi
    .spyOn(apiClient.users, 'getMyPreferences')
    .mockResolvedValue(prefs({ ...serverBag }))
  const write = vi
    .spyOn(apiClient.users, 'updateMyPreferences')
    .mockImplementation(async (request) => prefs({ ...serverBag, ...request.customProperties }))
  return { read, write }
}

const basicButton = () => screen.getByRole('button', { name: 'Basic view' })
const advancedButton = () => screen.getByRole('button', { name: 'Advanced view' })

describe('ViewModeToggle', () => {
  let storage: Storage

  beforeEach(() => {
    storage = createMemoryStorage()
    vi.stubGlobal('localStorage', storage)
    resetViewModeStore()
    signInOperator()
  })

  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  describe('renders/empty', () => {
    it('renders empty DOM for a devices.view-only user', async () => {
      const { read } = stubPreferences()
      signInResident()

      const { container } = renderToggle()

      await waitFor(() => expect(read).toHaveBeenCalled())
      expect(container).toBeEmptyDOMElement()
      expect(screen.queryByRole('group', { name: 'View mode' })).toBeNull()
      expect(screen.queryByRole('button', { name: 'Basic view' })).toBeNull()
      expect(screen.queryByRole('button', { name: 'Advanced view' })).toBeNull()
    })

    it('renders empty DOM even when the store already holds advanced', async () => {
      const { read } = stubPreferences()
      signInResident()
      useViewModeStore.getState().setMode('advanced')

      const { container } = renderToggle()

      await waitFor(() => expect(read).toHaveBeenCalled())
      expect(container).toBeEmptyDOMElement()
    })

    it('renders the segmented Basic | Advanced control for a qualifying operator', async () => {
      stubPreferences()

      renderToggle()

      const group = await screen.findByRole('group', { name: 'View mode' })
      const segments = screen.getAllByRole('button')
      expect(segments).toHaveLength(2)
      expect(segments.map((b) => b.textContent)).toEqual(['Basic', 'Advanced'])
      expect(group).toContainElement(segments[0])
      expect(group).toContainElement(segments[1])
      await waitFor(() => expect(basicButton()).toHaveAttribute('aria-pressed', 'true'))
      expect(advancedButton()).toHaveAttribute('aria-pressed', 'false')
    })
  })

  describe('compact top-bar placement', () => {
    function stubNarrowViewport(narrow: boolean) {
      vi.stubGlobal(
        'matchMedia',
        (query: string) => ({
          matches: narrow,
          media: query,
          addEventListener: () => {},
          removeEventListener: () => {},
          addListener: () => {},
          removeListener: () => {},
        }),
      )
    }

    it('shows icons without words on a narrow viewport, still named and still switching', async () => {
      const { write } = stubPreferences()
      stubNarrowViewport(true)
      const user = setupUser()

      renderToggle('/app/devices', true)

      await waitFor(() => expect(basicButton()).toHaveAttribute('aria-pressed', 'true'))
      expect(basicButton()).toHaveTextContent('')
      expect(advancedButton()).toHaveTextContent('')
      await user.click(advancedButton())

      await waitFor(() => expect(advancedButton()).toHaveAttribute('aria-pressed', 'true'))
      await waitFor(() => expect(write).toHaveBeenCalled())
    })

    it('names the icon-only segments in a tooltip on hover', async () => {
      stubPreferences()
      stubNarrowViewport(true)
      const user = setupUser()

      renderToggle('/app/devices', true)

      await user.hover(await screen.findByRole('button', { name: 'Advanced view' }))
      expect(await screen.findByRole('tooltip')).toHaveTextContent('Advanced view')
    })

    it('keeps the words on a wider viewport', async () => {
      stubPreferences()
      stubNarrowViewport(false)

      renderToggle('/app/devices', true)

      await waitFor(() => expect(basicButton()).toHaveTextContent('Basic'))
      expect(advancedButton()).toHaveTextContent('Advanced')
    })
  })

  describe('ARIA role/name + keyboard', () => {
    it('exposes the group "View mode" and segments "Basic view"/"Advanced view" by role and name', async () => {
      stubPreferences()

      renderToggle()

      expect(await screen.findByRole('group', { name: 'View mode' })).toBeInTheDocument()
      expect(basicButton()).toBeInTheDocument()
      expect(advancedButton()).toBeInTheDocument()
      expect(basicButton()).toHaveTextContent('Basic')
      expect(advancedButton()).toHaveTextContent('Advanced')
    })

    it('is operable from the keyboard alone — tab to a segment and press Enter', async () => {
      const { write } = stubPreferences()
      const user = setupUser()

      renderToggle()
      await screen.findByRole('group', { name: 'View mode' })
      await waitFor(() => expect(basicButton()).toHaveAttribute('aria-pressed', 'true'))

      await user.tab()
      expect(basicButton()).toHaveFocus()
      await user.keyboard('{ArrowRight}')
      expect(advancedButton()).toHaveFocus()

      await user.keyboard('{Enter}')

      await waitFor(() => expect(advancedButton()).toHaveAttribute('aria-pressed', 'true'))
      expect(basicButton()).toHaveAttribute('aria-pressed', 'false')
      expect(useViewModeStore.getState().mode).toBe('advanced')
      await waitFor(() => expect(write).toHaveBeenCalled())
    })

    it('activates the focused segment with Space, not just Enter', async () => {
      const { write } = stubPreferences()
      const user = setupUser()

      renderToggle()
      await screen.findByRole('group', { name: 'View mode' })
      await waitFor(() => expect(basicButton()).toHaveAttribute('aria-pressed', 'true'))

      await user.tab()
      expect(basicButton()).toHaveFocus()
      await user.keyboard('{ArrowRight}')
      expect(advancedButton()).toHaveFocus()

      await user.keyboard(' ')

      await waitFor(() => expect(advancedButton()).toHaveAttribute('aria-pressed', 'true'))
      expect(basicButton()).toHaveAttribute('aria-pressed', 'false')
      expect(useViewModeStore.getState().mode).toBe('advanced')
      await waitFor(() => expect(write).toHaveBeenCalled())
    })

    it('switches back to Basic via keyboard alone, completing the round trip', async () => {
      const { write } = stubPreferences()
      const user = setupUser()

      renderToggle()
      await screen.findByRole('group', { name: 'View mode' })
      await waitFor(() => expect(basicButton()).toHaveAttribute('aria-pressed', 'true'))

      await user.tab()
      await user.keyboard('{ArrowRight}')
      expect(advancedButton()).toHaveFocus()
      await user.keyboard('{Enter}')
      await waitFor(() => expect(advancedButton()).toHaveAttribute('aria-pressed', 'true'))

      await user.keyboard('{ArrowLeft}')
      expect(basicButton()).toHaveFocus()
      await user.keyboard('{Enter}')

      await waitFor(() => expect(basicButton()).toHaveAttribute('aria-pressed', 'true'))
      expect(advancedButton()).toHaveAttribute('aria-pressed', 'false')
      expect(useViewModeStore.getState().mode).toBe('basic')
      await waitFor(() => expect(write).toHaveBeenCalledTimes(2))
    })
  })

  describe('switching', () => {
    it('operator switches to Advanced and it persists (updateMyPreferences merged customProperties)', async () => {
      const { write } = stubPreferences()
      const user = setupUser()

      renderToggle()
      await screen.findByRole('group', { name: 'View mode' })
      await waitFor(() => expect(basicButton()).toHaveAttribute('aria-pressed', 'true'))

      await user.click(advancedButton())

      expect(useViewModeStore.getState().mode).toBe('advanced')
      await waitFor(() => expect(advancedButton()).toHaveAttribute('aria-pressed', 'true'))
      expect(storage.getItem('reeve.viewMode')).toBe('advanced')

      await waitFor(() =>
        expect(write).toHaveBeenCalledWith({
          favoriteDeviceIds: [],
          customProperties: { onboarding: { checklistDismissed: true }, viewMode: 'advanced' },
        }),
      )
    })

    it('ignores a click on the already-selected segment and emits no write', async () => {
      const { write } = stubPreferences()
      const user = setupUser()

      renderToggle()
      await screen.findByRole('group', { name: 'View mode' })
      await waitFor(() => expect(basicButton()).toHaveAttribute('aria-pressed', 'true'))

      await user.click(basicButton())

      expect(useViewModeStore.getState().mode).toBe('basic')
      expect(basicButton()).toHaveAttribute('aria-pressed', 'true')
      expect(advancedButton()).toHaveAttribute('aria-pressed', 'false')
      expect(write).not.toHaveBeenCalled()
    })
  })

  describe('route on switch', () => {
    async function startInAdvanced(path: string) {
      const user = setupUser()
      const view = renderToggle(path)
      await screen.findByRole('group', { name: 'View mode' })
      await user.click(advancedButton())
      await waitFor(() => expect(advancedButton()).toHaveAttribute('aria-pressed', 'true'))
      return { user, view }
    }

    it('leaves an Advanced-only route for Start when switching to Basic', async () => {
      stubPreferences()
      const { user, view } = await startInAdvanced('/app/admin/plugins')
      expect(view.path()).toBe('/app/admin/plugins')

      await user.click(basicButton())

      await waitFor(() => expect(view.path()).toBe('/app'))
      expect(useViewModeStore.getState().mode).toBe('basic')
    })

    it('classifies by ROUTE, not by depth — a nested Advanced-only path leaves too', async () => {
      stubPreferences()
      const { user, view } = await startInAdvanced('/app/logical-devices/abc')

      await user.click(basicButton())

      await waitFor(() => expect(view.path()).toBe('/app'))
    })

    it('stays put when the current route survives the switch', async () => {
      stubPreferences()
      const { user, view } = await startInAdvanced('/app/devices')

      await user.click(basicButton())

      await waitFor(() => expect(useViewModeStore.getState().mode).toBe('basic'))
      expect(view.path()).toBe('/app/devices')
    })

    it('does not relocate when switching to Advanced', async () => {
      stubPreferences()
      const user = setupUser()
      const view = renderToggle('/app/scenes')
      await screen.findByRole('group', { name: 'View mode' })
      await waitFor(() => expect(basicButton()).toHaveAttribute('aria-pressed', 'true'))

      await user.click(advancedButton())

      await waitFor(() => expect(useViewModeStore.getState().mode).toBe('advanced'))
      expect(view.path()).toBe('/app/scenes')
    })
  })
})
