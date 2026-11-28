import { cleanup, render, screen, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import { WorkloadPrivilegeDiffPanel } from './WorkloadPrivilegeDiffPanel'
import type {
  WorkloadUpdateDiffResponse,
  WorkloadUpdateWorkloadDiff,
} from '../../../contracts/generated/workloads'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  useAuthStore.setState({ user: null, status: 'unknown' })
})

function wl(overrides: Partial<WorkloadUpdateWorkloadDiff> = {}): WorkloadUpdateWorkloadDiff {
  return {
    workloadId: 'coordinator',
    isAdded: false,
    fromDigest: 'sha256:a',
    toDigest: 'sha256:b',
    digestChanged: true,
    securityChange: 'Unchanged',
    escalations: [],
    narrowings: [],
    informationalChanges: [],
    fromProtocolVersion: null,
    toProtocolVersion: null,
    protocolFloorRaised: false,
    protocolUnparseable: false,
    newRequiredParameters: [],
    addedWorkloadRequiresApproval: false,
    addedPrivileges: [],
    apiSchemaChanged: false,
    apiSchemaUnparseable: false,
    fromApiSchema: null,
    toApiSchema: null,
    fromResources: null,
    toResources: null,
    resourcesChanged: false,
    operatorResourceOverrides: null,
    ...overrides,
  }
}

function diff(workloads: WorkloadUpdateWorkloadDiff[], notes: string[] = []): WorkloadUpdateDiffResponse {
  return {
    ok: true,
    error: null,
    pluginInstanceId: '22222222-2222-2222-2222-222222222222',
    fromVersion: '1.0.0',
    toVersion: '2.0.0',
    workloads,
    addedWorkloadIds: [],
    removedWorkloadIds: [],
    anySecurityEscalation: workloads.some((w) => w.escalations.length > 0),
    anyProtocolFloorRaised: false,
    anyProtocolUnparseable: false,
    anyApiSchemaChanged: false,
    anyApiSchemaUnparseable: false,
    anyNewRequiredParameters: false,
    anyAddedWorkloadRequiresApproval: false,
    requiresApprove: false,
    informationalNotes: notes,
    instances: [],
  }
}

function renderPanel(d: WorkloadUpdateDiffResponse) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>
        <WorkloadPrivilegeDiffPanel diff={d} />
      </QueryClientProvider>
    </AppThemeProvider>,
  )
}

describe('WorkloadPrivilegeDiffPanel — escalation danger marking', () => {
  it('marks every escalation danger and nothing else danger', () => {
    renderPanel(
      diff(
        [
          wl({
            securityChange: 'Escalation',
            escalations: ['hostNetwork', 'privileged', 'CAP_SYS_ADMIN'],
            narrowings: ['drops CAP_NET_RAW'],
            informationalChanges: ['volume grew'],
          }),
        ],
        ['author note: totally safe'],
      ),
    )

    const danger = document.querySelectorAll('[data-severity="danger"]')
    expect(danger).toHaveLength(3)

    expect(screen.getByTestId('narrowing-line')).not.toHaveAttribute('data-severity', 'danger')
    expect(screen.getByTestId('informational-line')).not.toHaveAttribute('data-severity', 'danger')

    const notes = screen.getByTestId('update-informational-notes')
    expect(notes).toHaveTextContent('author note: totally safe')
    expect(notes).not.toHaveAttribute('data-severity', 'danger')
  })

  it('a hostile informationalNote string is never promoted to a red escalation line', () => {
    const hostile = 'Now runs as privileged container'
    renderPanel(diff([wl()], [hostile]))

    expect(screen.queryByTestId('escalation-line')).toBeNull()
    const notes = screen.getByTestId('update-informational-notes')
    expect(notes).toHaveTextContent(hostile)
    expect(document.querySelectorAll('[data-severity="danger"]')).toHaveLength(0)
  })
})

