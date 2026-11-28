import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { WorkloadVolumesPanel } from './WorkloadVolumesPanel'
import { volumesPollInterval } from './volumesPoll'
import { parseQuantity } from './parseQuantity'
import type {
  WorkloadVolumeStatus,
  WorkloadVolumeStatusResponse,
} from '../../../contracts/generated/workloads'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

const ID = '55555555-5555-5555-5555-555555555555'

function volume(overrides: Partial<WorkloadVolumeStatus> = {}): WorkloadVolumeStatus {
  return {
    volumeId: 'data',
    mountPath: '/data',
    requestedSize: '5Gi',
    actualCapacity: '5Gi',
    storageClassName: 'fast-ssd',
    resizeState: 'stable',
    resizeMessage: null,
    ...overrides,
  }
}

function response(
  overrides: Partial<WorkloadVolumeStatusResponse> = {},
): WorkloadVolumeStatusResponse {
  return {
    providerAvailable: true,
    volumes: [volume()],
    message: null,
    ...overrides,
  }
}

describe('WorkloadVolumesPanel — render', () => {
  it('renders each volume with its size, actual capacity, StorageClass and the badge', async () => {
    vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue(
      response({
        volumes: [
          volume({ volumeId: 'data', mountPath: '/data', requestedSize: '10Gi', actualCapacity: '5Gi' }),
        ],
      }),
    )

    wrap(<WorkloadVolumesPanel id={ID} canManage reconciles />)

    expect(await screen.findByTestId(`workload-volume-data`)).toBeInTheDocument()
    expect(screen.getByText('/data')).toBeInTheDocument()
    expect(screen.getByText(/10Gi/)).toBeInTheDocument()
    expect(screen.getByText(/5Gi/)).toBeInTheDocument()
    const badge = screen.getByTestId('workload-volume-class-badge-data')
    expect(badge).toHaveTextContent(/fast-ssd/)
    expect(screen.getByText(/applies to future volumes/i)).toBeInTheDocument()
  })

  it('hides the whole panel when the provider is not applicable (docker/manual) and there is no message', async () => {
    vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue(
      response({ providerAvailable: false, volumes: [], message: null }),
    )

    wrap(<WorkloadVolumesPanel id={ID} canManage reconciles />)

    await waitFor(() =>
      expect(apiClient.workloads.volumes).toHaveBeenCalled(),
    )
    expect(screen.queryByTestId(`workload-volumes-panel-${ID}`)).toBeNull()
    expect(screen.queryByTestId('workload-volume-data')).toBeNull()
  })

  it('surfaces the returned message instead of volumes when not applicable but a message is present', async () => {
    vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue(
      response({
        providerAvailable: false,
        volumes: [],
        message: 'Volume live-status is a Kubernetes-only concept.',
      }),
    )

    wrap(<WorkloadVolumesPanel id={ID} canManage reconciles />)

    expect(
      await screen.findByText(/Kubernetes-only concept/i),
    ).toBeInTheDocument()
    expect(screen.queryByTestId('workload-volume-data')).toBeNull()
  })
})

