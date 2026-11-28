import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { buildUser } from '../../test/fixtures'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { VIEW_MODE_STORAGE_KEY } from '../viewMode/viewMode'
import { resetViewModeStore, useViewModeStore, viewModeGuards } from '../viewMode/viewModeStore'
import { useDashboardStore } from '../dashboard/store/dashboardStore'
import {
  currentWorkflowEditorSession, openWorkflowEditorSession, resetWorkflowEditorStore,
} from '../automations/workflow-editor/store/workflowEditorStore'
import type { WorkflowEditorSession } from '../automations/workflow-editor/store/workflowEditorStore'
import { hasPermission, resetAuthStore, useAuthStore } from './authStore'

describe('auth store', () => {
  beforeEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
  })

  it('initializes with unknown state', () => {
    const state = useAuthStore.getState()
    expect(state.status).toBe('unknown')
    expect(state.user).toBeNull()
  })

  it('sets authenticated user and updates in place', () => {
    const user = buildUser(['devices.view'], ['Observer'])

    useAuthStore.getState().setAuthenticated(user)

    let state = useAuthStore.getState()
    expect(state.status).toBe('authenticated')
    expect(state.user?.roles).toEqual(['Observer'])

    useAuthStore.getState().updateCurrentUser({
      ...user,
      displayName: 'Updated Observer',
      permissions: ['devices.view', 'devices.control'],
    })

    state = useAuthStore.getState()
    expect(state.user?.displayName).toBe('Updated Observer')
    expect(state.user?.permissions).toEqual(['devices.view', 'devices.control'])
  })

  it('handles pending password change and clears session', () => {
    useAuthStore.getState().setPendingPasswordChange()

    let state = useAuthStore.getState()
    expect(state.status).toBe('pending-password-change')
    expect(state.user).toBeNull()

    useAuthStore.getState().clearSession()

    state = useAuthStore.getState()
    expect(state.status).toBe('anonymous')
    expect(state.user).toBeNull()
  })

  it('resets state and evaluates permissions', () => {
    resetAuthStore()
    const state = useAuthStore.getState()
    expect(state.status).toBe('unknown')
    expect(state.user).toBeNull()

    expect(hasPermission('devices.manage', ['devices.view'])).toBe(false)
    expect(hasPermission('devices.view', ['devices.view'])).toBe(true)
  })
})

describe('auth store — session query-cache teardown', () => {
  const outgoing = buildUser(['devices.view'], ['Observer'])
  const incoming = { ...buildUser(['devices.view'], ['Observer']), id: '11111111-1111-4111-8111-111111111111' }

  function seedPrincipalCache() {
    queryClient.setQueryData(queryKeys.typedDevices, [{ id: 'device-of-operator-a' }])
    queryClient.setQueryData(queryKeys.userPreferences.me, {
      favoriteDeviceIds: ['device-of-operator-a'],
      customProperties: { viewMode: 'advanced' },
    })
  }

  beforeEach(() => {
    resetAuthStore()
    queryClient.clear()
  })

  it('clearSession drops the outgoing principal’s cached devices and preferences', () => {
    useAuthStore.getState().setAuthenticated(outgoing)
    seedPrincipalCache()

    useAuthStore.getState().clearSession()

    expect(queryClient.getQueryData(queryKeys.typedDevices)).toBeUndefined()
    expect(queryClient.getQueryData(queryKeys.userPreferences.me)).toBeUndefined()
    expect(queryClient.getQueryCache().getAll()).toHaveLength(0)
  })

  it('authenticating a DIFFERENT principal in the same tab drops the previous cache', () => {
    useAuthStore.getState().setAuthenticated(outgoing)
    seedPrincipalCache()

    useAuthStore.getState().setAuthenticated(incoming)

    expect(useAuthStore.getState().user?.id).toBe(incoming.id)
    expect(queryClient.getQueryData(queryKeys.userPreferences.me)).toBeUndefined()
    expect(queryClient.getQueryData(queryKeys.typedDevices)).toBeUndefined()
  })

  it('keeps the cache when the same principal is re-authenticated', () => {
    useAuthStore.getState().setAuthenticated(outgoing)
    seedPrincipalCache()

    useAuthStore.getState().setAuthenticated({ ...outgoing, displayName: 'Renamed' })

    expect(queryClient.getQueryData(queryKeys.userPreferences.me)).toEqual({
      favoriteDeviceIds: ['device-of-operator-a'],
      customProperties: { viewMode: 'advanced' },
    })
  })

  it('keeps the cache on the anonymous bootstrap transitions (no principal to tear down)', () => {
    seedPrincipalCache()
    useAuthStore.getState().setAuthenticated(outgoing)
    expect(queryClient.getQueryData(queryKeys.typedDevices)).toEqual([{ id: 'device-of-operator-a' }])

    resetAuthStore()
    useAuthStore.getState().clearSession()
    expect(queryClient.getQueryData(queryKeys.typedDevices)).toEqual([{ id: 'device-of-operator-a' }])
  })
})