describe('WorkloadPrivilegeDiffPanel — added privileged workload', () => {
  it('renders a RED danger block for an ADDED workload that requires approval', () => {
    renderPanel(
      diff([
        wl({
          workloadId: 'sidecar',
          isAdded: true,
          fromDigest: null,
          digestChanged: false,
          securityChange: 'Unchanged',
          escalations: [],
          addedWorkloadRequiresApproval: true,
        }),
      ]),
    )

    const danger = document.querySelectorAll('[data-severity="danger"]')
    expect(danger.length).toBeGreaterThanOrEqual(1)
    const warning = screen.getByTestId('added-privileged-warning')
    expect(warning).toHaveAttribute('data-severity', 'danger')
  })

  it('itemizes each added-workload privilege the backend now emits as a red escalation line', () => {
    renderPanel(
      diff([
        wl({
          workloadId: 'sidecar',
          isAdded: true,
          fromDigest: null,
          digestChanged: false,
          securityChange: 'Unchanged',
          escalations: [
            'Runs as a fully privileged container (root on the node)',
            'Grants the Linux capability SYS_ADMIN',
          ],
          addedWorkloadRequiresApproval: true,
        }),
      ]),
    )

    expect(screen.getByTestId('added-privileged-warning')).toHaveAttribute('data-severity', 'danger')
    const lines = document.querySelectorAll('[data-testid="escalation-line"]')
    expect(lines).toHaveLength(2)
    lines.forEach((line) => expect(line).toHaveAttribute('data-severity', 'danger'))
  })

  it('renders the SPECIFIC privileges (privileged / SYS_ADMIN / device path) as red line-items, not a generic sentence', () => {
    const privilegedLine = 'Runs as a fully privileged container (root on the node)'
    const sysAdminLine = 'Grants the Linux capability SYS_ADMIN'
    const deviceLine = 'Accesses the host device /dev/ttyUSB0'
    renderPanel(
      diff([
        wl({
          workloadId: 'zwave-controller',
          isAdded: true,
          fromDigest: null,
          digestChanged: false,
          securityChange: 'Unchanged',
          escalations: [privilegedLine, sysAdminLine, deviceLine],
          addedWorkloadRequiresApproval: true,
        }),
      ]),
    )

    expect(screen.getByTestId('added-privileged-warning')).toHaveAttribute('data-severity', 'danger')

    const lines = Array.from(document.querySelectorAll('[data-testid="escalation-line"]'))
    expect(lines).toHaveLength(3)
    const texts = lines.map((l) => l.textContent)
    expect(texts).toContain(privilegedLine)
    expect(texts).toContain(sysAdminLine)
    expect(texts).toContain(deviceLine)
    lines.forEach((line) => expect(line).toHaveAttribute('data-severity', 'danger'))

    expect(screen.getByTestId('update-diff-zwave-controller')).toHaveTextContent('/dev/ttyUSB0')

    expect(screen.queryByText('This update escalates privileges')).toBeNull()
  })

  it('does NOT render the danger block for an added NON-privileged workload', () => {
    renderPanel(
      diff([
        wl({
          workloadId: 'sidecar',
          isAdded: true,
          fromDigest: null,
          digestChanged: false,
          securityChange: 'Unchanged',
          escalations: [],
          addedWorkloadRequiresApproval: false,
        }),
      ]),
    )

    expect(screen.queryByTestId('added-privileged-warning')).toBeNull()
    expect(document.querySelectorAll('[data-severity="danger"]')).toHaveLength(0)
  })
})

const CODED_PRIVILEGES = [
  {
    code: 'networkMode.operatorNetwork',
    label:
      'Runs on the operator-supplied network(s): iot-macvlan. The workload is reachable on, and can reach, that network segment directly.',
    severity: 'danger' as const,
  },
  {
    code: 'network.unfiltered',
    label: 'NetworkPolicy and kube-proxy do not see this traffic.',
    severity: 'danger' as const,
  },
  { code: 'mdns', label: 'Advertises itself over mDNS.', severity: 'info' as const },
  { code: 'ipv6Required', label: 'Requires IPv6 on the attachment.', severity: 'info' as const },
]

const MODE_ESCALATION = "NetworkMode: 'hostNetwork' → 'operatorNetwork'"

