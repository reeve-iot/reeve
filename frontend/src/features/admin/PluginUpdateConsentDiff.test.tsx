import { cleanup, render, screen, waitForElementToBeRemoved, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ThemeProvider } from '@mui/material/styles'
import { PluginUpdateConsentDiff, type PluginUpdateAsksDelta } from './PluginUpdateConsentDiff'
import { permissionLabel } from './pluginPermissionLabels'
import type { GrantSelection } from './pluginUpdateGrant'
import { theme } from '../../lib/theme'
import type { WorkloadUpdateDiffResponse, WorkloadUpdateWorkloadDiff } from '../../contracts/generated/workloads'

afterEach(() => cleanup())

function wrap(ui: React.ReactElement) {
  return render(<ThemeProvider theme={theme}>{ui}</ThemeProvider>)
}

function workloadDiff(overrides: Partial<WorkloadUpdateWorkloadDiff> = {}): WorkloadUpdateWorkloadDiff {
  return {
    workloadId: 'main',
    isAdded: false,
    fromDigest: 'sha256:aaa',
    toDigest: 'sha256:bbb',
    digestChanged: true,
    securityChange: 'Unchanged',
    escalations: [],
    narrowings: [],
    informationalChanges: [],
    fromProtocolVersion: '1.0',
    toProtocolVersion: '1.0',
    protocolFloorRaised: false,
    protocolUnparseable: false,
    newRequiredParameters: [],
    addedWorkloadRequiresApproval: false,
    ...overrides,
  }
}

function preview(overrides: Partial<WorkloadUpdateDiffResponse> = {}): WorkloadUpdateDiffResponse {
  return {
    ok: true,
    error: null,
    pluginInstanceId: '11111111-1111-1111-1111-111111111111',
    fromVersion: '1.0.0',
    toVersion: '1.1.0',
    workloads: [],
    addedWorkloadIds: [],
    removedWorkloadIds: [],
    anySecurityEscalation: false,
    anyProtocolFloorRaised: false,
    anyProtocolUnparseable: false,
    anyNewRequiredParameters: false,
    anyAddedWorkloadRequiresApproval: false,
    requiresApprove: false,
    informationalNotes: [],
    instances: [],
    ...overrides,
  }
}

const NO_ASKS: PluginUpdateAsksDelta = { permissions: [], deviceTypes: [], hosts: [] }
const NO_CHECKED: GrantSelection = {
  grantedCodes: [],
  grantedDeviceTypes: [],
  grantedHosts: [],
}

function renderDiff(props: Partial<Parameters<typeof PluginUpdateConsentDiff>[0]> = {}) {
  return wrap(
    <PluginUpdateConsentDiff
      preview={null}
      asks={NO_ASKS}
      checkedAsks={NO_CHECKED}
      onAsksChange={vi.fn()}
      {...props}
    />,
  )
}

describe('PluginUpdateConsentDiff — escalations', () => {
  it('surfaces escalation tokens per workload as error-severity chips', () => {
    renderDiff({
      preview: preview({
        workloads: [
          workloadDiff({
            workloadId: 'matter-bridge',
            securityChange: 'Escalation',
            escalations: ['hostNetwork', 'privileged'],
          }),
        ],
      }),
    })
    const block = screen.getByTestId('update-consent-escalations')
    expect(within(block).getByText('matter-bridge: hostNetwork')).toBeInTheDocument()
    expect(within(block).getByText('matter-bridge: privileged')).toBeInTheDocument()
  })

  it('lists an escalation that only a non-preferred instance of the type has, once', () => {
    const calm = workloadDiff({ workloadId: 'matter-bridge' })
    const escalating = workloadDiff({
      workloadId: 'matter-bridge',
      securityChange: 'Escalation',
      escalations: ['privileged'],
    })
    renderDiff({
      preview: preview({
        workloads: [calm],
        anySecurityEscalation: true,
        instances: [
          { moduleInstanceId: '11111111-1111-1111-1111-111111111111', ok: true, error: null, requiresApprove: false, workloads: [calm] },
          { moduleInstanceId: '22222222-2222-2222-2222-222222222222', ok: true, error: null, requiresApprove: true, workloads: [escalating] },
          { moduleInstanceId: '33333333-3333-3333-3333-333333333333', ok: true, error: null, requiresApprove: true, workloads: [escalating] },
        ],
      }),
    })
    const block = screen.getByTestId('update-consent-escalations')
    expect(within(block).getAllByText('matter-bridge: privileged')).toHaveLength(1)
  })

  it('renders nothing for a clean workload with no escalations', () => {
    renderDiff({ preview: preview({ workloads: [workloadDiff()] }) })
    expect(screen.queryByTestId('update-consent-escalations')).not.toBeInTheDocument()
  })
})

