import { useState } from 'react'
import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { theme } from '../../../lib/theme'
import { server } from '../../../test/server'
import { orchestratorResponseWire, probeResultWire } from '../../../test/workloadWire'
import { WorkloadProviderStep } from './WorkloadProviderStep'
import type {
  WorkloadWizardState,
  WorkloadWizardStepProps,
  WorkloadWizardTarget,
} from './wizardTypes'

function makeQueryClient() {
  return new QueryClient({
    defaultOptions: {
      queries: { retry: false },
      mutations: { retry: false },
    },
  })
}

function Wrapper({ children }: { children: React.ReactNode }) {
  return (
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={makeQueryClient()}>
        <MemoryRouter>{children}</MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>
  )
}

const target: WorkloadWizardTarget = {
  repositoryId: '11111111-1111-1111-1111-111111111111',
  version: '1.2.3',
  seedKey: 'seed-1',
  moduleId: 'zwave',
  manifestJson: null,
}

function baseState(overrides: Partial<WorkloadWizardState> = {}): WorkloadWizardState {
  return {
    deploymentConsentAcknowledged: true,
    provider: null,
    parameters: {},
    retainedRestore: {},
    ...overrides,
  }
}

interface Harness {
  patch: ReturnType<typeof vi.fn>
  onValidityChange: ReturnType<typeof vi.fn>
}

function StepHost({
  stateOverrides,
  patch,
  onValidityChange,
  props,
}: {
  stateOverrides: Partial<WorkloadWizardState>
  patch: (p: Partial<WorkloadWizardState>) => void
  onValidityChange: (v: unknown) => void
  props: Partial<WorkloadWizardStepProps>
}) {
  const [state, setState] = useState<WorkloadWizardState>(() => baseState(stateOverrides))
  return (
    <WorkloadProviderStep
      target={target}
      state={state}
      patch={(partial) => {
        patch(partial)
        setState((prev) => ({ ...prev, ...partial }))
      }}
      onValidityChange={(v) => onValidityChange(v)}
      userPermissions={['integrations.manage']}
      {...props}
    />
  )
}

function renderStep(
  stateOverrides: Partial<WorkloadWizardState> = {},
  props: Partial<WorkloadWizardStepProps> = {},
): Harness {
  const patch = vi.fn()
  const onValidityChange = vi.fn()
  render(
    <Wrapper>
      <StepHost
        stateOverrides={stateOverrides}
        patch={patch}
        onValidityChange={onValidityChange}
        props={props}
      />
    </Wrapper>,
  )
  return { patch, onValidityChange }
}

function settingsResponse() {
  return {
    ...orchestratorResponseWire(),
    effectiveProvider: 'kubernetes',
    autoDetected: true,
    providers: [
      { provider: 'kubernetes', displayName: null, compiledIn: true, unavailableReason: null, features: {} },
      { provider: 'docker', displayName: null, compiledIn: false, unavailableReason: 'Docker is not compiled into this build', features: {} },
      {
        provider: 'manual',
        displayName: null,
        compiledIn: true,
        unavailableReason: null,
        features: {},
      },
    ],
  }
}

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

