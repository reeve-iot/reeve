import { screen, waitFor, within } from '@testing-library/react'
import { PointerEventsCheckLevel } from '@testing-library/user-event'
import { setupUser } from '../../../test/userEvent'
import { beforeEach, describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { buildUser } from '../../../test/fixtures'
import {
  orchestratorConfigWire,
  orchestratorResponseWire,
  orchestratorSettingsWire,
  providerInfoWire,
} from '../../../test/workloadWire'
import { useAuthStore } from '../../auth/authStore'
import { featureKeys } from '../../../contracts/featureKeys'
import WorkloadOrchestratorSettingsPage from './WorkloadOrchestratorSettingsPage'
import type { WorkloadManagedState, WorkloadSettingsResponse } from '../../../contracts/generated/workloads'

const ROUTE = '/api/integrations/workload-orchestrator'
const MASK = '••••••••'
const SHA_A = 'aaaaaaaa11112222333344445555666677778888'
const SHA_B = 'bbbbbbbb11112222333344445555666677778888'

function settingsResponse(managed?: WorkloadManagedState): WorkloadSettingsResponse {
  const providers = {
    kubernetes: {
      namespace: 'reeve-workloads',
      connectionMode: 'remoteKubeconfig' as const,
      kubeconfig: MASK,
      gatewayUrl: 'ws://k8s.example:80',
    },
    docker: {
      socketUri: 'unix:///var/run/docker.sock',
      gatewayUrl: 'ws://127.0.0.1:8080',
      registryCredentials: [{ hostPattern: 'ghcr.io', username: 'bot', token: MASK }],
    },
    manual: { externalGatewayUrl: 'wss://reeve.example/ws' },
  }
  const orchestrator = orchestratorConfigWire({ provider: 'kubernetes' })
  return orchestratorResponseWire({
    settings: orchestratorSettingsWire({ ...orchestrator, providers }),
    effectiveProvider: 'kubernetes',
    autoDetected: false,
    providers: [
      providerInfoWire({ provider: 'kubernetes' }),
      providerInfoWire({ provider: 'docker' }),
      providerInfoWire({ provider: 'manual' }),
    ],
    workloadProviders: { providers },
    workloadOrchestrator: orchestrator,
    ...(managed ? { managed } : {}),
  }) as unknown as WorkloadSettingsResponse
}

const providersState = {
  feature: 'workload-providers',
  declaredSha: SHA_A,
  declarationError: null,
  active: { version: 3, sha: SHA_A, activatedAtUtc: '2026-11-10T08:00:00Z' },
  pending: null,
  notServedReason: null,
}

const orchestratorState = {
  feature: 'workload-orchestrator',
  declaredSha: SHA_B,
  declarationError: null,
  active: null,
  pending: { code: 'provider_switch_blocked', reason: 'Instance cam-1 still runs on kubernetes.', sinceUtc: '2026-11-11T09:30:00Z' },
  notServedReason: null,
}

const listOnly: WorkloadManagedState = {
  providers: providersState,
  orchestrator: null,
  configuredProviders: ['docker', 'kubernetes'],
  switchPending: null,
  secrets: [
    { feature: 'workload-providers', field: 'Docker:RegistryCredentials:0:Token', form: 'reference', reference: 'vault://registry' },
    { feature: 'workload-providers', field: 'Kubernetes:Kubeconfig', form: 'file', reference: '/run/secrets/kubeconfig' },
  ],
}

const selectionOnly: WorkloadManagedState = {
  providers: null,
  orchestrator: orchestratorState,
  configuredProviders: null,
  switchPending: null,
  secrets: [],
}

const both: WorkloadManagedState = {
  providers: providersState,
  orchestrator: orchestratorState,
  configuredProviders: ['docker', 'kubernetes'],
  switchPending: {
    declaredTarget: 'docker',
    activeProvider: 'kubernetes',
    code: 'provider_switch_blocked',
    reason: 'Instance cam-1 still runs on kubernetes.',
    sinceUtc: '2026-11-11T09:30:00Z',
  },
  secrets: [{ feature: 'workload-providers', field: 'Kubernetes:Kubeconfig', form: 'inline', reference: null }],
}

function recordWrites(): string[] {
  const writes: string[] = []
  server.use(
    http.put(`${ROUTE}/providers/:provider`, ({ params }) => {
      writes.push(`providers/${String(params.provider)}`)
      return HttpResponse.json(settingsResponse())
    }),
    http.put(`${ROUTE}/selection`, () => {
      writes.push('selection')
      return HttpResponse.json(settingsResponse(listOnly))
    }),
  )
  return writes
}

async function expandListSections(user: ReturnType<typeof setupUser>) {
  await user.click(await screen.findByText('Docker settings'))
  await user.click(screen.getByText('Registry mirrors'))
}

function respond(managed?: WorkloadManagedState) {
  server.use(http.get(ROUTE, () => HttpResponse.json(settingsResponse(managed))))
}

beforeEach(() => {
  useAuthStore.setState({
    user: buildUser(['integrations.manage', 'workloads.approve']),
    status: 'authenticated',
  })
  server.use(
    http.get('/api/workloads/retained-volumes', () => HttpResponse.json({ items: [] })),
    http.get(`${ROUTE}/gateway-status`, () =>
      HttpResponse.json({
        liveSessions: [],
        liveSessionCount: 0,
        recentHandshakeFailures: [],
        lastSeenConnectedFromDiagnostics: 0,
        totalInstancesWithDiagnostics: 0,
      }),
    ),
  )
})

describe('WorkloadOrchestratorSettingsPage — managed workload settings', () => {
  it('stays fully editable and shows no managed furniture when nothing is managed', async () => {
    respond()
    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByLabelText('Namespace')).toBeEnabled()
    expect(screen.getByRole('combobox', { name: 'Provider' })).not.toHaveAttribute('aria-disabled', 'true')
    expect(screen.getByRole('checkbox', { name: /allow unpinned/i })).toBeEnabled()
    expect(screen.getByTestId('save-selection')).toBeEnabled()
    expect(screen.getByTestId('save-kubernetes')).toBeEnabled()
    expect(screen.queryByText(/managed by the deployment configuration/i)).not.toBeInTheDocument()
    expect(screen.queryByTestId('provider-switch-pending-banner')).not.toBeInTheDocument()
  })

  it('offers Add and Remove in both sections when nothing is managed', async () => {
    const user = setupUser()
    respond()
    render(<WorkloadOrchestratorSettingsPage />)
    await expandListSections(user)

    expect(screen.getByRole('button', { name: 'Add credential' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Remove registry credential' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Add mirror' })).toBeInTheDocument()
    expect(screen.queryByText('None declared.')).not.toBeInTheDocument()
  })

  it('keeps Add mirror when only the provider entries are managed', async () => {
    const user = setupUser()
    respond(listOnly)
    render(<WorkloadOrchestratorSettingsPage />)
    await expandListSections(user)

    expect(screen.queryByRole('button', { name: 'Add credential' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Remove registry credential' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Add mirror' })).toBeInTheDocument()
  })

  it('keeps Add and Remove credential when only the selection is managed', async () => {
    const user = setupUser()
    respond(selectionOnly)
    render(<WorkloadOrchestratorSettingsPage />)
    await expandListSections(user)

    expect(screen.queryByRole('button', { name: 'Add mirror' })).not.toBeInTheDocument()
    expect(screen.getByText('None declared.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Add credential' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Remove registry credential' })).toBeInTheDocument()
  })

  it('sends nothing when Enter is pressed in a managed field', async () => {
    const user = setupUser()
    const writes = recordWrites()
    respond(listOnly)
    render(<WorkloadOrchestratorSettingsPage />)
    await user.click(await screen.findByText('Manual (external gateway) settings'))
    await user.type(screen.getByLabelText('External gateway URL'), '{Enter}')
    await user.click(screen.getByTestId('save-selection'))

    await waitFor(() => expect(writes).toContain('selection'))
    expect(writes).toEqual(['selection'])
  })

  it('saves the Manual entry on Enter when it is not managed', async () => {
    const user = setupUser()
    const writes = recordWrites()
    respond()
    render(<WorkloadOrchestratorSettingsPage />)
    await user.click(await screen.findByText('Manual (external gateway) settings'))
    await user.type(screen.getByLabelText('External gateway URL'), '{Enter}')

    await waitFor(() => expect(writes).toEqual(['providers/manual']))
  })

  it('makes only the provider entries read-only when only the list is managed', async () => {
    respond(listOnly)
    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByLabelText('Namespace')).toHaveAttribute('readonly')
    expect(screen.getByLabelText('Gateway URL', { selector: 'input[placeholder^="auto-derived"]' })).toHaveAttribute('readonly')
    expect(screen.getByRole('combobox', { name: /connection/i })).toHaveAttribute('aria-disabled', 'true')
    expect(screen.queryByTestId('save-kubernetes')).not.toBeInTheDocument()
    expect(screen.getAllByText(/managed by the deployment configuration/i)).toHaveLength(1)

    expect(screen.getByTestId('save-selection')).toBeEnabled()
    expect(screen.getByRole('checkbox', { name: /allow unpinned/i })).toBeEnabled()
    expect(screen.getByRole('checkbox', { name: /pause reconciliation/i })).toBeEnabled()

    const status = screen.getByTestId('managed-status-workload-providers')
    expect(status).toHaveTextContent('Declared: aaaaaaaa')
    expect(status).toHaveTextContent(/Active: version 3 \(aaaaaaaa\), activated/)
    expect(status).not.toHaveTextContent(SHA_A)
    expect(screen.queryByTestId('managed-status-workload-orchestrator')).not.toBeInTheDocument()
  })

  it('offers only the declared providers plus Automatic when the list is managed', async () => {
    const user = setupUser()
    respond(listOnly)
    render(<WorkloadOrchestratorSettingsPage />)

    await user.click(await screen.findByRole('combobox', { name: 'Provider' }))

    const names = screen.getAllByRole('option').map((option) => option.textContent)
    expect(names).toEqual(['Auto-detect', 'Kubernetes', 'Docker'])
  })

  it('shows the server message when a save is refused with provider_not_declared', async () => {
    const user = setupUser()
    respond(listOnly)
    server.use(
      http.put(`${ROUTE}/selection`, () =>
        HttpResponse.json(
          { title: 'Bad Request', status: 400, detail: 'Provider manual is not declared by the deployment.', errorCode: 'provider_not_declared' },
          { status: 400 },
        ),
      ),
    )
    render(<WorkloadOrchestratorSettingsPage />)

    await user.click(await screen.findByTestId('save-selection'))

    expect(await screen.findByText('Provider manual is not declared by the deployment.')).toBeInTheDocument()
  })

  it('shows where each managed secret comes from instead of a value', async () => {
    const user = setupUser()
    respond(listOnly)
    render(<WorkloadOrchestratorSettingsPage />)

    const kubeconfig = await screen.findByTestId('managed-secret-kubeconfig')
    expect(kubeconfig).toHaveTextContent('Declared: from file /run/secrets/kubeconfig')
    expect(screen.queryByTestId('k8s-kubeconfig')).not.toBeInTheDocument()

    await user.click(screen.getByText('Docker settings'))
    expect(screen.getByTestId('managed-secret-registry-token-0')).toHaveTextContent('Declared: from reference vault://registry')
    expect(screen.queryByTestId('registry-token-0')).not.toBeInTheDocument()
    expect(screen.queryByText(MASK)).not.toBeInTheDocument()
  })

  it('offers every provider when the list is managed but not served on this replica', async () => {
    const user = setupUser()
    respond({ ...listOnly, configuredProviders: null })
    render(<WorkloadOrchestratorSettingsPage />)

    await user.click(await screen.findByRole('combobox', { name: 'Provider' }))

    expect(screen.getAllByRole('option').map((option) => option.textContent)).toEqual(['Auto-detect', 'Kubernetes', 'Docker', 'Manual (external gateway)'])
  })

  it('leaves no control of a managed section changeable', async () => {
    const user = setupUser()
    respond(both)
    const { container } = render(<WorkloadOrchestratorSettingsPage />)
    await screen.findByTestId('provider-switch-pending-banner')
    await expandListSections(user)
    await user.click(screen.getByText('Manual (external gateway) settings'))

    const sections = Array.from(container.querySelectorAll<HTMLElement>('[data-managed-readonly="true"]'))
    expect(sections.length).toBeGreaterThan(1)
    const inSections = (selector: string) =>
      sections.flatMap((section) => Array.from(section.querySelectorAll<HTMLElement>(selector)))
    const textInputs = inSections('input:not([type="checkbox"]):not(.MuiSelect-nativeInput), textarea')
    const checkboxes = inSections('input[type="checkbox"]')
    const selects = inSections('[role="combobox"]')

    expect(textInputs.length).toBeGreaterThan(10)
    for (const input of textInputs) {
      expect(input).toHaveAttribute('readonly')
      expect(input).toBeEnabled()
    }
    expect(checkboxes.length).toBeGreaterThan(1)
    for (const checkbox of checkboxes) {
      expect(checkbox).toBeDisabled()
    }
    expect(selects.length).toBeGreaterThan(1)
    for (const select of selects) {
      expect(select).toHaveAttribute('aria-disabled', 'true')
    }
    for (const section of sections) {
      expect(within(section).queryAllByRole('button', { name: /^(add|remove)/i, hidden: true })).toEqual([])
    }
    expect(screen.getByText('None declared.')).toBeVisible()
    expect(screen.queryByText(/retype to replace|leave a masked token/i)).not.toBeInTheDocument()
  })

  it('accepts no typing into a managed field', async () => {
    const user = setupUser({ pointerEventsCheck: PointerEventsCheckLevel.Never })
    respond(both)
    render(<WorkloadOrchestratorSettingsPage />)

    const namespace = await screen.findByLabelText<HTMLInputElement>('Namespace')
    const allowUnpinned = screen.getByRole<HTMLInputElement>('checkbox', { name: /allow unpinned/i })
    const before = { namespace: namespace.value, allowUnpinned: allowUnpinned.checked }

    await user.type(namespace, '-edited')
    await user.click(allowUnpinned)

    expect({ namespace: namespace.value, allowUnpinned: allowUnpinned.checked }).toEqual(before)
    expect(before.namespace).toBe('reeve-workloads')
  })

  it('shows an inline secret as set inline', async () => {
    respond(both)
    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByTestId('managed-secret-kubeconfig')).toHaveTextContent('Declared: set inline')
  })

  it('makes only the selection read-only when only the selection is managed', async () => {
    respond(selectionOnly)
    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByRole('combobox', { name: 'Provider' })).toHaveAttribute('aria-disabled', 'true')
    expect(screen.getByRole('checkbox', { name: /allow unpinned/i })).toBeDisabled()
    expect(screen.queryByTestId('save-selection')).not.toBeInTheDocument()
    expect(screen.getAllByText(/managed by the deployment configuration/i)).toHaveLength(1)

    expect(screen.getByLabelText('Namespace')).not.toHaveAttribute('readonly')
    expect(screen.getByRole('checkbox', { name: /allow unsupported pod-spec overrides/i })).toBeEnabled()
    expect(screen.getByTestId('save-kubernetes')).toBeEnabled()
    expect(screen.getByRole('checkbox', { name: /pause reconciliation/i })).toBeEnabled()

    const status = screen.getByTestId('managed-status-workload-orchestrator')
    expect(status).toHaveTextContent('Declared: bbbbbbbb')
    expect(within(status).getByText(/running on the database settings \(version 0\)/)).toBeInTheDocument()
    expect(within(status).getByTestId('managed-pending-workload-orchestrator')).toHaveTextContent(
      'Instance cam-1 still runs on kubernetes.',
    )
  })

  it('makes both forms read-only and explains the pending switch when both are managed', async () => {
    respond(both)
    render(<WorkloadOrchestratorSettingsPage />)

    const banner = await screen.findByTestId('provider-switch-pending-banner')
    expect(banner).toHaveTextContent('declares Docker')
    expect(banner).toHaveTextContent('Kubernetes is the active provider')
    expect(banner).toHaveTextContent('Instance cam-1 still runs on kubernetes.')
    expect(banner).toHaveTextContent(/installs.*restores.*adoption.*refused/i)

    expect(screen.getByLabelText('Namespace')).toHaveAttribute('readonly')
    expect(screen.getByRole('combobox', { name: 'Provider' })).toHaveAttribute('aria-disabled', 'true')
    expect(screen.queryByTestId('save-selection')).not.toBeInTheDocument()
    expect(screen.queryByTestId('save-kubernetes')).not.toBeInTheDocument()
    expect(screen.getAllByText(/managed by the deployment configuration/i)).toHaveLength(2)
    expect(screen.getByRole('checkbox', { name: /pause reconciliation/i })).toBeEnabled()
  })

  it('names no active provider in the banner before the first one is chosen', async () => {
    respond({ ...both, switchPending: { declaredTarget: 'docker', activeProvider: null, code: null, reason: null, sinceUtc: null } })
    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByTestId('provider-switch-pending-banner')).toHaveTextContent('no provider is active yet')
  })

  it('shows a declaration error of a managed feature', async () => {
    respond({ ...selectionOnly, orchestrator: { ...orchestratorState, pending: null, declarationError: 'Provider is required.' } })
    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByTestId('managed-declaration-error-workload-orchestrator')).toHaveTextContent('Provider is required.')
  })

  it('shows why a managed feature is not served on this replica', async () => {
    const reason = 'The active snapshot is not served: cannot resolve Kubernetes:Kubeconfig (ref:vault/kube).'
    respond({ ...selectionOnly, orchestrator: { ...orchestratorState, pending: null, notServedReason: reason } })
    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByTestId('managed-not-served-workload-orchestrator')).toHaveTextContent(reason)
  })

  it('treats a feature flagged as managed on the signed-in user as read-only before the settings say so', async () => {
    useAuthStore.setState({
      user: buildUser(['integrations.manage', 'workloads.approve'], ['Administrator'], {
        matterBridge: true,
        managedFeatures: [featureKeys.workloadOrchestrator],
      }),
      status: 'authenticated',
    })
    respond()
    render(<WorkloadOrchestratorSettingsPage />)

    await waitFor(() => expect(screen.getByRole('checkbox', { name: /allow unpinned/i })).toBeDisabled())
    expect(screen.queryByTestId('save-selection')).not.toBeInTheDocument()
  })
})