describe('PluginUpdateConsentDiff — full privilege list disclosure', () => {
  it('does not dump the full list by default, but offers a disclosure toggle', () => {
    renderDiff({ fullPrivileges: ['devices.control', 'cache'] })
    expect(screen.queryByTestId('update-consent-full-list-content')).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Show all permissions' })).toBeInTheDocument()
  })

  it('reveals the full list on demand and flips the toggle label', async () => {
    const user = setupUser()
    renderDiff({ fullPrivileges: ['devices.control', 'cache'] })

    await user.click(screen.getByRole('button', { name: 'Show all permissions' }))

    const content = screen.getByTestId('update-consent-full-list-content')
    for (const code of ['devices.control', 'cache']) {
      expect(permissionLabel(code)).not.toBe(code)
      expect(within(content).getByText(permissionLabel(code))).toBeInTheDocument()
      expect(within(content).queryByText(code)).not.toBeInTheDocument()
    }
    expect(screen.getByRole('button', { name: 'Hide all permissions' })).toBeInTheDocument()
  })

  it('collapses the full list again when toggled a second time', async () => {
    const user = setupUser()
    renderDiff({ fullPrivileges: ['cache'] })

    await user.click(screen.getByRole('button', { name: 'Show all permissions' }))
    expect(screen.getByTestId('update-consent-full-list-content')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Hide all permissions' }))
    await waitForElementToBeRemoved(() => screen.queryByTestId('update-consent-full-list-content'))
  })

  it('offers no disclosure at all when fullPrivileges is empty/absent', () => {
    renderDiff()
    expect(screen.queryByRole('button', { name: 'Show all permissions' })).not.toBeInTheDocument()
  })
})

describe('PluginUpdateConsentDiff — fail-closed diff-unavailable warning', () => {
  it('renders the unavailable warning when the backend could not build the diff', () => {
    renderDiff({ preview: preview({ ok: false, error: 'diff computation failed', workloads: [] }) })
    const block = screen.getByTestId('update-consent-diff-unavailable')
    expect(within(block).getByText("Couldn't determine what changed between versions")).toBeInTheDocument()
  })

  it('does not render the unavailable warning for a resolved (ok) preview', () => {
    renderDiff({ preview: preview({ ok: true }) })
    expect(screen.queryByTestId('update-consent-diff-unavailable')).not.toBeInTheDocument()
  })

  it('does not render the unavailable warning while the preview has not resolved yet (null)', () => {
    renderDiff({ preview: null })
    expect(screen.queryByTestId('update-consent-diff-unavailable')).not.toBeInTheDocument()
  })
})

describe('PluginUpdateConsentDiff — additions', () => {
  it('lists added workloads and new required parameters inside the additions block', () => {
    renderDiff({
      preview: preview({
        addedWorkloadIds: ['gateway'],
        workloads: [workloadDiff({ workloadId: 'main', newRequiredParameters: ['radioEndpoint'] })],
      }),
    })
    const block = screen.getByTestId('update-consent-additions')
    expect(within(block).getByText('New workloads: gateway')).toBeInTheDocument()
    expect(within(block).getByText('New required parameters: radioEndpoint')).toBeInTheDocument()
  })

  it('flags a raised protocol floor inside the additions block', () => {
    renderDiff({
      preview: preview({
        anyProtocolFloorRaised: true,
        workloads: [workloadDiff({ protocolFloorRaised: true, fromProtocolVersion: '1.0', toProtocolVersion: '2.0' })],
      }),
    })
    const block = screen.getByTestId('update-consent-additions')
    expect(within(block).getByText('The minimum protocol version was raised.')).toBeInTheDocument()
  })

  it('renders nothing when there are no additions', () => {
    renderDiff({ preview: preview({ workloads: [workloadDiff()] }) })
    expect(screen.queryByTestId('update-consent-additions')).not.toBeInTheDocument()
  })
})

describe('PluginUpdateConsentDiff — narrowings and informational changes are MUTED, never warnings', () => {
  it('renders narrowings and informational notes inside the minor block, not as an Alert', () => {
    renderDiff({
      preview: preview({
        informationalNotes: ['A cache volume was resized.'],
        workloads: [
          workloadDiff({
            securityChange: 'Narrowing',
            narrowings: ['http.outbound'],
            informationalChanges: ['Volume mount path changed'],
          }),
        ],
      }),
    })
    const block = screen.getByTestId('update-consent-minor')
    expect(within(block).getByText('Narrowed privileges: main: http.outbound')).toBeInTheDocument()
    expect(within(block).getByText('Volume mount path changed')).toBeInTheDocument()
    expect(within(block).getByText('A cache volume was resized.')).toBeInTheDocument()
    expect(within(block).queryByRole('alert')).not.toBeInTheDocument()
  })

  it('renders nothing in the minor block when there are no narrowings or informational changes', () => {
    renderDiff({ preview: preview({ workloads: [workloadDiff()] }) })
    expect(screen.queryByTestId('update-consent-minor')).not.toBeInTheDocument()
  })
})

describe('PluginUpdateConsentDiff — new asks', () => {
  it('does not render the asks block when the delta is empty', () => {
    renderDiff({ preview: preview({ workloads: [workloadDiff()] }) })
    expect(screen.queryByTestId('update-consent-asks')).not.toBeInTheDocument()
  })

  it('delegates checkboxes to PluginPermissionConsent and shows optional descriptions', () => {
    renderDiff({
      asks: {
        permissions: [{ code: 'cache', required: false, description: 'Needed to subscribe to the gateway topic.' }],
        deviceTypes: ['thermostat'],
        hosts: ['api.example.com'],
      },
    })
    const block = screen.getByTestId('update-consent-asks')
    expect(within(block).getByText('New permissions and access')).toBeInTheDocument()
    expect(within(block).getByText(/Needed to subscribe to the gateway topic\./)).toBeInTheDocument()
    expect(within(block).getByTestId('perm-row-cache')).toBeInTheDocument()
    expect(within(block).getByTestId('devtype-row-thermostat')).toBeInTheDocument()
    expect(within(block).getByTestId('host-row-api.example.com')).toBeInTheDocument()
  })

  it('names an optional permission declined earlier as not granted, without offering a checkbox for it', () => {
    renderDiff({
      asks: { permissions: [{ code: 'cache', required: false }], deviceTypes: [], hosts: [] },
      declinedOptional: ['http.outbound'],
    })
    const declined = screen.getByTestId('update-consent-declined')
    expect(declined).toHaveTextContent(permissionLabel('http.outbound'))
    expect(screen.queryByRole('checkbox', { name: 'permission http.outbound' })).not.toBeInTheDocument()
  })

  it('shows no declined note when nothing was declined', () => {
    renderDiff({ asks: { permissions: [{ code: 'cache', required: false }], deviceTypes: [], hosts: [] } })
    expect(screen.queryByTestId('update-consent-declined')).not.toBeInTheDocument()
  })

  it('reports the operator checking a new permission back through onAsksChange', async () => {
    const user = setupUser()
    const onAsksChange = vi.fn()
    renderDiff({
      asks: { permissions: [{ code: 'cache', required: false }], deviceTypes: [], hosts: [] },
      onAsksChange,
    })
    await user.click(screen.getByRole('checkbox', { name: 'permission cache' }))
    expect(onAsksChange).toHaveBeenCalledWith({ ...NO_CHECKED, grantedCodes: ['cache'] })
  })
})
