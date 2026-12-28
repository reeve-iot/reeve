import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { WorkloadInstancePanel } from './WorkloadInstancePanel'
import type { WorkloadProvider } from '../../../contracts/workloadProvider'
import type { WorkloadInstanceSummary } from '../../../contracts/generated/workloads'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

beforeEach(() => {
  vi.spyOn(apiClient.workloads, 'detail').mockResolvedValue({
    instance: {} as WorkloadInstanceSummary,
    status: null,
    recentEvents: [],
    reservedParameters: [],
  })
  vi.spyOn(apiClient.workloads, 'logs').mockResolvedValue({
    providerAvailable: false,
    lines: [],
    truncated: false,
    message: null,
  })
  vi.spyOn(apiClient.workloads, 'sessionDiagnostics').mockResolvedValue({
    instanceId: '22222222-2222-2222-2222-222222222222',
    lastAttemptState: null,
    lastAttemptAtUtc: null,
    lastAttemptDetail: null,
    lastDisconnectCause: null,
    lastDisconnectAtUtc: null,
    lastDisconnectDetail: null,
    updatedAtUtc: null,
    curlProbe: 'curl',
  })
  vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue({
    providerAvailable: false,
    volumes: [],
    message: null,
  })
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

function instance(provider: WorkloadProvider | null): WorkloadInstanceSummary {
  return {
    id: '22222222-2222-2222-2222-222222222222',
    pluginInstanceId: '11111111-1111-1111-1111-111111111111',
    pluginTypeId: 'acme/zwave',
    workloadId: 'zwave',
    kind: null,
    provider,
    state: 'Healthy',
    stateReason: 'HealthObserved',
    stateMessage: null,
    provisioningPercent: null,
    desiredSpecHash: null,
    appliedSpecHash: null,
    degradations: [],
    observeOnly: false,
    restartCount: 0,
    lastHealthyAtUtc: null,
    resolvedParameters: {},
  }
}

describe('WorkloadInstancePanel — Relocate is Kubernetes-only', () => {
  it('shows the Relocate action on a kubernetes instance for an approver', async () => {
    wrap(<WorkloadInstancePanel instance={instance('kubernetes')} canManage canApprove />)
    await waitFor(() =>
      expect(screen.getByTestId('workload-relocate-open')).toBeInTheDocument(),
    )
  })

  it('hides the Relocate action on a manual (non-k8s) instance', async () => {
    wrap(<WorkloadInstancePanel instance={instance('manual')} canManage canApprove />)
    await waitFor(() => expect(screen.getByTestId('workload-observe-only-toggle')).toBeInTheDocument())
    expect(screen.queryByTestId('workload-relocate-open')).not.toBeInTheDocument()
  })

  it('hides the Relocate action on a docker (non-k8s) instance', async () => {
    wrap(<WorkloadInstancePanel instance={instance('docker')} canManage canApprove />)
    await waitFor(() => expect(screen.getByTestId('workload-observe-only-toggle')).toBeInTheDocument())
    expect(screen.queryByTestId('workload-relocate-open')).not.toBeInTheDocument()
  })

  it('still shows Relocate on a not-yet-deployed (null provider) instance — provider unknown, not hidden', async () => {
    wrap(<WorkloadInstancePanel instance={instance(null)} canManage canApprove />)
    await waitFor(() =>
      expect(screen.getByTestId('workload-relocate-open')).toBeInTheDocument(),
    )
  })
})

describe('WorkloadInstancePanel — node-picker suppression via the parent gate', () => {
  it('mounts NO Relocate affordance for a docker instance (and no dialog-level docker note)', async () => {
    wrap(<WorkloadInstancePanel instance={instance('docker')} canManage canApprove />)
    await waitFor(() => expect(screen.getByTestId('workload-observe-only-toggle')).toBeInTheDocument())

    expect(screen.queryByTestId('workload-relocate-open')).toBeNull()
    expect(screen.queryByRole('heading', { name: /^relocate$/i })).toBeNull()
    expect(screen.queryByTestId('relocate-docker-not-applicable')).toBeNull()
  })

  it('mounts the Relocate affordance for a kubernetes instance — the gate does not over-suppress', async () => {
    wrap(<WorkloadInstancePanel instance={instance('kubernetes')} canManage canApprove />)
    await waitFor(() => expect(screen.getByTestId('workload-relocate-open')).toBeInTheDocument())
    expect(screen.getByRole('heading', { name: /^relocate$/i })).toBeInTheDocument()
  })
})

describe('WorkloadInstancePanel with workload operations switched off', () => {
  it('shows one panel notice, disables observe-only and the commands and hides the token rotation', async () => {
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], workloadOperations: false }),
    })

    try {
      wrap(<WorkloadInstancePanel instance={instance('kubernetes')} canManage canApprove />)

      await waitFor(() => expect(screen.getByTestId('workload-observe-only-toggle')).toBeInTheDocument())
      const artifacts = screen.getByTestId(`workload-artifacts-panel-${instance('kubernetes').id}`)
      expect(within(artifacts).getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
      expect(screen.getAllByText('Switched off by the deployment', { selector: 'p' })).toHaveLength(2)
      expect(screen.getByTestId('workload-observe-only-toggle').querySelector('input')).toBeDisabled()
      expect(screen.queryByTestId('workload-token-rotate-button')).not.toBeInTheDocument()
      for (const name of ['Restart', 'Redeploy', 'Pause']) {
        const command = screen.getByRole('button', { name })
        expect(command).toBeDisabled()
        expect(command).toHaveAttribute('title', 'Switched off by the deployment')
      }
      expect(screen.getByTestId('workload-relocate-open')).toBeInTheDocument()
    } finally {
      useAuthStore.setState({ status: 'unknown', user: null })
    }
  })
})

