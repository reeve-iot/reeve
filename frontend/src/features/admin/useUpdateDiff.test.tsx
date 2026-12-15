import type { ReactNode } from 'react'
import { renderHook, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { http, HttpResponse } from 'msw'
import { server } from '../../test/server'
import { render as renderWithProviders } from '../../test/render'
import { queryClient } from '../../lib/queryClient'
import { useUpdateDiff, type UseUpdateDiffInput, type UseUpdateDiffResult } from './useUpdateDiff'
import type { WorkloadUpdateDiffResponse } from '../../contracts/generated/workloads'

const INSTANCE_ID = '77777777-7777-7777-7777-777777777777'
const PLUGIN_TYPE_ID = 'acme-thermostat'

function cleanPreview(
  overrides: Partial<WorkloadUpdateDiffResponse> = {},
): WorkloadUpdateDiffResponse {
  return {
    ok: true,
    error: null,
    pluginInstanceId: INSTANCE_ID,
    fromVersion: '0.9.0',
    toVersion: '1.0.0',
    workloads: [],
    addedWorkloadIds: [],
    removedWorkloadIds: [],
    anySecurityEscalation: false,
    anyProtocolFloorRaised: false,
    anyProtocolUnparseable: false,
    anyNewRequiredParameters: false,
    anyAddedWorkloadRequiresApproval: false,
    anyApiSchemaChanged: false,
    anyApiSchemaUnparseable: false,
    requiresApprove: false,
    informationalNotes: [],
    ...overrides,
    instances: overrides.instances ?? [],
  }
}

function currentPermissions(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    pluginTypeId: PLUGIN_TYPE_ID,
    permissions: [{ code: 'devices.read', requested: true, required: false, granted: true }],
    deviceTypesRequested: [],
    deviceTypesGranted: [],
    allDeviceTypesGranted: false,
    missingRequiredCodes: [],
    hostsRequested: [],
    hostsGranted: [],
    allHostsGranted: false,
    ...overrides,
  }
}

function baseInput(overrides: Partial<UseUpdateDiffInput> = {}): UseUpdateDiffInput {
  return {
    open: true,
    isUpdate: true,
    updateForInstanceId: INSTANCE_ID,
    pluginTypeId: PLUGIN_TYPE_ID,
    version: '1.0.0',
    currentVersion: '0.9.0',
    requested: [{ code: 'devices.read', required: false }],
    requestedTypes: [],
    requestedHosts: [],
    ...overrides,
  }
}

function renderDiff(input: UseUpdateDiffInput = baseInput()) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return renderHook(() => useUpdateDiff(input), {
    wrapper: ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={qc}>{children}</QueryClientProvider>
    ),
  })
}

