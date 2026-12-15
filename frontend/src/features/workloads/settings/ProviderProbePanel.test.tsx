import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { server } from '../../../test/server'
import { ProviderProbePanel } from './ProviderProbePanel'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const providerInfo = (provider: 'kubernetes' | 'docker' | 'manual') => ({
  provider,
  displayName: null,
  compiledIn: true,
  unavailableReason: null,
  features: {},
})

const probeBody = (over: Record<string, unknown>) => ({
  provider: 'kubernetes',
  probeAvailable: true,
  message: null,
  canListNodes: null,
  storageClasses: null,
  psaEnforcementLabels: null,
  apiServerReachable: null,
  connectionFailed: null,
  dockerApiVersion: null,
  registryPullAuthResult: null,
  gatewayReachable: null,
  webSocketUpgradeSupported: null,
  warnings: null,
  ...over,
})

function wrap(provider: 'kubernetes' | 'docker' | 'manual' = 'kubernetes', canApprove = true) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>
        <ProviderProbePanel
          provider={provider}
          providers={[
            providerInfo('kubernetes'),
            providerInfo('docker'),
            providerInfo('manual'),
          ]}
          canApprove={canApprove}
        />
      </QueryClientProvider>
    </AppThemeProvider>,
  )
}

describe('ProviderProbePanel', () => {
  it('runs the probe on demand and renders the Kubernetes PSA labels + node/storage findings', async () => {
    server.use(
      http.post('/api/integrations/workload-orchestrator/test', () =>
        HttpResponse.json(probeBody({
          provider: 'kubernetes',
          probeAvailable: true,
          message: 'Cluster reachable.',
          canListNodes: true,
          apiServerReachable: true,
          storageClasses: ['standard', 'fast-ssd'],
          psaEnforcementLabels: { 'pod-security.kubernetes.io/enforce': 'restricted' },
        })),
      ),
    )
    const user = setupUser()
    wrap('kubernetes')

    expect(screen.queryByTestId('probe-result')).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /test|probe/i }))

    const result = await screen.findByTestId('probe-result')
    expect(within(result).getByText(/pod-security\.kubernetes\.io\/enforce/)).toBeInTheDocument()
    expect(within(result).getByText(/restricted/)).toBeInTheDocument()
    expect(within(result).getByText(/fast-ssd/)).toBeInTheDocument()
  })

  async function probeWith(body: Record<string, unknown>, provider: 'kubernetes' | 'docker' = 'kubernetes') {
    server.use(http.post('/api/integrations/workload-orchestrator/test', () => HttpResponse.json(probeBody(body))))
    const user = setupUser()
    wrap(provider)
    await user.click(screen.getByRole('button', { name: /test|probe/i }))
    return screen.findByTestId('probe-result')
  }

  it('says why storage classes are missing when the cluster answers but refuses to list them', async () => {
    const result = await probeWith({ canListNodes: true, apiServerReachable: true, connectionFailed: false })

    expect(within(result).getByText('Storage classes')).toBeInTheDocument()
    expect(within(result).getByTestId('probe-storage-classes-unreadable')).toHaveTextContent(
      /workloads\.kubernetes\.clusterRole\.enabled/,
    )
  })

  it('gives the ClusterRole advice once when neither nodes nor storage classes can be read', async () => {
    const result = await probeWith({ canListNodes: false, apiServerReachable: true, connectionFailed: false })

    expect(within(result).getByTestId('probe-capability-warning')).toBeInTheDocument()
    expect(within(result).getByTestId('probe-storage-classes-unreadable')).toHaveTextContent(/cannot be listed/i)
    expect(within(result).getAllByText(/ClusterRole/)).toHaveLength(1)
  })

  it('says a reachable cluster has no storage classes rather than leaving the row out', async () => {
    const result = await probeWith({ canListNodes: true, apiServerReachable: true, connectionFailed: false, storageClasses: [] })

    expect(within(result).getByText('Storage classes')).toBeInTheDocument()
    expect(within(result).getByText(/none on this cluster/i)).toBeInTheDocument()
  })

  it('reports no storage classes for a cluster it could not reach, nor for a provider without them', async () => {
    const unreachable = await probeWith({ canListNodes: false, apiServerReachable: false, connectionFailed: true, message: 'dial tcp: refused' })
    expect(within(unreachable).queryByText('Storage classes')).not.toBeInTheDocument()
    cleanup()

    const docker = await probeWith({ provider: 'docker', dockerApiVersion: '1.47' }, 'docker')
    expect(within(docker).getByText('1.47')).toBeInTheDocument()
    expect(within(docker).queryByText('Storage classes')).not.toBeInTheDocument()
  })

  it('honestly reports when no probe is compiled in (probeAvailable=false, HTTP 200)', async () => {
    server.use(
      http.post('/api/integrations/workload-orchestrator/test', () =>
        HttpResponse.json(probeBody({
          provider: 'docker',
          probeAvailable: false,
          message: 'No probe is available for the docker provider in this build.',
        })),
      ),
    )
    const user = setupUser()
    wrap('docker')

    await user.click(screen.getByRole('button', { name: /test|probe/i }))

    const result = await screen.findByTestId('probe-result')
    await waitFor(() => expect(result).toHaveTextContent(/no probe is available/i))
  })

  it('disables the Test button for an operator lacking workloads.approve', () => {
    wrap('kubernetes', false)
    expect(screen.getByRole('button', { name: /test|probe/i })).toBeDisabled()
    expect(screen.getByText(/workloads\.approve/i)).toBeInTheDocument()
  })

  it('surfaces a remote-connection failure message as an error (connectionFailed=true)', async () => {
    server.use(
      http.post('/api/integrations/workload-orchestrator/test', () =>
        HttpResponse.json(probeBody({
          provider: 'kubernetes',
          probeAvailable: true,
          apiServerReachable: false,
          connectionFailed: true,
          message: 'Remote kubeconfig references a file path (users[0].user.client-certificate); it must be self-contained.',
        })),
      ),
    )
    const user = setupUser()
    wrap('kubernetes')

    await user.click(screen.getByRole('button', { name: /test|probe/i }))

    const failure = await screen.findByTestId('probe-connection-failure')
    expect(failure).toHaveTextContent(/self-contained/i)
    expect(failure).toHaveAttribute('role', 'alert')
    const result = screen.getByTestId('probe-result')
    expect(within(result).getByText(/API server reachable/i)).toBeInTheDocument()
    expect(screen.queryByTestId('probe-capability-warning')).not.toBeInTheDocument()
  })

  it('surfaces a reachable-but-auth-rejected 401 as an error, not a green "connected" result', async () => {
    server.use(
      http.post('/api/integrations/workload-orchestrator/test', () =>
        HttpResponse.json(probeBody({
          provider: 'kubernetes',
          probeAvailable: true,
          apiServerReachable: true,
          connectionFailed: true,
          canListNodes: false,
          message: 'The remote API server rejected the kubeconfig credentials (authentication failed — HTTP 401).',
        })),
      ),
    )
    const user = setupUser()
    wrap('kubernetes')

    await user.click(screen.getByRole('button', { name: /test|probe/i }))

    const failure = await screen.findByTestId('probe-connection-failure')
    expect(failure).toHaveTextContent(/401/)
    expect(failure).toHaveAttribute('role', 'alert')
    expect(screen.queryByTestId('probe-capability-warning')).not.toBeInTheDocument()
  })

  it('surfaces a reachable-but-RBAC-limited 403 as a capability warning, not an error', async () => {
    server.use(
      http.post('/api/integrations/workload-orchestrator/test', () =>
        HttpResponse.json(probeBody({
          provider: 'kubernetes',
          probeAvailable: true,
          apiServerReachable: true,
          connectionFailed: false,
          canListNodes: false,
          message: 'Connected to the Kubernetes API.',
        })),
      ),
    )
    const user = setupUser()
    wrap('kubernetes')

    await user.click(screen.getByRole('button', { name: /test|probe/i }))

    const warning = await screen.findByTestId('probe-capability-warning')
    expect(warning).toHaveTextContent(/optional read-only ClusterRole/i)
    expect(warning).toHaveAttribute('role', 'alert')
    expect(screen.queryByTestId('probe-connection-failure')).not.toBeInTheDocument()
  })

  it('renders neither an error nor a capability warning for a fully-healthy cluster', async () => {
    server.use(
      http.post('/api/integrations/workload-orchestrator/test', () =>
        HttpResponse.json(probeBody({
          provider: 'kubernetes',
          probeAvailable: true,
          apiServerReachable: true,
          connectionFailed: false,
          canListNodes: true,
          storageClasses: ['standard'],
          message: 'Connected to the Kubernetes API.',
        })),
      ),
    )
    const user = setupUser()
    wrap('kubernetes')

    await user.click(screen.getByRole('button', { name: /test|probe/i }))

    await screen.findByTestId('probe-result')
    expect(screen.queryByTestId('probe-connection-failure')).not.toBeInTheDocument()
    expect(screen.queryByTestId('probe-capability-warning')).not.toBeInTheDocument()
  })

  it('renders no WebSocket finding when the probe left the upgrade unknown (null)', async () => {
    server.use(
      http.post('/api/integrations/workload-orchestrator/test', () =>
        HttpResponse.json(probeBody({
          provider: 'manual',
          probeAvailable: true,
          message: 'Gateway answered 404 Not Found — reachable, but the probe dials the base URL only.',
          gatewayReachable: true,
          webSocketUpgradeSupported: null,
        })),
      ),
    )
    const user = setupUser()
    wrap('manual')

    await user.click(screen.getByRole('button', { name: /test|probe/i }))

    const result = await screen.findByTestId('probe-result')
    expect(within(result).getByText(/gateway reachable/i)).toBeInTheDocument()
    expect(within(result).queryByText(/webSocket upgrade supported/i)).not.toBeInTheDocument()
    expect(within(result).getAllByText('Yes')).toHaveLength(1)
    expect(within(result).queryByText('No')).not.toBeInTheDocument()
  })

  it('probes the selected (non-effective) provider, not just the effective one', async () => {
    let requestedProvider: string | null = null
    server.use(
      http.post('/api/integrations/workload-orchestrator/test', ({ request }) => {
        requestedProvider = new URL(request.url).searchParams.get('provider')
        return HttpResponse.json(probeBody({ provider: 'manual', probeAvailable: true, message: 'gateway reachable' }))
      }),
    )
    const user = setupUser()
    wrap('kubernetes')

    await user.click(screen.getByRole('combobox', { name: /provider to test/i }))
    await user.click(await screen.findByRole('option', { name: /manual/i }))
    await user.click(screen.getByRole('button', { name: /test|probe/i }))

    await screen.findByTestId('probe-result')
    expect(requestedProvider).toBe('manual')
  })
})
