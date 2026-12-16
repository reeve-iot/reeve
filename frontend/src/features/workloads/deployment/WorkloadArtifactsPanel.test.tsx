import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import { WorkloadArtifactsPanel } from './WorkloadArtifactsPanel'
import type { WorkloadArtifactResponse } from '../../../contracts/generated/workloads'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

const ID = '33333333-3333-3333-3333-333333333333'

function artifact(overrides: Partial<WorkloadArtifactResponse> = {}): WorkloadArtifactResponse {
  return {
    instanceId: ID,
    format: 'compose',
    externalGatewayUrl: 'wss://gateway.example/ws',
    externalGatewayUrlWarnings: [],
    tokenRevealed: false,
    workloads: [
      {
        workloadId: 'main',
        format: 'compose',
        primaryContent: 'services:\n  app:\n    image: demo',
        error: null,
        secretOneLiner: null,
        notes: ['chmod 600 the file'],
      },
    ],
    ...overrides,
  }
}

describe('WorkloadArtifactsPanel — reveal-once render', () => {
  it('renders the rendered artifact document for the default format', async () => {
    const spy = vi.spyOn(apiClient.workloads, 'artifacts').mockResolvedValue(artifact())

    wrap(<WorkloadArtifactsPanel id={ID} pluginTypeId="com.example.demo" canApprove={false} />)

    await userEvent.click(await screen.findByTestId('workload-artifacts-render-button'))

    expect(await screen.findByText(/services:/)).toBeInTheDocument()
    expect(spy).toHaveBeenCalledWith(ID, { format: 'compose' }, expect.anything())
  })

  it('does not offer the reveal-token control when the operator lacks workloads.approve', async () => {
    vi.spyOn(apiClient.workloads, 'artifacts').mockResolvedValue(artifact())

    wrap(<WorkloadArtifactsPanel id={ID} pluginTypeId="com.example.demo" canApprove={false} />)

    expect(screen.queryByTestId('workload-artifacts-reveal-toggle')).toBeNull()
  })

  it('reveals the live token only through the explicit POST, once per press, and never through the query', async () => {
    const query = vi.spyOn(apiClient.workloads, 'artifacts').mockResolvedValue(artifact())
    const reveal = vi.spyOn(apiClient.workloads, 'revealArtifacts').mockResolvedValue(
      artifact({ tokenRevealed: true }),
    )

    wrap(<WorkloadArtifactsPanel id={ID} pluginTypeId="com.example.demo" canApprove />)

    expect(await screen.findByTestId('workload-artifacts-reveal-toggle')).toBeInTheDocument()
    await userEvent.click(screen.getByLabelText('Reveal live token'))
    await userEvent.click(screen.getByTestId('workload-artifacts-render-button'))

    expect(await screen.findByText(/services:/)).toBeInTheDocument()
    expect(reveal).toHaveBeenCalledTimes(1)
    expect(reveal).toHaveBeenCalledWith(ID, { format: 'compose' })
    expect(query).not.toHaveBeenCalled()
  })

  it.each([
    ['com.example.demo', /LIVE gateway token\. Each render issues a new token/],
    ['plugin-pool', /pool's LIVE token, REEVE_POOL_TOKEN\. A render issues no new one.*new token in Plugins, Pools/],
    ['media-plane', /media plane's LIVE password, MTX_AUTHINTERNALUSERS_0_PASS\. A render issues no new one.*remove the media plane with its data/],
  ])('warns of the credential a revealed artifact of a %s workload embeds and how to revoke it', async (pluginTypeId, warning) => {
    vi.spyOn(apiClient.workloads, 'artifacts').mockResolvedValue(artifact())

    wrap(<WorkloadArtifactsPanel id={ID} pluginTypeId={pluginTypeId} canApprove />)

    await userEvent.click(await screen.findByLabelText('Reveal live token'))

    expect(screen.getByTestId('workload-artifacts-reveal-warning')).toHaveTextContent(warning)
  })

  it('disables the reveal-token control with the notice while workload operations are switched off, and still renders', async () => {
    useAuthStore.setState({
      user: buildUser(['workloads.approve'], ['Administrator'], { matterBridge: true, managedFeatures: [], workloadOperations: false }),
      status: 'authenticated',
    })
    const spy = vi.spyOn(apiClient.workloads, 'artifacts').mockResolvedValue(artifact())

    wrap(<WorkloadArtifactsPanel id={ID} pluginTypeId="com.example.demo" canApprove />)

    expect(await screen.findByLabelText('Reveal live token')).toBeDisabled()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    await userEvent.click(screen.getByTestId('workload-artifacts-render-button'))
    await waitFor(() => expect(spy).toHaveBeenCalledWith(ID, { format: 'compose' }, expect.anything()))
    useAuthStore.setState({ user: null, status: 'unknown' })
  })

  it('surfaces a per-workload render error without hiding the sibling artifacts', async () => {
    vi.spyOn(apiClient.workloads, 'artifacts').mockResolvedValue(
      artifact({
        workloads: [
          {
            workloadId: 'broken',
            format: 'compose',
            primaryContent: '',
            error: 'bad pod patch',
            secretOneLiner: null,
            notes: [],
          },
          {
            workloadId: 'ok',
            format: 'compose',
            primaryContent: 'services:\n  ok: {}',
            error: null,
            secretOneLiner: null,
            notes: [],
          },
        ],
      }),
    )

    wrap(<WorkloadArtifactsPanel id={ID} pluginTypeId="com.example.demo" canApprove={false} />)
    await userEvent.click(await screen.findByTestId('workload-artifacts-render-button'))

    expect(await screen.findByText(/bad pod patch/)).toBeInTheDocument()
    expect(screen.getByText(/ok: \{\}/)).toBeInTheDocument()
  })

  it('surfaces the API reason on a whole-render failure instead of a generic message', async () => {
    const reason =
      'externalGatewayUrl required before any artifact renders — set the externally-reachable base URL of the Reeve backend/gateway (Workloads settings → manual.externalGatewayUrl).'
    vi.spyOn(apiClient.workloads, 'artifacts').mockRejectedValue(
      new ApiError(reason, 400, 'GatewayUrlInvalid', { detail: reason }),
    )

    wrap(<WorkloadArtifactsPanel id={ID} pluginTypeId="com.example.demo" canApprove={false} />)
    await userEvent.click(await screen.findByTestId('workload-artifacts-render-button'))

    const alert = await screen.findByTestId('workload-artifacts-error')
    expect(alert).toHaveTextContent(/externalGatewayUrl required before any artifact renders/i)
  })
})
