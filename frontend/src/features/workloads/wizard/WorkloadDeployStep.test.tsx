import { useState } from 'react'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { server } from '../../../test/server'
import { useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import type {
  ConsentPrivilegeItem,
  WorkloadConsentPreviewResponse,
  WorkloadInstanceDetailResponse,
  WorkloadInstanceListResponse,
  WorkloadInstanceSummary,
  WorkloadLogsResponse,
} from '../../../contracts/generated/workloads'
import { WorkloadDeployStep, type WorkloadDeployInstallState } from './WorkloadDeployStep'
import type { WorkloadWizardState, WorkloadWizardTarget } from './wizardTypes'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

const TARGET: WorkloadWizardTarget = {
  repositoryId: '11111111-1111-1111-1111-111111111111',
  version: '1.0.0',
  seedKey: 'seed',
  moduleId: 'acme/zwave',
  manifestJson: null,
}

const STATE: WorkloadWizardState = {
  deploymentConsentAcknowledged: true,
  provider: 'kubernetes',
  parameters: {},
  retainedRestore: {},
}

const INSTANCE_ID = '22222222-2222-2222-2222-222222222222'
const WL_ID = '33333333-3333-3333-3333-333333333333'

function wlInstance(over: Partial<WorkloadInstanceSummary>): WorkloadInstanceSummary {
  return {
    id: WL_ID,
    pluginInstanceId: INSTANCE_ID,
    pluginTypeId: 'acme/zwave',
    workloadId: 'zwave-adapter',
    kind: null,
    provider: 'kubernetes',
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
    ...over,
  }
}

function consentBody(
  privileges: ConsentPrivilegeItem[] = [],
  overrides: Partial<WorkloadConsentPreviewResponse> = {},
): WorkloadConsentPreviewResponse {
  return {
    ok: true,
    error: null,
    repositoryId: TARGET.repositoryId,
    version: TARGET.version,
    pluginTypeId: 'acme/zwave',
    provider: null,
    requiresApprove: false,
    workloads: [
      {
        workloadId: 'zwave-adapter',
        imageRef: 'ghcr.io/acme/zwave:1.0.0',
        imageDigest: null,
        registryHost: 'ghcr.io',
        crossRegistry: false,
        privileges,
        volumes: [],
        authorDisplayName: null,
        authorDescription: null,
        authorMdnsJustification: null,
        unsupportedPodPatch: null,
        dangerousPointers: [],
        requiresApprove: false,
        reservedParameters: [],
      },
    ],
    ...overrides,
  }
}

interface RenderStepOptions {
  state?: WorkloadWizardState
  patch?: (partial: Partial<WorkloadWizardState>) => void
  userPermissions?: string[]
  consent?: WorkloadConsentPreviewResponse
  consentFails?: boolean
  consentBodies?: unknown[]
  consentInherited?: boolean
}

function renderStep(
  install: WorkloadDeployInstallState,
  onDeploy = vi.fn(),
  opts: RenderStepOptions = {},
) {
  useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
  server.use(
    http.post('/api/workloads/install-preview/consent', async ({ request }) => {
      opts.consentBodies?.push(await request.json())
      if (opts.consentFails) return new HttpResponse(null, { status: 500 })
      return HttpResponse.json(opts.consent ?? consentBody())
    }),
  )
  const onValidityChange = vi.fn()
  const result = wrap(
    <WorkloadDeployStep
      target={TARGET}
      state={opts.state ?? STATE}
      patch={opts.patch ?? vi.fn()}
      onValidityChange={onValidityChange}
      userPermissions={opts.userPermissions ?? ['integrations.manage']}
      install={install}
      onDeploy={onDeploy}
      consentInherited={opts.consentInherited}
    />,
  )
  return { ...result, onValidityChange }
}

describe('WorkloadDeployStep — trigger', () => {
  it('shows a Deploy button while idle and fires onDeploy on click', async () => {
    const onDeploy = vi.fn()
    renderStep({ phase: 'idle', moduleInstanceId: null, errorMessage: null }, onDeploy)

    const button = await screen.findByTestId('workload-deploy-button')
    await userEvent.click(button)
    expect(onDeploy).toHaveBeenCalledTimes(1)
  })

  it('surfaces the install error message when the shell reports phase:error', async () => {
    renderStep({ phase: 'error', moduleInstanceId: null, errorMessage: 'image digest mismatch' })

    const alert = await screen.findByTestId('workload-deploy-error')
    expect(alert).toHaveTextContent('image digest mismatch')
  })

  it('offers a Retry control in phase:error that re-fires onDeploy', async () => {
    const onDeploy = vi.fn()
    renderStep({ phase: 'error', moduleInstanceId: null, errorMessage: 'transient 500' }, onDeploy)

    const retry = await screen.findByTestId('workload-deploy-retry')
    await userEvent.click(retry)
    expect(onDeploy).toHaveBeenCalledTimes(1)
  })
})

describe('WorkloadDeployStep — live status', () => {
  it('renders a state chip per workload once installed', async () => {
    server.use(
      http.get('/api/workloads', ({ request }) => {
        const url = new URL(request.url)
        expect(url.searchParams.get('pluginInstanceId')).toBe(INSTANCE_ID)
        return HttpResponse.json<WorkloadInstanceListResponse>({
          instances: [
            wlInstance({
              id: WL_ID,
              pluginInstanceId: INSTANCE_ID,
              pluginTypeId: 'acme/zwave',
              workloadId: 'zwave-adapter',
              provider: 'kubernetes',
              state: 'Healthy',
              stateReason: 'HealthObserved',
              stateMessage: 'container ready',
              observeOnly: false,
              restartCount: 0,
            }),
          ],
          pluginHealth: [],
        })
      }),
    )

    renderStep({ phase: 'installed', moduleInstanceId: INSTANCE_ID, errorMessage: null })

    const chip = await screen.findByTestId('workload-state-chip-zwave-adapter')
    expect(chip).toHaveTextContent('Healthy')
  })

  it('shows provider events + previous-container logs for a failing workload', async () => {
    server.use(
      http.get('/api/workloads', () =>
        HttpResponse.json<WorkloadInstanceListResponse>({
          instances: [
            wlInstance({
              id: WL_ID,
              pluginInstanceId: INSTANCE_ID,
              pluginTypeId: 'acme/zwave',
              workloadId: 'zwave-adapter',
              provider: 'kubernetes',
              state: 'VersionSkew',
              stateReason: 'ProtocolIncompatible',
              stateMessage: 'wire protocol range does not overlap the loaded module',
              observeOnly: false,
              restartCount: 4,
            }),
          ],
          pluginHealth: [],
        }),
      ),
      http.get(`/api/workloads/${WL_ID}`, () =>
        HttpResponse.json<WorkloadInstanceDetailResponse>({
          instance: wlInstance({
            id: WL_ID,
            pluginInstanceId: INSTANCE_ID,
            pluginTypeId: 'acme/zwave',
            workloadId: 'zwave-adapter',
            provider: 'kubernetes',
            state: 'VersionSkew',
            stateReason: 'ProtocolIncompatible',
            observeOnly: false,
            restartCount: 4,
          }),
          status: {
            phase: 'Failed',
            providerReady: false,
            restartCount: 4,
            message: 'CrashLoopBackOff: container exited with code 1',
            observedImage: 'ghcr.io/acme/zwave:1.0.0',
          },
          recentEvents: [],
          reservedParameters: [],
        }),
      ),
      http.get(`/api/workloads/${WL_ID}/logs`, ({ request }) => {
        const url = new URL(request.url)
        expect(url.searchParams.get('previous')).toBe('true')
        return HttpResponse.json<WorkloadLogsResponse>({
          providerAvailable: true,
          lines: [
            { text: 'FATAL: /dev/ttyUSB0 not found', atUtc: null, isRestartMarker: false, isGapMarker: false },
          ],
          truncated: false,
          message: null,
        })
      }),
    )

    renderStep({ phase: 'installed', moduleInstanceId: INSTANCE_ID, errorMessage: null })

    const chip = await screen.findByTestId('workload-state-chip-zwave-adapter')
    expect(chip).toHaveTextContent('VersionSkew')

    await screen.findByTestId('workload-diagnostics-zwave-adapter')
    await waitFor(() =>
      expect(screen.getByText(/CrashLoopBackOff: container exited with code 1/)).toBeInTheDocument(),
    )
    const logs = await screen.findByTestId('workload-logs-zwave-adapter')
    expect(logs).toHaveTextContent('FATAL: /dev/ttyUSB0 not found')
  })

  it('shows live progress + current-container logs for a settling workload', async () => {
    server.use(
      http.get('/api/workloads', () =>
        HttpResponse.json<WorkloadInstanceListResponse>({
          instances: [
            wlInstance({
              id: WL_ID,
              pluginInstanceId: INSTANCE_ID,
              pluginTypeId: 'acme/zwave',
              workloadId: 'zwave-adapter',
              provider: 'docker',
              state: 'Deploying',
              stateReason: 'Progressing',
              stateMessage: 'Waiting for a qualifying health signal.',
              observeOnly: false,
              restartCount: 0,
            }),
          ],
          pluginHealth: [],
        }),
      ),
      http.get(`/api/workloads/${WL_ID}`, () =>
        HttpResponse.json<WorkloadInstanceDetailResponse>({
          instance: wlInstance({
            id: WL_ID,
            pluginInstanceId: INSTANCE_ID,
            pluginTypeId: 'acme/zwave',
            workloadId: 'zwave-adapter',
            provider: 'docker',
            state: 'Deploying',
            stateReason: 'Progressing',
            observeOnly: false,
            restartCount: 0,
          }),
          status: { phase: 'Provisioning', providerReady: false, restartCount: 0, message: 'pulling image', observedImage: null },
          recentEvents: [],
          reservedParameters: [],
        }),
      ),
      http.get(`/api/workloads/${WL_ID}/logs`, ({ request }) => {
        expect(new URL(request.url).searchParams.get('previous')).toBe('false')
        return HttpResponse.json<WorkloadLogsResponse>({
          providerAvailable: true,
          lines: [{ text: 'Started Bluetooth LE discovery on hci1', atUtc: null, isRestartMarker: false, isGapMarker: false }],
          truncated: false,
          message: null,
        })
      }),
    )

    renderStep({ phase: 'installed', moduleInstanceId: INSTANCE_ID, errorMessage: null })

    const live = await screen.findByTestId('workload-live-zwave-adapter')
    expect(live).toBeInTheDocument()
    await waitFor(() => expect(screen.getByText(/Provider phase: Provisioning/)).toBeInTheDocument())
    const logs = await screen.findByTestId('workload-live-logs-zwave-adapter')
    expect(logs).toHaveTextContent('Started Bluetooth LE discovery on hci1')
    expect(screen.getByTestId('workload-live-logs-toggle-zwave-adapter')).toHaveTextContent(/hide live logs/i)
  })

  it('surfaces the stateReason for a PendingConfiguration workload', async () => {
    server.use(
      http.get('/api/workloads', () =>
        HttpResponse.json<WorkloadInstanceListResponse>({
          instances: [
            wlInstance({
              id: WL_ID,
              pluginInstanceId: INSTANCE_ID,
              pluginTypeId: 'acme/zwave',
              workloadId: 'zwave-adapter',
              provider: 'kubernetes',
              state: 'PendingConfiguration',
              stateReason: 'SetParameters rejected: serialPort /dev/ttyUSB9 does not exist on any node',
              stateMessage: null,
              observeOnly: false,
              restartCount: 0,
            }),
          ],
          pluginHealth: [],
        }),
      ),
    )

    renderStep({ phase: 'installed', moduleInstanceId: INSTANCE_ID, errorMessage: null })

    const chip = await screen.findByTestId('workload-state-chip-zwave-adapter')
    expect(chip).toHaveTextContent('PendingConfiguration')
    expect(
      await screen.findByText(/SetParameters rejected: serialPort \/dev\/ttyUSB9 does not exist on any node/),
    ).toBeInTheDocument()
  })

  it('renders a determinate pull-progress bar when provisioningPercent is present', async () => {
    server.use(
      http.get('/api/workloads', () =>
        HttpResponse.json<WorkloadInstanceListResponse>({
          instances: [
            wlInstance({
              id: WL_ID,
              pluginInstanceId: INSTANCE_ID,
              pluginTypeId: 'acme/zwave',
              workloadId: 'zwave-adapter',
              provider: 'docker',
              state: 'Deploying',
              stateReason: 'Provisioning',
              stateMessage: 'Pulling image… 45% (12/26 MB)',
              provisioningPercent: 45,
              observeOnly: false,
              restartCount: 0,
            }),
          ],
          pluginHealth: [],
        }),
      ),
    )

    renderStep({ phase: 'installed', moduleInstanceId: INSTANCE_ID, errorMessage: null })

    const bar = await screen.findByTestId('workload-pull-progress-zwave-adapter')
    expect(bar).toHaveAttribute('role', 'progressbar')
    expect(bar).toHaveAttribute('aria-valuenow', '45')
    expect(screen.getByText(/Pulling image… 45% \(12\/26 MB\)/)).toBeInTheDocument()
  })

  it('falls back to an indeterminate bar while Deploying without a percent', async () => {
    server.use(
      http.get('/api/workloads', () =>
        HttpResponse.json<WorkloadInstanceListResponse>({
          instances: [
            wlInstance({
              id: WL_ID,
              pluginInstanceId: INSTANCE_ID,
              pluginTypeId: 'acme/zwave',
              workloadId: 'zwave-adapter',
              provider: 'docker',
              state: 'Deploying',
              stateReason: 'Provisioning',
              stateMessage: 'Applying desired spec.',
              observeOnly: false,
              restartCount: 0,
            }),
          ],
          pluginHealth: [],
        }),
      ),
    )

    renderStep({ phase: 'installed', moduleInstanceId: INSTANCE_ID, errorMessage: null })

    const bar = await screen.findByTestId('workload-pull-progress-zwave-adapter')
    expect(bar).not.toHaveAttribute('aria-valuenow')
  })

  it.each([
    ['with a pull percent', 45],
    ['without a pull percent', null],
  ])('renders exactly one progress bar per settling workload row (%s)', async (_label, percent) => {
    server.use(
      http.get('/api/workloads', () =>
        HttpResponse.json<WorkloadInstanceListResponse>({
          instances: [
            wlInstance({
              id: WL_ID,
              pluginInstanceId: INSTANCE_ID,
              pluginTypeId: 'acme/zwave',
              workloadId: 'zwave-adapter',
              provider: 'docker',
              state: 'Deploying',
              stateReason: 'Progressing',
              stateMessage: 'Waiting for a qualifying health signal.',
              provisioningPercent: percent,
              observeOnly: false,
              restartCount: 0,
            }),
          ],
          pluginHealth: [],
        }),
      ),
      http.get(`/api/workloads/${WL_ID}`, () =>
        HttpResponse.json<WorkloadInstanceDetailResponse>({
          instance: wlInstance({
            id: WL_ID,
            pluginInstanceId: INSTANCE_ID,
            pluginTypeId: 'acme/zwave',
            workloadId: 'zwave-adapter',
            provider: 'docker',
            state: 'Deploying',
            stateReason: 'Progressing',
            observeOnly: false,
            restartCount: 0,
          }),
          status: { phase: 'Running', providerReady: false, restartCount: 0, message: null, observedImage: null },
          recentEvents: [],
          reservedParameters: [],
        }),
      ),
      http.get(`/api/workloads/${WL_ID}/logs`, () =>
        HttpResponse.json<WorkloadLogsResponse>({ providerAvailable: true, lines: [], truncated: false, message: null }),
      ),
    )

    renderStep({ phase: 'installed', moduleInstanceId: INSTANCE_ID, errorMessage: null })

    const row = await screen.findByTestId('workload-status-zwave-adapter')
    await screen.findByTestId('workload-live-zwave-adapter')
    await waitFor(() => expect(screen.getByText(/Provider phase: Running/)).toBeInTheDocument())

    expect(row.querySelectorAll('.MuiLinearProgress-root')).toHaveLength(1)
  })

  it('shows no progress bar for a settled (Healthy) workload', async () => {
    server.use(
      http.get('/api/workloads', () =>
        HttpResponse.json<WorkloadInstanceListResponse>({
          instances: [
            wlInstance({
              id: WL_ID,
              pluginInstanceId: INSTANCE_ID,
              pluginTypeId: 'acme/zwave',
              workloadId: 'zwave-adapter',
              provider: 'docker',
              state: 'Healthy',
              stateReason: 'HealthObserved',
              stateMessage: 'container ready',
              observeOnly: false,
              restartCount: 0,
            }),
          ],
          pluginHealth: [],
        }),
      ),
    )

    renderStep({ phase: 'installed', moduleInstanceId: INSTANCE_ID, errorMessage: null })

    await screen.findByTestId('workload-state-chip-zwave-adapter')
    expect(screen.queryByTestId('workload-pull-progress-zwave-adapter')).not.toBeInTheDocument()
  })

  it('does not fetch diagnostics for a healthy workload', async () => {
    const detailSpy = vi.fn()
    server.use(
      http.get('/api/workloads', () =>
        HttpResponse.json<WorkloadInstanceListResponse>({
          instances: [
            wlInstance({
              id: WL_ID,
              pluginInstanceId: INSTANCE_ID,
              pluginTypeId: 'acme/zwave',
              workloadId: 'zwave-adapter',
              provider: 'kubernetes',
              state: 'Healthy',
              stateReason: 'HealthObserved',
              observeOnly: false,
              restartCount: 0,
            }),
          ],
          pluginHealth: [],
        }),
      ),
      http.get(`/api/workloads/${WL_ID}`, () => {
        detailSpy()
        return HttpResponse.json<WorkloadInstanceDetailResponse>({
          instance: wlInstance({
            id: WL_ID,
            pluginInstanceId: INSTANCE_ID,
            pluginTypeId: 'acme/zwave',
            workloadId: 'zwave-adapter',
            provider: 'kubernetes',
            state: 'Healthy',
            stateReason: 'HealthObserved',
            observeOnly: false,
            restartCount: 0,
          }),
          status: null,
          recentEvents: [],
          reservedParameters: [],
        })
      }),
    )

    renderStep({ phase: 'installed', moduleInstanceId: INSTANCE_ID, errorMessage: null })

    await screen.findByTestId('workload-state-chip-zwave-adapter')
    expect(screen.queryByTestId('workload-diagnostics-zwave-adapter')).not.toBeInTheDocument()
    expect(detailSpy).not.toHaveBeenCalled()
  })
})

const CONSENT_ITEMS: ConsentPrivilegeItem[] = [
  {
    code: 'networkMode.operatorNetwork',
    label:
      'Runs on the operator-supplied network(s): iot-macvlan. The workload is reachable on, and can reach, that network segment directly.',
    severity: 'danger',
  },
  {
    code: 'network.unfiltered',
    label: 'NetworkPolicy and kube-proxy do not see this traffic.',
    severity: 'danger',
  },
  { code: 'mdns', label: 'Advertises itself over mDNS.', severity: 'info' },
  { code: 'ipv6Required', label: 'Requires IPv6 on the attachment.', severity: 'info' },
]

const CHOSEN_PARAMETERS = {
  'network.mode': 'operatorNetwork',
  'network.attachments': 'iot-macvlan',
}

function chosenState(overrides: Partial<WorkloadWizardState> = {}): WorkloadWizardState {
  return { ...STATE, deploymentConsentAcknowledged: false, parameters: CHOSEN_PARAMETERS, ...overrides }
}

describe('WorkloadDeployStep — the final consent panel, against the CHOSEN posture', () => {
  it('refetches the consent projection with the chosen parameters', async () => {
    const bodies: unknown[] = []
    renderStep({ phase: 'idle', moduleInstanceId: null, errorMessage: null }, vi.fn(), {
      state: chosenState(),
      consent: consentBody(CONSENT_ITEMS),
      consentBodies: bodies,
    })

    await screen.findByTestId('deploy-consent-recheck')
    expect(bodies).toHaveLength(1)
    expect(bodies[0]).toMatchObject({ parameters: CHOSEN_PARAMETERS })
  })

  it('renders the items against the chosen mode and names', async () => {
    renderStep({ phase: 'idle', moduleInstanceId: null, errorMessage: null }, vi.fn(), {
      state: chosenState(),
      consent: consentBody(CONSENT_ITEMS),
    })

    const panel = await screen.findByTestId('deploy-consent-recheck')
    const modeLine = await screen.findByTestId('privilege-networkMode.operatorNetwork')
    expect(panel).toContainElement(modeLine)
    expect(modeLine).toHaveTextContent('iot-macvlan')
    expect(screen.getByTestId('privilege-network.unfiltered')).toHaveAttribute('data-severity', 'danger')
  })

  it('does NOT render mdns / ipv6Required red — they sit in the advisory block', async () => {
    renderStep({ phase: 'idle', moduleInstanceId: null, errorMessage: null }, vi.fn(), {
      state: chosenState(),
      consent: consentBody(CONSENT_ITEMS),
    })

    const advisory = await screen.findByTestId('consent-advisory-zwave-adapter')
    for (const code of ['mdns', 'ipv6Required']) {
      const line = screen.getByTestId(`privilege-${code}`)
      expect(line).toHaveAttribute('data-severity', 'info')
      expect(advisory).toContainElement(line)
    }
    expect(advisory).not.toContainElement(screen.getByTestId('privilege-network.unfiltered'))
  })

  it('BLOCKS Deploy until the final list is acknowledged, and the tick patches the submitted field', async () => {
    const patch = vi.fn()
    const onDeploy = vi.fn()
    renderStep({ phase: 'idle', moduleInstanceId: null, errorMessage: null }, onDeploy, {
      state: chosenState(),
      consent: consentBody(CONSENT_ITEMS),
      patch,
    })

    await screen.findByTestId('deploy-consent-recheck')
    const button = screen.getByTestId('workload-deploy-button')
    await waitFor(() => expect(button).toBeDisabled())
    expect(screen.getByTestId('deploy-consent-blocking-reason')).toBeInTheDocument()
    fireEvent.click(button)
    expect(onDeploy).not.toHaveBeenCalled()

    await userEvent.click(document.querySelector('[data-testid="deploy-consent-ack"] input')! as HTMLElement)
    expect(patch).toHaveBeenCalledWith({ deploymentConsentAcknowledged: true })
  })

  it('lets Deploy fire once the final list IS acknowledged', async () => {
    const onDeploy = vi.fn()
    renderStep({ phase: 'idle', moduleInstanceId: null, errorMessage: null }, onDeploy, {
      state: chosenState({ deploymentConsentAcknowledged: true }),
      consent: consentBody(CONSENT_ITEMS),
    })

    await screen.findByTestId('deploy-consent-recheck')
    const button = screen.getByTestId('workload-deploy-button')
    await waitFor(() => expect(button).toBeEnabled())
    await userEvent.click(button)
    expect(onDeploy).toHaveBeenCalledTimes(1)
  })

  it('shows the acknowledgement already ticked when the step-1 one was NOT invalidated', async () => {
    renderStep({ phase: 'idle', moduleInstanceId: null, errorMessage: null }, vi.fn(), {
      state: chosenState({ deploymentConsentAcknowledged: true }),
      consent: consentBody(CONSENT_ITEMS),
    })
    await screen.findByTestId('deploy-consent-recheck')
    const input = document.querySelector('[data-testid="deploy-consent-ack"] input') as HTMLInputElement
    expect(input.checked).toBe(true)
  })

  it('demands NO acknowledgement when the projection discloses nothing (a clean update is not dead-ended)', async () => {
    const onDeploy = vi.fn()
    renderStep({ phase: 'idle', moduleInstanceId: null, errorMessage: null }, onDeploy, {
      state: chosenState({ deploymentConsentAcknowledged: false }),
    })

    const button = await screen.findByTestId('workload-deploy-button')
    expect(screen.queryByTestId('deploy-consent-recheck')).not.toBeInTheDocument()
    await waitFor(() => expect(button).toBeEnabled())
    await userEvent.click(button)
    expect(onDeploy).toHaveBeenCalledTimes(1)
  })

  it('warns but does NOT strand the operator when the final projection cannot be loaded', async () => {
    const onDeploy = vi.fn()
    renderStep({ phase: 'idle', moduleInstanceId: null, errorMessage: null }, onDeploy, {
      state: chosenState(),
      consentFails: true,
    })

    await screen.findByTestId('deploy-consent-unavailable')
    const button = screen.getByTestId('workload-deploy-button')
    await waitFor(() => expect(button).toBeEnabled())
    await userEvent.click(button)
    expect(onDeploy).toHaveBeenCalledTimes(1)
  })

  it('does NOT re-POST the consent preview once the install has landed', async () => {
    const bodies: unknown[] = []
    server.use(
      http.get('/api/workloads', () =>
        HttpResponse.json<WorkloadInstanceListResponse>({ instances: [], pluginHealth: [] }),
      ),
    )
    renderStep({ phase: 'installed', moduleInstanceId: INSTANCE_ID, errorMessage: null }, vi.fn(), {
      state: chosenState(),
      consent: consentBody(CONSENT_ITEMS),
      consentBodies: bodies,
    })

    await screen.findByTestId('workload-deploy-status')
    expect(bodies).toHaveLength(0)
    expect(screen.queryByTestId('deploy-consent-recheck')).not.toBeInTheDocument()
  })
})

describe('WorkloadDeployStep — an inherited acknowledgement is not re-demanded', () => {
  it('neither re-lists the privileges nor re-asks, even though the projection discloses plenty', async () => {
    const onDeploy = vi.fn()
    renderStep({ phase: 'idle', moduleInstanceId: null, errorMessage: null }, onDeploy, {
      state: chosenState({ deploymentConsentAcknowledged: false }),
      consent: consentBody(CONSENT_ITEMS),
      consentInherited: true,
    })

    const button = await screen.findByTestId('workload-deploy-button')
    expect(screen.queryByTestId('deploy-consent-recheck')).not.toBeInTheDocument()
    expect(screen.queryByTestId('deploy-consent-ack')).not.toBeInTheDocument()
    expect(screen.queryByTestId('deploy-consent-blocking-reason')).not.toBeInTheDocument()
    await waitFor(() => expect(button).toBeEnabled())
    await userEvent.click(button)
    expect(onDeploy).toHaveBeenCalledTimes(1)
  })

  it('still lets the operator READ the list on demand — hidden by default, never gone', async () => {
    renderStep({ phase: 'idle', moduleInstanceId: null, errorMessage: null }, vi.fn(), {
      state: chosenState({ deploymentConsentAcknowledged: false }),
      consent: consentBody(CONSENT_ITEMS),
      consentInherited: true,
    })

    const toggle = await screen.findByTestId('deploy-consent-review-toggle')
    expect(screen.queryByTestId('privilege-networkMode.operatorNetwork')).not.toBeInTheDocument()

    await userEvent.click(toggle)

    expect(await screen.findByTestId('privilege-networkMode.operatorNetwork')).toHaveTextContent(
      'iot-macvlan',
    )
    expect(screen.queryByTestId('deploy-consent-ack')).not.toBeInTheDocument()
  })

  it('does NOT offer the review disclosure when there is nothing to review', async () => {
    renderStep({ phase: 'idle', moduleInstanceId: null, errorMessage: null }, vi.fn(), {
      state: chosenState({ deploymentConsentAcknowledged: false }),
      consentInherited: true,
    })

    await screen.findByTestId('workload-deploy-button')
    expect(screen.queryByTestId('deploy-consent-review-toggle')).not.toBeInTheDocument()
  })

  it('re-asks in full the moment the consent is NOT inherited (the gate is untouched)', async () => {
    const onDeploy = vi.fn()
    renderStep({ phase: 'idle', moduleInstanceId: null, errorMessage: null }, onDeploy, {
      state: chosenState({ deploymentConsentAcknowledged: false }),
      consent: consentBody(CONSENT_ITEMS),
      consentInherited: false,
    })

    await screen.findByTestId('deploy-consent-recheck')
    expect(screen.getByTestId('deploy-consent-ack')).toBeInTheDocument()
    const button = screen.getByTestId('workload-deploy-button')
    await waitFor(() => expect(button).toBeDisabled())
    fireEvent.click(button)
    expect(onDeploy).not.toHaveBeenCalled()
  })
})

describe('WorkloadDeployStep — the final projection is keyed on (provider, parameters)', () => {
  function DeployHost() {
    const [state, setState] = useState<WorkloadWizardState>(chosenState())
    return (
      <>
        <button
          data-testid="drive-provider-docker"
          onClick={() => setState((prev) => ({ ...prev, provider: 'docker' }))}
        />
        <button
          data-testid="drive-add-attachment"
          onClick={() =>
            setState((prev) => ({
              ...prev,
              parameters: { ...prev.parameters, 'network.attachments': 'iot-macvlan,cams' },
            }))
          }
        />
        <WorkloadDeployStep
          target={TARGET}
          state={state}
          patch={(partial) => setState((prev) => ({ ...prev, ...partial }))}
          onValidityChange={vi.fn()}
          userPermissions={['integrations.manage']}
          install={{ phase: 'idle', moduleInstanceId: null, errorMessage: null }}
          onDeploy={vi.fn()}
        />
      </>
    )
  }

  function renderHost(consentBodies: unknown[]) {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
    server.use(
      http.post('/api/workloads/install-preview/consent', async ({ request }) => {
        consentBodies.push(await request.json())
        return HttpResponse.json(consentBody(CONSENT_ITEMS))
      }),
    )
    return wrap(<DeployHost />)
  }

  it('refetches when the PROVIDER changes (the provider rides the key)', async () => {
    const bodies: unknown[] = []
    renderHost(bodies)
    await screen.findByTestId('deploy-consent-recheck')
    expect(bodies).toHaveLength(1)

    await userEvent.click(screen.getByTestId('drive-provider-docker'))
    await waitFor(() => expect(bodies).toHaveLength(2))
  })

  it('refetches when the ATTACHMENT SET changes (the parameters ride the key)', async () => {
    const bodies: unknown[] = []
    renderHost(bodies)
    await screen.findByTestId('deploy-consent-recheck')
    expect(bodies).toHaveLength(1)

    await userEvent.click(screen.getByTestId('drive-add-attachment'))
    await waitFor(() => expect(bodies).toHaveLength(2))
    expect(bodies[1]).toMatchObject({
      parameters: { 'network.attachments': 'iot-macvlan,cams' },
    })
  })
})