describe('auth store — principal swap tears down the view-mode session', () => {
  const outgoing = buildUser(['devices.view'], ['Observer'])
  const incoming = { ...buildUser(['devices.view'], ['Observer']), id: '11111111-1111-4111-8111-111111111111' }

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

  let storage: Storage

  beforeEach(() => {
    storage = createMemoryStorage()
    vi.stubGlobal('localStorage', storage)
    resetAuthStore()
    queryClient.clear()
    resetViewModeStore()
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    resetViewModeStore()
  })

  function seedSessionA() {
    useAuthStore.getState().setAuthenticated(outgoing)
    useViewModeStore.getState().setMode('advanced')
    viewModeGuards.hasReconciled = true
    viewModeGuards.userInteracted = true
    viewModeGuards.hasDeferredWrite = true
    queryClient.setQueryData(queryKeys.userPreferences.me, {
      favoriteDeviceIds: ['device-of-operator-a'],
      customProperties: { viewMode: 'advanced' },
    })
    expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')
  }

  it('re-arms the guards, the mode cache and the store when a DIFFERENT principal signs in', () => {
    seedSessionA()

    useAuthStore.getState().setAuthenticated(incoming)

    expect(useAuthStore.getState().user?.id).toBe(incoming.id)
    expect(viewModeGuards).toEqual({
      hasReconciled: false,
      userInteracted: false,
      hasDeferredWrite: false,
    })
    expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBeNull()
    expect(useViewModeStore.getState().mode).toBe('basic')
    expect(queryClient.getQueryData(queryKeys.userPreferences.me)).toBeUndefined()
  })

  it('leaves the view-mode session alone when the SAME principal is re-authenticated', () => {
    seedSessionA()

    useAuthStore.getState().setAuthenticated({ ...outgoing, displayName: 'Renamed' })

    expect(useViewModeStore.getState().mode).toBe('advanced')
    expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')
    expect(viewModeGuards.hasReconciled).toBe(true)
    expect(viewModeGuards.hasDeferredWrite).toBe(true)
  })

  it('leaves the view-mode session alone on the ordinary bootstrap (no previous principal)', () => {
    useViewModeStore.getState().setMode('advanced')

    useAuthStore.getState().setAuthenticated(outgoing)

    expect(useViewModeStore.getState().mode).toBe('advanced')
    expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')
  })
})

describe('auth store — principal change tears down the dashboard draft and the workflow canvas', () => {
  const operatorA = buildUser(['dashboards.view'], ['Administrator'])
  const residentB = { ...buildUser(['dashboards.view'], ['Observer']), id: '22222222-2222-4222-8222-222222222222' }

  const A_DASHBOARD_ID = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'

  let outgoingEditor: WorkflowEditorSession

  function seedOutgoingEditorSessions() {
    outgoingEditor = currentWorkflowEditorSession()
    useDashboardStore.getState().enterEditMode(A_DASHBOARD_ID, {
      version: 1,
      rootContainer: {
        id: 'root',
        layout: 'leaf',
        sizes: [],
        children: [],
        widgets: [
          { id: 'a-private-widget', type: 'text', label: "Operator A's note", content: 'alarm code 1234', fontSize: 'medium', fontStyle: 'normal' },
        ],
      },
    } as never)
    useDashboardStore.getState().addWidget('root', {
      id: 'a-second-widget', type: 'text', label: 'Unsaved', content: 'draft', fontSize: 'medium', fontStyle: 'normal',
    } as never)

    outgoingEditor.store.setState({
      nodes: [{ id: 'node-a', blockTypeId: 'set-device-state', position: { x: 0, y: 0 }, configuration: { deviceId: 'device-of-operator-a' } }],
      edges: [{ id: 'edge-a', sourceNodeId: 'node-a', targetNodeId: 'node-a', mappings: {} }],
      workflowInputParams: [{ name: 'secret', type: 'string' }],
      isDirty: true,
    } as never)

    expect(useDashboardStore.getState().isEditMode).toBe(true)
    expect(useDashboardStore.getState().draftDefinition).not.toBeNull()
    expect(currentWorkflowEditorSession().store.getState().nodes).toHaveLength(1)
  }

  function expectEditorSessionsTornDown() {
    const { portTypes } = outgoingEditor
    const dashboard = useDashboardStore.getState()
    expect(dashboard.isEditMode).toBe(false)
    expect(dashboard.editingDashboardId).toBeNull()
    expect(dashboard.draftDefinition).toBeNull()
    expect(dashboard.isDirty).toBe(false)

    expect(() => currentWorkflowEditorSession()).toThrow()
    const editor = openWorkflowEditorSession(portTypes).store.getState()
    expect(editor.nodes).toEqual([])
    expect(editor.edges).toEqual([])
    expect(editor.workflowInputParams).toEqual([])
    expect(editor.workflowOutputParams).toEqual([])
    expect(editor.isDirty).toBe(false)
  }

  beforeEach(() => {
    resetAuthStore()
    queryClient.clear()
  })

  afterEach(() => {
    useDashboardStore.getState().exitEditMode()
    resetWorkflowEditorStore()
  })

  it('drops both on sign-out (clearSession)', () => {
    useAuthStore.getState().setAuthenticated(operatorA)
    seedOutgoingEditorSessions()

    useAuthStore.getState().clearSession()

    expectEditorSessionsTornDown()
  })

  it('drops both when a DIFFERENT principal signs in without a clearSession in between', () => {
    useAuthStore.getState().setAuthenticated(operatorA)
    seedOutgoingEditorSessions()

    useAuthStore.getState().setAuthenticated(residentB)

    expect(useAuthStore.getState().user?.id).toBe(residentB.id)
    expectEditorSessionsTornDown()
  })

  it('leaves an in-progress edit alone when the SAME principal is re-authenticated', () => {
    useAuthStore.getState().setAuthenticated(operatorA)
    seedOutgoingEditorSessions()

    useAuthStore.getState().setAuthenticated({ ...operatorA, displayName: 'Renamed' })

    expect(useDashboardStore.getState().isEditMode).toBe(true)
    expect(useDashboardStore.getState().editingDashboardId).toBe(A_DASHBOARD_ID)
    expect(currentWorkflowEditorSession().store.getState().nodes).toHaveLength(1)
  })
})