function stubBoth(
  preview: WorkloadUpdateDiffResponse = cleanPreview(),
  permissions: Record<string, unknown> = currentPermissions(),
) {
  vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue(preview)
  vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(permissions as never)
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('useUpdateDiff', () => {
  it('collapses a clean update to Deploy alone once BOTH round-trips succeed', async () => {
    stubBoth()
    const { result } = renderDiff()

    await waitFor(() => expect(result.current.cleanUpdate).toBe(true))
    expect(result.current.steps).toEqual(['deploy'])
    expect(result.current.asks).toMatchObject({ permissions: [], deviceTypes: [], hosts: [] })
  })

  it('fails CLOSED while the diff is still unresolved', () => {
    stubBoth()
    const { result } = renderDiff()

    expect(result.current.cleanUpdate).toBe(false)
    expect(result.current.steps).toEqual(['consent', 'deploy'])
    expect(result.current.diffPending).toBe(true)
  })

  it('lifts diffPending once both round-trips resolve', async () => {
    stubBoth()
    const { result } = renderDiff()

    await waitFor(() => expect(result.current.cleanUpdate).toBe(true))
    expect(result.current.diffPending).toBe(false)
  })

  it('lifts diffPending when the preview FAILS — an error is a settled answer, not a wait', async () => {
    vi.spyOn(apiClient.workloads.updates, 'preview').mockRejectedValue(new Error('preview exploded'))
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(currentPermissions() as never)
    const { result } = renderDiff()

    await waitFor(() => expect(result.current.diffPending).toBe(false))
    expect(result.current.steps).toEqual(['consent', 'deploy'])
    expect(result.current.cleanUpdate).toBe(false)
  })

  it('never raises the gate for a FRESH install — its queries are disabled, not pending', () => {
    stubBoth()
    const { result } = renderDiff(baseInput({ isUpdate: false, updateForInstanceId: undefined }))

    expect(result.current.diffPending).toBe(false)
  })

  it('fails CLOSED and surfaces an ok:false preview when the preview request fails', async () => {
    vi.spyOn(apiClient.workloads.updates, 'preview').mockRejectedValue(new Error('preview exploded'))
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(currentPermissions() as never)
    const { result } = renderDiff()

    await waitFor(() => expect(result.current.consentPreview?.ok).toBe(false))
    expect(result.current.consentPreview?.error).toBe('preview exploded')
    expect(result.current.consentPreview).toMatchObject({
      pluginInstanceId: INSTANCE_ID,
      fromVersion: '0.9.0',
      toVersion: '1.0.0',
    })
    expect(result.current.cleanUpdate).toBe(false)
    expect(result.current.steps).toEqual(['consent', 'deploy'])
  })

  it('fails CLOSED when the GRANT cannot be read even though the preview is clean', async () => {
    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue(cleanPreview())
    vi.spyOn(apiClient.pluginPermissions, 'get').mockRejectedValue(new Error('grant exploded'))
    const { result } = renderDiff()

    await waitFor(() => expect(result.current.asks.permissions).toHaveLength(1))
    expect(result.current.cleanUpdate).toBe(false)
    expect(result.current.steps).toEqual(['consent', 'deploy'])
  })

  it('fails CLOSED for an update with NO plugin type id — the grant query cannot even run', async () => {
    const permissions = vi.spyOn(apiClient.pluginPermissions, 'get')
    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue(cleanPreview())
    const { result } = renderDiff(baseInput({ pluginTypeId: undefined }))

    await waitFor(() => expect(result.current.diffPending).toBe(false))
    expect(permissions).not.toHaveBeenCalled()
    expect(result.current.cleanUpdate).toBe(false)
    expect(result.current.steps).toEqual(['consent', 'deploy'])
  })

  it('adds prerequisites WITHOUT parameters when the update only adds a workload', async () => {
    stubBoth(cleanPreview({ addedWorkloadIds: ['sidecar'] }))
    const { result } = renderDiff()

    await waitFor(() => expect(result.current.steps).toEqual(['consent', 'prerequisites', 'deploy']))
  })

  it('rehydrates allHostsGranted and allDeviceTypesGranted, so neither raises an ask', async () => {
    stubBoth(
      cleanPreview(),
      currentPermissions({ hostsGranted: [], allHostsGranted: true, allDeviceTypesGranted: true }),
    )
    const { result } = renderDiff(
      baseInput({ requestedHosts: ['*'], requestedTypes: ['thermostat'] }),
    )

    await waitFor(() => expect(result.current.asks.hosts).toEqual([]))
    expect(result.current.asks.deviceTypes).toEqual([])
    expect(result.current.allDeviceTypesGranted).toBe(true)
    expect(result.current.cleanUpdate).toBe(true)
  })

  it('reports an unreadable grant so the update can be blocked, and recovers on retry', async () => {
    queryClient.clear()
    server.use(http.get('*/api/workloads/updates/preview', () => HttpResponse.json(cleanPreview())))
    let permissionsFail = true
    server.use(http.get('*/api/plugins/types/:pluginTypeId/permissions', () =>
      permissionsFail
        ? HttpResponse.json({ title: 'Server error', status: 500 }, { status: 500 })
        : HttpResponse.json({ repositoryId: '11111111-1111-4111-8111-111111111111', ...currentPermissions() })))
    const latest: { current: UseUpdateDiffResult | null } = { current: null }
    function Probe() {
      latest.current = useUpdateDiff(baseInput())
      return null
    }
    renderWithProviders(<Probe />)

    await waitFor(() => expect(latest.current?.grantUnreadable).toBe(true))

    permissionsFail = false
    latest.current!.retryGrant()
    await waitFor(() => expect(latest.current?.grantUnreadable).toBe(false))
  })

  it('keeps the full five-step install and fires neither query for a FRESH install', async () => {
    const preview = vi.spyOn(apiClient.workloads.updates, 'preview')
    const permissions = vi.spyOn(apiClient.pluginPermissions, 'get')
    const { result } = renderDiff(baseInput({ isUpdate: false, updateForInstanceId: undefined }))

    expect(result.current.steps).toEqual([
      'consent',
      'provider',
      'parameters',
      'prerequisites',
      'deploy',
    ])
    expect(result.current.cleanUpdate).toBe(false)
    await waitFor(() => expect(preview).not.toHaveBeenCalled())
    expect(permissions).not.toHaveBeenCalled()
  })
})