describe('WorkloadPrivilegeDiffPanel — the coded added-privileges list', () => {
  it('renders a NON-EMPTY coded list from addedPrivileges', () => {
    renderPanel(
      diff([wl({ securityChange: 'Escalation', escalations: [MODE_ESCALATION], addedPrivileges: CODED_PRIVILEGES })]),
    )

    expect(screen.getByTestId('added-privileges-coordinator')).toBeInTheDocument()
    for (const item of CODED_PRIVILEGES) {
      expect(screen.getByTestId(`privilege-${item.code}`)).toBeInTheDocument()
    }
  })

  it('renders NO coded block when the DTO carries an empty addedPrivileges list', () => {
    renderPanel(diff([wl({ securityChange: 'Escalation', escalations: [MODE_ESCALATION] })]))
    expect(screen.queryByTestId('added-privileges-coordinator')).toBeNull()
    expect(screen.queryByTestId('update-advisory-coordinator')).toBeNull()
  })

  it('does NOT render mdns / ipv6Required red, and keeps them out of escalations', () => {
    renderPanel(
      diff([wl({ securityChange: 'Escalation', escalations: [MODE_ESCALATION], addedPrivileges: CODED_PRIVILEGES })]),
    )

    const advisory = screen.getByTestId('update-advisory-coordinator')
    for (const code of ['mdns', 'ipv6Required']) {
      const line = screen.getByTestId(`privilege-${code}`)
      expect(line).toHaveAttribute('data-severity', 'info')
      expect(advisory).toContainElement(line)
    }
    expect(advisory).not.toContainElement(screen.getByTestId('privilege-networkMode.operatorNetwork'))
    expect(advisory).not.toContainElement(screen.getByTestId('privilege-network.unfiltered'))

    const escalationTexts = Array.from(document.querySelectorAll('[data-testid="escalation-line"]')).map(
      (l) => l.textContent ?? '',
    )
    expect(escalationTexts).toEqual([MODE_ESCALATION])
    for (const code of ['mDNS', 'IPv6']) {
      expect(escalationTexts.join(' ')).not.toContain(code)
    }
  })

  it('paints the two Danger codes red and nothing else', () => {
    renderPanel(
      diff([wl({ securityChange: 'Escalation', escalations: [MODE_ESCALATION], addedPrivileges: CODED_PRIVILEGES })]),
    )
    expect(screen.getByTestId('privilege-networkMode.operatorNetwork')).toHaveAttribute(
      'data-severity',
      'danger',
    )
    expect(screen.getByTestId('privilege-network.unfiltered')).toHaveAttribute('data-severity', 'danger')
  })

  it('does NOT print an ADDED workload’s danger prose twice, but still renders its Info half', () => {
    renderPanel(
      diff([
        wl({
          isAdded: true,
          fromDigest: null,
          addedWorkloadRequiresApproval: true,
          escalations: CODED_PRIVILEGES.filter((i) => i.severity === 'danger').map((i) => i.label),
          addedPrivileges: CODED_PRIVILEGES,
        }),
      ]),
    )

    expect(document.querySelectorAll('[data-testid="escalation-line"]')).toHaveLength(2)
    expect(screen.queryByTestId('privilege-networkMode.operatorNetwork')).toBeNull()
    expect(screen.queryByTestId('privilege-network.unfiltered')).toBeNull()

    const advisory = screen.getByTestId('update-advisory-coordinator')
    expect(within(advisory).getByTestId('privilege-mdns')).toBeInTheDocument()
    expect(within(advisory).getByTestId('privilege-ipv6Required')).toBeInTheDocument()
  })
})

describe('WorkloadPrivilegeDiffPanel — the NetworkMode line stands ALONE', () => {
  it('renders the mode line and NO companion HostNetwork line anywhere in the panel', () => {
    renderPanel(
      diff([
        wl({
          securityChange: 'Escalation',
          escalations: [MODE_ESCALATION],
          narrowings: [],
          addedPrivileges: CODED_PRIVILEGES,
        }),
      ]),
    )

    const escalationLines = Array.from(document.querySelectorAll('[data-testid="escalation-line"]'))
    expect(escalationLines).toHaveLength(1)
    expect(escalationLines[0]).toHaveTextContent('NetworkMode')

    const panel = screen.getByTestId('privilege-diff-panel')
    expect(panel.textContent).not.toContain('HostNetwork')
    expect(screen.queryByTestId('privilege-hostNetwork')).toBeNull()
    expect(document.querySelectorAll('[data-testid="narrowing-line"]')).toHaveLength(0)
  })
})

describe('WorkloadPrivilegeDiffPanel — several instances of the type', () => {
  it('shows each instance by name with its own rows, so an escalation on a non-preferred instance is visible', async () => {
    const preferred = '22222222-2222-2222-2222-222222222222'
    const other = '33333333-3333-3333-3333-333333333333'
    useAuthStore.setState({ user: buildUser(['integrations.manage']), status: 'authenticated' })
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([
      { id: preferred, displayName: 'Kitchen Z-Wave' },
      { id: other, displayName: 'Garage Z-Wave' },
    ] as never)
    const calm = wl()
    const escalating = wl({ securityChange: 'Escalation', escalations: ['privileged'] })
    renderPanel({
      ...diff([calm]),
      anySecurityEscalation: true,
      instances: [
        { moduleInstanceId: preferred, ok: true, error: null, requiresApprove: false, workloads: [calm] },
        { moduleInstanceId: other, ok: true, error: null, requiresApprove: true, workloads: [escalating] },
      ],
    })

    expect(await screen.findByText('Garage Z-Wave')).toBeInTheDocument()
    expect(screen.getByText('Kitchen Z-Wave')).toBeInTheDocument()
    expect(screen.getByTestId(`update-diff-${preferred}-coordinator`)).toBeInTheDocument()
    expect(screen.getByTestId(`update-diff-${other}-coordinator`)).toBeInTheDocument()
    expect(within(screen.getByTestId(`update-diff-instance-${preferred}`)).queryByTestId('escalation-line')).toBeNull()
    expect(
      within(screen.getByTestId(`update-diff-instance-${other}`)).getByTestId('escalation-line'),
    ).toHaveTextContent('privileged')
  })
})
