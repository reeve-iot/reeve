import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { theme } from '../../../lib/theme'
import { server } from '../../../test/server'
import { WorkloadPrerequisitesStep } from './WorkloadPrerequisitesStep'
import type {
  WorkloadWizardState,
  WorkloadWizardTarget,
} from './wizardTypes'

function makeQueryClient() {
  return new QueryClient({
    defaultOptions: { queries: { retry: false } },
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
  repositoryId: '22222222-2222-2222-2222-222222222222',
  version: '4.5.6',
  seedKey: 'seed-2',
  moduleId: 'zwave',
  manifestJson: null,
}

function baseState(overrides: Partial<WorkloadWizardState> = {}): WorkloadWizardState {
  return {
    deploymentConsentAcknowledged: true,
    provider: 'kubernetes',
    parameters: {},
    retainedRestore: {},
    ...overrides,
  }
}

interface Harness {
  patch: ReturnType<typeof vi.fn>
  onValidityChange: ReturnType<typeof vi.fn>
}

function renderStep(stateOverrides: Partial<WorkloadWizardState> = {}): Harness {
  const patch = vi.fn()
  const onValidityChange = vi.fn()
  const state = baseState(stateOverrides)
  render(
    <Wrapper>
      <WorkloadPrerequisitesStep
        target={target}
        state={state}
        patch={patch}
        onValidityChange={onValidityChange}
        userPermissions={['integrations.manage']}
      />
    </Wrapper>,
  )
  return { patch, onValidityChange }
}

function preflightBlockingResponse() {
  return {
    ok: true,
    error: null,
    provider: 'kubernetes',
    allPassed: false,
    hasBlockingError: true,
    workloads: [
      {
        workloadId: 'zwave-controller',
        allPassed: false,
        hasBlockingError: true,
        checks: [
          {
            id: 'k8s.enabled',
            severity: 'info',
            passed: true,
            message: 'workloads.kubernetes.enabled is set',
            fixSnippet: null,
          },
          {
            id: 'node.label',
            severity: 'error',
            passed: false,
            message: 'No node carries label reeve-iot.dev/has-zwave-radio=true',
            fixSnippet: 'kubectl label node worker3 reeve-iot.dev/has-zwave-radio=true',
          },
          {
            id: 'psa.warn',
            severity: 'warning',
            passed: false,
            message: 'Namespace PSA is baseline, not restricted',
            fixSnippet: null,
          },
        ],
      },
    ],
  }
}

function preflightWarningsOnlyResponse() {
  return {
    ok: true,
    error: null,
    provider: 'kubernetes',
    allPassed: false,
    hasBlockingError: false,
    workloads: [
      {
        workloadId: 'zwave-controller',
        allPassed: false,
        hasBlockingError: false,
        checks: [
          {
            id: 'psa.warn',
            severity: 'warning',
            passed: false,
            message: 'Namespace PSA is baseline, not restricted',
            fixSnippet: 'kubectl label namespace reeve pod-security.kubernetes.io/enforce=restricted',
          },
        ],
      },
    ],
  }
}

function preflightWithChecks(checks: Array<{ id: string; severity: string; passed: boolean; message: string }>) {
  return {
    ok: true,
    error: null,
    provider: 'kubernetes',
    allPassed: checks.every((check) => check.passed),
    hasBlockingError: checks.some((check) => !check.passed && check.severity === 'error'),
    workloads: [
      {
        workloadId: 'zwave-controller',
        allPassed: checks.every((check) => check.passed),
        hasBlockingError: checks.some((check) => !check.passed && check.severity === 'error'),
        checks: checks.map((check) => ({ ...check, fixSnippet: null })),
      },
    ],
  }
}

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

describe('WorkloadPrerequisitesStep', () => {
  it('renders per-check pass/fail messages and the fix snippet for a failing check', async () => {
    server.use(
      http.post('/api/workloads/install-preview/preflight', () =>
        HttpResponse.json(preflightBlockingResponse()),
      ),
    )

    renderStep({ provider: 'kubernetes' })

    expect(
      await screen.findByText(/workloads.kubernetes.enabled is set/),
    ).toBeInTheDocument()
    expect(screen.getByText(/No node carries label/)).toBeInTheDocument()

    expect(screen.getByText('kubectl label node worker3 reeve-iot.dev/has-zwave-radio=true')).toBeInTheDocument()
  })

  it('surfaces a note that the checks reflect the entered parameters', async () => {
    server.use(
      http.post('/api/workloads/install-preview/preflight', () =>
        HttpResponse.json(preflightWarningsOnlyResponse()),
      ),
    )

    renderStep({ provider: 'kubernetes' })

    expect(await screen.findByTestId('preflight-parameters-note')).toBeInTheDocument()
  })

  it('a blocking Error check makes canAdvance:false', async () => {
    server.use(
      http.post('/api/workloads/install-preview/preflight', () =>
        HttpResponse.json(preflightBlockingResponse()),
      ),
    )

    const { onValidityChange } = renderStep({ provider: 'kubernetes' })

    await screen.findByText(/No node carries label/)
    await waitFor(() => {
      expect(onValidityChange).toHaveBeenLastCalledWith(
        expect.objectContaining({ canAdvance: false }),
      )
    })
  })

  it('warnings/info only (no blocking error) allow canAdvance:true', async () => {
    server.use(
      http.post('/api/workloads/install-preview/preflight', () =>
        HttpResponse.json(preflightWarningsOnlyResponse()),
      ),
    )

    const { onValidityChange } = renderStep({ provider: 'kubernetes' })

    await screen.findByText(/Namespace PSA is baseline/)
    await waitFor(() => {
      expect(onValidityChange).toHaveBeenLastCalledWith(
        expect.objectContaining({ canAdvance: true }),
      )
    })
  })

  it('global "re-run preflight" refetches — a fixed backend flips canAdvance to true', async () => {
    let call = 0
    server.use(
      http.post('/api/workloads/install-preview/preflight', () => {
        call += 1
        return HttpResponse.json(call === 1 ? preflightBlockingResponse() : preflightWarningsOnlyResponse())
      }),
    )

    const { onValidityChange } = renderStep({ provider: 'kubernetes' })

    await screen.findByText(/No node carries label/)
    await waitFor(() => {
      expect(onValidityChange).toHaveBeenLastCalledWith(
        expect.objectContaining({ canAdvance: false }),
      )
    })

    await userEvent.click(screen.getByRole('button', { name: /re-?run preflight/i }))

    await waitFor(() => {
      expect(call).toBe(2)
    })
    await waitFor(() => {
      expect(onValidityChange).toHaveBeenLastCalledWith(
        expect.objectContaining({ canAdvance: true }),
      )
    })
  })

  it('fails closed: a preflight fetch error reports canAdvance:false with a blockingReason', async () => {
    server.use(
      http.post('/api/workloads/install-preview/preflight', () =>
        HttpResponse.json({ title: 'Server error', status: 500 }, { status: 500 }),
      ),
    )

    const { onValidityChange } = renderStep({ provider: 'kubernetes' })

    await waitFor(() => {
      expect(onValidityChange).toHaveBeenLastCalledWith(
        expect.objectContaining({ canAdvance: false, blockingReason: expect.any(String) }),
      )
    })
  })

  it('with no provider selected, prompts to pick a provider and blocks (fail-closed)', async () => {
    const requests: string[] = []
    server.use(
      http.post('/api/workloads/install-preview/preflight', () => {
        requests.push('preflight')
        return HttpResponse.json(preflightWarningsOnlyResponse())
      }),
    )

    const { onValidityChange } = renderStep({ provider: null })

    expect(await screen.findByText(/pick a provider first/i)).toBeInTheDocument()
    expect(requests).toHaveLength(0)
    await waitFor(() => {
      expect(onValidityChange).toHaveBeenLastCalledWith(
        expect.objectContaining({ canAdvance: false }),
      )
    })
  })

  it('with every named attachment present the step is ready and shows no route or probe content', async () => {
    const names = ['iot-macvlan', 'lab-macvlan']
    server.use(
      http.post('/api/workloads/install-preview/preflight', () =>
        HttpResponse.json({
          ok: true,
          error: null,
          provider: 'docker',
          allPassed: true,
          hasBlockingError: false,
          workloads: [
            {
              workloadId: 'zwave-controller',
              allPassed: true,
              hasBlockingError: false,
              checks: [
                {
                  id: 'network-attachment-exists',
                  severity: 'info',
                  passed: true,
                  message: `'${names.join("', '")}' are present on the Docker provider.`,
                  fixSnippet: null,
                },
              ],
            },
          ],
        }),
      ),
    )

    const { onValidityChange } = renderStep({
      provider: 'docker',
      parameters: { 'network.mode': 'operatorNetwork', 'network.attachments': names.join(',') },
    })

    await screen.findByText(/'iot-macvlan', 'lab-macvlan' are present/)
    await waitFor(() => expect(onValidityChange).toHaveBeenLastCalledWith({ canAdvance: true }))
    expect(screen.queryByText(/route|probe/i)).toBeNull()
    expect(document.querySelector('[data-testid^="route-probe"]')).toBeNull()
  })

  it('a per-item "re-run preflight" button also refetches', async () => {
    let call = 0
    server.use(
      http.post('/api/workloads/install-preview/preflight', () => {
        call += 1
        return HttpResponse.json(preflightBlockingResponse())
      }),
    )

    renderStep({ provider: 'kubernetes' })

    await screen.findByText(/No node carries label/)
    expect(call).toBe(1)

    const perItemButtons = screen.getAllByRole('button', { name: /re-?run/i })
    expect(perItemButtons.length).toBeGreaterThan(1)
    await userEvent.click(perItemButtons[0])

    await waitFor(() => {
      expect(call).toBe(2)
    })
  })
})

describe('WorkloadPrerequisitesStep — degradation notes', () => {
  const calmLine = 'Reeve adjusted this automatically; you do not need to do anything.'

  it('shows a passed degradation as a calm note without Re-run and keeps the card green', async () => {
    server.use(
      http.post('/api/workloads/install-preview/preflight', () =>
        HttpResponse.json(
          preflightWithChecks([
            { id: 'k8s.enabled', severity: 'info', passed: true, message: 'Kubernetes is enabled' },
            { id: 'feature-degraded:health.http', severity: 'info', passed: true, message: 'Health checks are not run.' },
          ]),
        ),
      ),
    )

    const { onValidityChange } = renderStep({ provider: 'kubernetes' })

    const row = await screen.findByTestId('preflight-check-feature-degraded:health.http')
    expect(row).toHaveTextContent('Health checks are not run.')
    expect(row).toHaveTextContent(calmLine)
    expect(within(row).queryByRole('button', { name: /re-run/i })).not.toBeInTheDocument()
    expect(within(row).getByTestId('InfoIcon')).toBeInTheDocument()

    const card = screen.getByTestId('preflight-workload-zwave-controller')
    expect(within(card).queryByTestId('WarningAmberIcon')).not.toBeInTheDocument()
    expect(within(card).getAllByTestId('CheckCircleIcon').length).toBeGreaterThan(0)
    await waitFor(() => {
      expect(onValidityChange).toHaveBeenLastCalledWith(expect.objectContaining({ canAdvance: true }))
    })
  })

  it('shows a failed degradation warning as amber without Re-run, and does not block', async () => {
    server.use(
      http.post('/api/workloads/install-preview/preflight', () =>
        HttpResponse.json(
          preflightWithChecks([
            { id: 'feature-degraded:escape.podPatch', severity: 'warning', passed: false, message: 'The pod patch is skipped.' },
          ]),
        ),
      ),
    )

    const { onValidityChange } = renderStep({ provider: 'kubernetes' })

    const row = await screen.findByTestId('preflight-check-feature-degraded:escape.podPatch')
    expect(row).toHaveTextContent('The pod patch is skipped.')
    expect(row).not.toHaveTextContent(calmLine)
    expect(within(row).queryByRole('button', { name: /re-run/i })).not.toBeInTheDocument()
    expect(within(row).getByTestId('WarningAmberIcon')).toBeInTheDocument()

    const card = screen.getByTestId('preflight-workload-zwave-controller')
    expect(within(card).getAllByTestId('WarningAmberIcon')).toHaveLength(2)
    await waitFor(() => {
      expect(onValidityChange).toHaveBeenLastCalledWith(expect.objectContaining({ canAdvance: true }))
    })
  })

  it('still offers Re-run for an ordinary failed warning', async () => {
    server.use(
      http.post('/api/workloads/install-preview/preflight', () =>
        HttpResponse.json(preflightWarningsOnlyResponse()),
      ),
    )

    renderStep({ provider: 'kubernetes' })

    const row = await screen.findByTestId('preflight-check-psa.warn')
    expect(within(row).getByRole('button', { name: /re-run/i })).toBeInTheDocument()
  })

  it('still blocks on an error check next to a degradation note', async () => {
    server.use(
      http.post('/api/workloads/install-preview/preflight', () =>
        HttpResponse.json(
          preflightWithChecks([
            { id: 'node.label', severity: 'error', passed: false, message: 'No node carries the label' },
            { id: 'feature-degraded:health.http', severity: 'info', passed: true, message: 'Health checks are not run.' },
          ]),
        ),
      ),
    )

    const { onValidityChange } = renderStep({ provider: 'kubernetes' })

    await screen.findByText(/No node carries the label/)
    await waitFor(() => {
      expect(onValidityChange).toHaveBeenLastCalledWith(expect.objectContaining({ canAdvance: false }))
    })
  })
})