describe('WorkloadProviderStep', () => {
  it('renders a card per known provider and marks the EFFECTIVE one as in use (no binding free-select)', async () => {
    server.use(
      http.get('/api/integrations/workload-orchestrator', () => HttpResponse.json(settingsResponse())),
    )

    renderStep()

    const k8sCard = await screen.findByTestId('provider-card-kubernetes')
    const dockerCard = screen.getByTestId('provider-card-docker')

    expect(within(k8sCard).getByText(/in use/i)).toBeInTheDocument()

    expect(within(dockerCard).getByText(/Docker is not compiled into this build/)).toBeInTheDocument()

    expect(screen.queryByRole('button', { name: /^select$/i })).not.toBeInTheDocument()
  })

  it('pre-selects the effective/auto-detected provider and reports canAdvance:true on mount', async () => {
    server.use(
      http.get('/api/integrations/workload-orchestrator', () => HttpResponse.json(settingsResponse())),
    )

    const { patch, onValidityChange } = renderStep()

    await waitFor(() => {
      expect(patch).toHaveBeenCalledWith(expect.objectContaining({ provider: 'kubernetes' }))
    })
    await waitFor(() => {
      expect(onValidityChange).toHaveBeenLastCalledWith(
        expect.objectContaining({ canAdvance: true }),
      )
    })
  })

  it('binds state.provider to the EFFECTIVE provider (not a free-select) even when others are compiled-in', async () => {
    server.use(
      http.get('/api/integrations/workload-orchestrator', () =>
        HttpResponse.json({
          ...orchestratorResponseWire(),
          effectiveProvider: 'kubernetes',
          autoDetected: true,
          providers: [
            { provider: 'kubernetes', displayName: null, compiledIn: true, unavailableReason: null, features: {} },
            { provider: 'manual', displayName: null, compiledIn: true, unavailableReason: null, features: {} },
          ],
        }),
      ),
    )

    const { patch } = renderStep({ provider: null }, {})

    await screen.findByTestId('provider-card-kubernetes')
    await waitFor(() => {
      expect(patch).toHaveBeenCalledWith(expect.objectContaining({ provider: 'kubernetes' }))
    })
    expect(patch).not.toHaveBeenCalledWith(expect.objectContaining({ provider: 'manual' }))
    expect(screen.queryByRole('button', { name: /^select$/i })).not.toBeInTheDocument()
  })

  it('guides to settings and blocks when the effective provider is NOT compiled-in (no provider usable)', async () => {
    server.use(
      http.get('/api/integrations/workload-orchestrator', () =>
        HttpResponse.json({
          ...orchestratorResponseWire(),
          effectiveProvider: 'docker',
          autoDetected: false,
          providers: [
            { provider: 'kubernetes', displayName: null, compiledIn: true, unavailableReason: null, features: {} },
            { provider: 'docker', displayName: null, compiledIn: false, unavailableReason: 'Docker is not compiled into this build', features: {} },
          ],
        }),
      ),
    )

    const { onValidityChange, patch } = renderStep({ provider: null })

    await screen.findByTestId('provider-card-docker')
    await waitFor(() => {
      expect(onValidityChange).toHaveBeenLastCalledWith(
        expect.objectContaining({ canAdvance: false }),
      )
    })
    expect(patch).not.toHaveBeenCalled()
    expect(screen.getByTestId('provider-configure-hint')).toBeInTheDocument()
  })

  it('states the step is read-only and links to the Integrations → Workloads settings page', async () => {
    server.use(
      http.get('/api/integrations/workload-orchestrator', () => HttpResponse.json(settingsResponse())),
    )

    renderStep()

    const notice = await screen.findByTestId('provider-step-readonly-notice')
    expect(within(notice).getByText(/nothing to choose/i)).toBeInTheDocument()

    const link = within(notice).getByRole('link', { name: /integrations.*workloads/i })
    expect(link).toHaveAttribute('href', '/app/admin/integrations/workload-orchestrator')
    expect(link).toHaveAttribute('target', '_blank')
  })

  it('tells an operator without integrations.manage to ask an administrator (no dead link)', async () => {
    server.use(
      http.get('/api/integrations/workload-orchestrator', () => HttpResponse.json(settingsResponse())),
    )

    renderStep({}, { userPermissions: [] })

    const notice = await screen.findByTestId('provider-step-readonly-notice')
    expect(within(notice).getByText(/administrator/i)).toBeInTheDocument()
    expect(within(notice).queryByRole('link')).not.toBeInTheDocument()
  })

  it('labels a compiled-in but non-effective provider as not used, and shows the in-use card first', async () => {
    server.use(
      http.get('/api/integrations/workload-orchestrator', () =>
        HttpResponse.json({
          ...orchestratorResponseWire(),
          effectiveProvider: 'manual',
          autoDetected: true,
          providers: [
            { provider: 'kubernetes', displayName: null, compiledIn: true, unavailableReason: null, features: {} },
            { provider: 'docker', displayName: null, compiledIn: false, unavailableReason: 'Docker is not compiled into this build', features: {} },
            { provider: 'manual', displayName: null, compiledIn: true, unavailableReason: null, features: {} },
          ],
        }),
      ),
    )

    renderStep()

    const manualCard = await screen.findByTestId('provider-card-manual')
    const k8sCard = screen.getByTestId('provider-card-kubernetes')

    expect(within(k8sCard).getByText(/^not used$/i)).toBeInTheDocument()
    expect(within(manualCard).getByText(/^in use$/i)).toBeInTheDocument()

    const cards = screen.getAllByTestId(/^provider-card-/)
    expect(cards[0]).toBe(manualCard)
  })

  it('test-connection button runs the probe and shows kubernetes capability results', async () => {
    server.use(
      http.get('/api/integrations/workload-orchestrator', () => HttpResponse.json(settingsResponse())),
      http.post('/api/integrations/workload-orchestrator/test', ({ request }) => {
        const url = new URL(request.url)
        expect(url.searchParams.get('provider')).toBe('kubernetes')
        return HttpResponse.json(probeResultWire({
          provider: 'kubernetes',
          probeAvailable: true,
          message: null,
          canListNodes: true,
          storageClasses: ['standard'],
          psaEnforcementLabels: { 'pod-security.kubernetes.io/enforce': 'restricted' },
          apiServerReachable: true,
        }))
      }),
    )

    renderStep()

    const k8sCard = await screen.findByTestId('provider-card-kubernetes')
    await userEvent.click(within(k8sCard).getByRole('button', { name: /test connection/i }))

    expect(await within(k8sCard).findByText(/can.?list.?nodes/i)).toBeInTheDocument()
    expect(within(k8sCard).getByText(/restricted/)).toBeInTheDocument()
    expect(within(k8sCard).getByText(/standard/)).toBeInTheDocument()
  })

  it('test-connection surfaces the manual-gateway probe fields', async () => {
    server.use(
      http.get('/api/integrations/workload-orchestrator', () =>
        HttpResponse.json({
          ...orchestratorResponseWire(),
          effectiveProvider: 'manual',
          autoDetected: true,
          providers: [
            { provider: 'kubernetes', displayName: null, compiledIn: true, unavailableReason: null, features: {} },
            { provider: 'manual', displayName: null, compiledIn: true, unavailableReason: null, features: {} },
          ],
        }),
      ),
      http.post('/api/integrations/workload-orchestrator/test', ({ request }) => {
        const url = new URL(request.url)
        expect(url.searchParams.get('provider')).toBe('manual')
        return HttpResponse.json(probeResultWire({
          provider: 'manual',
          probeAvailable: true,
          message: null,
          gatewayReachable: true,
          webSocketUpgradeSupported: true,
          warnings: ['gateway certificate is self-signed'],
        }))
      }),
    )

    renderStep()

    const manualCard = await screen.findByTestId('provider-card-manual')
    await userEvent.click(within(manualCard).getByRole('button', { name: /test connection/i }))

    const probe = await within(manualCard).findByTestId('probe-result-manual')
    expect(within(probe).getByText(/gateway reachable/i)).toBeInTheDocument()
    expect(within(probe).getByText(/self-signed/)).toBeInTheDocument()
  })

  it('test-connection omits the WebSocket fact when the probe left the upgrade unknown', async () => {
    server.use(
      http.get('/api/integrations/workload-orchestrator', () =>
        HttpResponse.json({
          ...orchestratorResponseWire(),
          effectiveProvider: 'manual',
          autoDetected: true,
          providers: [
            { provider: 'kubernetes', displayName: null, compiledIn: true, unavailableReason: null, features: {} },
            { provider: 'manual', displayName: null, compiledIn: true, unavailableReason: null, features: {} },
          ],
        }),
      ),
      http.post('/api/integrations/workload-orchestrator/test', () =>
        HttpResponse.json(probeResultWire({
          provider: 'manual',
          probeAvailable: true,
          message: 'Gateway answered 404 Not Found — reachable, but the probe dials the base URL only.',
          gatewayReachable: true,
          webSocketUpgradeSupported: null,
          warnings: [],
        })),
      ),
    )

    renderStep()

    const manualCard = await screen.findByTestId('provider-card-manual')
    await userEvent.click(within(manualCard).getByRole('button', { name: /test connection/i }))

    const probe = await within(manualCard).findByTestId('probe-result-manual')
    expect(within(probe).getByText(/gateway reachable/i)).toBeInTheDocument()
    expect(within(probe).queryByText(/webSocket upgrade supported/i)).not.toBeInTheDocument()
    expect(within(probe).queryByTestId('ErrorIcon')).not.toBeInTheDocument()
    expect(within(probe).getAllByTestId('CheckCircleIcon')).toHaveLength(1)
  })
})