describe('WorkloadInstancePanel — feature degradations', () => {
  it('shows each fallback the library reported, a lost isolation as a warning and a lost limit as a note', async () => {
    const degraded: WorkloadInstanceSummary = {
      ...instance('docker'),
      degradations: [
        {
          feature: 'security.userNamespace',
          reason: 'hostNetwork',
          weight: 'security',
          message: 'The workload asks for a user namespace, but it runs on the host network; it runs without one.',
        },
        {
          feature: 'storage.sizedVolumes',
          reason: 'providerUnsupported',
          weight: 'none',
          message: 'The workload sizes its volumes (data 1Gi), but docker does not; the volumes have no size limit.',
        },
      ],
    }
    wrap(<WorkloadInstancePanel instance={degraded} canManage canApprove />)

    const userNamespace = await screen.findByTestId('workload-degradation-0-security.userNamespace')
    expect(userNamespace).toHaveTextContent('Runs less isolated than declared')
    expect(userNamespace).toHaveTextContent('runs on the host network')
    expect(userNamespace.className).toMatch(/Warning/)

    const sized = screen.getByTestId('workload-degradation-1-storage.sizedVolumes')
    expect(sized).toHaveTextContent('the volumes have no size limit')
    expect(sized.className).toMatch(/Info/)
  })

  it('shows no fallback block for an instance that runs as declared', async () => {
    wrap(<WorkloadInstancePanel instance={instance('kubernetes')} canManage canApprove />)
    await waitFor(() => expect(screen.getByTestId('workload-observe-only-toggle')).toBeInTheDocument())
    expect(screen.queryByTestId('workload-degradations-zwave')).not.toBeInTheDocument()
  })
})

describe('WorkloadInstancePanel for a user who only views integrations', () => {
  it('shows the instance without logs, commands or relocation', () => {
    wrap(<WorkloadInstancePanel instance={instance('kubernetes')} canManage={false} canApprove />)

    expect(screen.getByTestId('workload-instance-panel-zwave')).toBeInTheDocument()
    expect(screen.queryByText(/logs/i)).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /restart|relocate|rotate/i })).not.toBeInTheDocument()
  })
})