describe('WorkloadVolumesPanel — resize affordance', () => {
  it('submits an upward resize via PUT and refetches the volumes query on success', async () => {
    const volumesSpy = vi
      .spyOn(apiClient.workloads, 'volumes')
      .mockResolvedValue(response({ volumes: [volume({ requestedSize: '5Gi', actualCapacity: '5Gi' })] }))
    const resizeSpy = vi
      .spyOn(apiClient.workloads, 'resizeVolume')
      .mockResolvedValue({ volumeId: 'data', requestedSize: '10Gi', applied: true })

    wrap(<WorkloadVolumesPanel id={ID} canManage reconciles />)

    await screen.findByTestId('workload-volume-data')
    const callsBefore = volumesSpy.mock.calls.length

    await userEvent.clear(screen.getByTestId('workload-volume-resize-input-data'))
    await userEvent.type(screen.getByTestId('workload-volume-resize-input-data'), '10Gi')
    await userEvent.click(screen.getByTestId('workload-volume-resize-submit-data'))

    await waitFor(() =>
      expect(resizeSpy).toHaveBeenCalledWith(ID, 'data', { size: '10Gi' }),
    )
    await waitFor(() =>
      expect(volumesSpy.mock.calls.length).toBeGreaterThan(callsBefore),
    )
  })

  it('rejects a SHRINK client-side — no PUT is sent, and an inline error explains why', async () => {
    vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue(
      response({ volumes: [volume({ requestedSize: '5Gi', actualCapacity: '5Gi' })] }),
    )
    const resizeSpy = vi.spyOn(apiClient.workloads, 'resizeVolume')

    wrap(<WorkloadVolumesPanel id={ID} canManage reconciles />)

    await screen.findByTestId('workload-volume-data')
    await userEvent.clear(screen.getByTestId('workload-volume-resize-input-data'))
    await userEvent.type(screen.getByTestId('workload-volume-resize-input-data'), '2Gi')
    await userEvent.click(screen.getByTestId('workload-volume-resize-submit-data'))

    expect(await screen.findByTestId('workload-volume-resize-error-data')).toBeInTheDocument()
    expect(resizeSpy).not.toHaveBeenCalled()
  })

  it('rejects a GARBAGE value client-side — no PUT is sent', async () => {
    vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue(
      response({ volumes: [volume({ requestedSize: '5Gi', actualCapacity: '5Gi' })] }),
    )
    const resizeSpy = vi.spyOn(apiClient.workloads, 'resizeVolume')

    wrap(<WorkloadVolumesPanel id={ID} canManage reconciles />)

    await screen.findByTestId('workload-volume-data')
    await userEvent.clear(screen.getByTestId('workload-volume-resize-input-data'))
    await userEvent.type(screen.getByTestId('workload-volume-resize-input-data'), 'not-a-size')
    await userEvent.click(screen.getByTestId('workload-volume-resize-submit-data'))

    expect(await screen.findByTestId('workload-volume-resize-error-data')).toBeInTheDocument()
    expect(resizeSpy).not.toHaveBeenCalled()
  })

  it('surfaces the backend 400 message when the server rejects an otherwise-upward resize', async () => {
    vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue(
      response({ volumes: [volume({ requestedSize: '5Gi', actualCapacity: '5Gi' })] }),
    )
    const reason =
      'StorageClass fast-ssd does not allow volume expansion (allowVolumeExpansion=false).'
    vi.spyOn(apiClient.workloads, 'resizeVolume').mockRejectedValue(
      new ApiError(reason, 400, 'VolumeExpansionNotAllowed', { detail: reason }),
    )

    wrap(<WorkloadVolumesPanel id={ID} canManage reconciles />)

    await screen.findByTestId('workload-volume-data')
    await userEvent.clear(screen.getByTestId('workload-volume-resize-input-data'))
    await userEvent.type(screen.getByTestId('workload-volume-resize-input-data'), '10Gi')
    await userEvent.click(screen.getByTestId('workload-volume-resize-submit-data'))

    const err = await screen.findByTestId('workload-volume-resize-error-data')
    expect(err).toHaveTextContent(/does not allow volume expansion/i)
  })

  it('does not offer the resize affordance to an operator without integrations.manage', async () => {
    vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue(response())

    wrap(<WorkloadVolumesPanel id={ID} canManage={false} reconciles />)

    await screen.findByTestId('workload-volume-data')
    expect(screen.queryByTestId('workload-volume-resize-input-data')).toBeNull()
    expect(screen.queryByTestId('workload-volume-resize-submit-data')).toBeNull()
  })
})

describe('WorkloadVolumesPanel — resize state (honest-degrade)', () => {
  it('renders resizeState="unknown" as INDETERMINATE, never a false "stable/no resize"', async () => {
    vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue(
      response({
        volumes: [volume({ resizeState: 'unknown', actualCapacity: null, resizeMessage: null })],
      }),
    )

    wrap(<WorkloadVolumesPanel id={ID} canManage reconciles />)

    const state = await screen.findByTestId('workload-volume-resize-state-data')
    expect(state).toHaveTextContent(/can't confirm|unavailable|indetermin|check.*rbac/i)
    expect(state).not.toHaveTextContent(/no resize|stable/i)
  })

  it('renders an in-progress indicator for resizeState="resizing"', async () => {
    vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue(
      response({
        volumes: [
          volume({ resizeState: 'resizing', requestedSize: '10Gi', actualCapacity: '5Gi', resizeMessage: 'Expanding volume' }),
        ],
      }),
    )

    wrap(<WorkloadVolumesPanel id={ID} canManage reconciles />)

    const state = await screen.findByTestId('workload-volume-resize-state-data')
    expect(state).toHaveTextContent(/resiz/i)
    expect(screen.getByRole('progressbar')).toBeInTheDocument()
  })

  it('renders an in-progress indicator for resizeState="fileSystemResizePending"', async () => {
    vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue(
      response({
        volumes: [volume({ resizeState: 'fileSystemResizePending', requestedSize: '10Gi', actualCapacity: '10Gi' })],
      }),
    )

    wrap(<WorkloadVolumesPanel id={ID} canManage reconciles />)

    const state = await screen.findByTestId('workload-volume-resize-state-data')
    expect(state).toHaveTextContent(/file.?system|pending/i)
    expect(screen.getByRole('progressbar')).toBeInTheDocument()
  })

  it('renders a settled state for resizeState="stable"', async () => {
    vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue(
      response({ volumes: [volume({ resizeState: 'stable' })] }),
    )

    wrap(<WorkloadVolumesPanel id={ID} canManage reconciles />)

    const state = await screen.findByTestId('workload-volume-resize-state-data')
    expect(state).toHaveTextContent(/no resize|stable|settled/i)
    expect(screen.queryByRole('progressbar')).toBeNull()
  })

  it('renders resizeState="resizeRequested" as REQUESTED-not-applied, never a false "stable/no resize"', async () => {
    vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue(
      response({
        volumes: [volume({ resizeState: 'resizeRequested', requestedSize: '8Gi', actualCapacity: '512Mi' })],
      }),
    )

    wrap(<WorkloadVolumesPanel id={ID} canManage reconciles />)

    const state = await screen.findByTestId('workload-volume-resize-state-data')
    expect(state).toHaveTextContent(/request/i)
    expect(state).not.toHaveTextContent(/no resize in progress/i)
    expect(screen.getByText(/8Gi/)).toBeInTheDocument()
  })

  it('renders a missing claim with its own message, not the unreadable "check RBAC" one', async () => {
    vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue(
      response({
        volumes: [volume({
          resizeState: 'missing',
          actualCapacity: null,
          resizeMessage: "The volume's persistent volume claim does not exist.",
        })],
      }),
    )

    wrap(<WorkloadVolumesPanel id={ID} canManage reconciles />)

    const state = await screen.findByTestId('workload-volume-resize-state-data')
    expect(state).toHaveTextContent(/claim missing/i)
    expect(state).toHaveTextContent(/does not exist on the cluster/i)
    expect(state).toHaveTextContent(/next reconcile pass/i)
    expect(state).not.toHaveTextContent(/rbac|can't confirm|no resize/i)
  })
})

describe('volumesPollInterval', () => {
  it('polls a resize fast whether or not the reconciler acts', () => {
    expect(volumesPollInterval([volume({ resizeState: 'resizing' })], false)).toBe(2500)
    expect(volumesPollInterval([volume({ resizeState: 'resizeRequested' })], true)).toBe(2500)
  })

  it('polls a missing claim slowly while the reconciler can recreate it', () => {
    expect(volumesPollInterval([volume({ resizeState: 'missing' })], true)).toBe(15000)
  })

  it('stops polling a missing claim the reconciler will not recreate', () => {
    expect(volumesPollInterval([volume({ resizeState: 'missing' })], false)).toBe(false)
  })

  it('stops polling settled volumes', () => {
    expect(volumesPollInterval([volume(), volume({ resizeState: 'unknown' })], true)).toBe(false)
  })
})

describe('parseQuantity (client upward-only gate)', () => {
  it('rejects the milli (m) suffix — a fractional-byte k8s quantity is not a valid volume size', () => {
    expect(parseQuantity('100m')).toBeNull()
    expect(parseQuantity('1m')).toBeNull()
  })

  it('still parses valid binary/decimal/bare quantities', () => {
    expect(parseQuantity('8Gi')).toBe(8 * 1024 ** 3)
    expect(parseQuantity('512Mi')).toBe(512 * 1024 ** 2)
    expect(parseQuantity('1G')).toBe(1e9)
    expect(parseQuantity('1024')).toBe(1024)
  })
})
