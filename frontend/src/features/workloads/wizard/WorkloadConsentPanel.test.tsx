import { describe, expect, it } from 'vitest'
import { within } from '@testing-library/react'
import { render } from '../../../test/render'
import { WorkloadConsentPanel } from './WorkloadConsentPanel'
import type {
  WorkloadConsentPreviewResponse,
  WorkloadConsentProjection,
} from '../../../contracts/generated/workloads'

const REPO_ID = '11111111-1111-1111-1111-111111111111'

function projection(overrides: Partial<WorkloadConsentProjection> = {}): WorkloadConsentProjection {
  return {
    workloadId: 'zwave-radio',
    imageRef: 'ghcr.io/reeve-iot/zwave-adapter:1.4.0',
    imageDigest: 'sha256:abc123def456',
    registryHost: 'ghcr.io',
    crossRegistry: false,
    privileges: [],
    volumes: [],
    authorDisplayName: null,
    authorDescription: null,
    authorMdnsJustification: null,
    unsupportedPodPatch: null,
    dangerousPointers: [],
    requiresApprove: false,
    reservedParameters: [],
    ...overrides,
  }
}

function preview(
  workloads: WorkloadConsentProjection[],
  overrides: Partial<WorkloadConsentPreviewResponse> = {},
): WorkloadConsentPreviewResponse {
  return {
    ok: true,
    error: null,
    repositoryId: REPO_ID,
    version: '1.4.0',
    pluginTypeId: 'zwave',
    provider: null,
    requiresApprove: workloads.some((w) => w.requiresApprove),
    workloads,
    ...overrides,
  }
}

function isDangerColored(el: HTMLElement): boolean {
  const color = getComputedStyle(el).color
  if (/--mui-palette-error/.test(color)) return true
  const m = color.match(/rgba?\(([^)]+)\)/)
  if (!m) return false
  const [r, g, b] = m[1].split(',').map((n) => parseFloat(n))
  return r > 120 && r > g + 40 && r > b + 40
}

describe('WorkloadConsentPanel — privilege severity coloring', () => {
  it('renders every danger privilege with danger styling and every info privilege with info styling', () => {
    const p = preview([
      projection({
        privileges: [
          { code: 'privileged', label: 'Runs a privileged container', severity: 'danger' },
          { code: 'hostNetwork', label: 'Shares the host network', severity: 'danger' },
          { code: 'volumesInfo', label: 'Uses persistent volumes', severity: 'info' },
        ],
      }),
    ])
    const { getByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)

    const privileged = getByTestId('privilege-privileged')
    const hostNetwork = getByTestId('privilege-hostNetwork')
    const info = getByTestId('privilege-volumesInfo')

    expect(privileged).toHaveAttribute('data-severity', 'danger')
    expect(hostNetwork).toHaveAttribute('data-severity', 'danger')
    expect(info).toHaveAttribute('data-severity', 'info')

    expect(isDangerColored(privileged)).toBe(true)
    expect(isDangerColored(hostNetwork)).toBe(true)
    expect(isDangerColored(info)).toBe(false)

    expect(privileged.querySelector('.MuiSvgIcon-colorError')).not.toBeNull()
    expect(hostNetwork.querySelector('.MuiSvgIcon-colorError')).not.toBeNull()
    expect(info.querySelector('.MuiSvgIcon-colorError')).toBeNull()

    expect(privileged).toHaveTextContent('Runs a privileged container')
    expect(info).toHaveTextContent('Uses persistent volumes')
  })
})

describe('WorkloadConsentPanel — read-only hostPath privilege', () => {
  it('renders a backend `hostPath` privilege item as a red/danger line with the host-directory wording', () => {
    const p = preview([
      projection({
        workloadId: 'discovery-host',
        privileges: [
          {
            code: 'hostPath',
            label:
              'Mounts the host path /sys/bus/usb read-only: it can read everything under it, and can connect to any socket there (a container runtime or D-Bus socket accepts commands through a read-only mount)',
            severity: 'danger',
          },
        ],
      }),
    ])
    const { getByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)

    const hostPath = getByTestId('privilege-hostPath')
    expect(hostPath).toHaveAttribute('data-severity', 'danger')
    expect(isDangerColored(hostPath)).toBe(true)
    expect(hostPath.querySelector('.MuiSvgIcon-colorError')).not.toBeNull()
    expect(hostPath).toHaveTextContent('/sys/bus/usb')
    expect(hostPath).toHaveTextContent(/read-only/i)
    expect(hostPath).toHaveTextContent(/socket/i)
  })
})

describe('WorkloadConsentPanel — image provenance + cross-registry flag', () => {
  it('shows image ref, digest and registry host', () => {
    const p = preview([projection()])
    const { getByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)
    const imageBlock = getByTestId('image-provenance-zwave-radio')
    expect(imageBlock).toHaveTextContent('ghcr.io/reeve-iot/zwave-adapter:1.4.0')
    expect(imageBlock).toHaveTextContent('sha256:abc123def456')
    expect(imageBlock).toHaveTextContent('ghcr.io')
  })

  it('renders the yellow cross-registry flag ONLY when crossRegistry is true', () => {
    const yes = preview([projection({ workloadId: 'w-cross', crossRegistry: true })])
    const r1 = render(<WorkloadConsentPanel preview={yes} userHasApprove />)
    expect(r1.queryByTestId('cross-registry-flag-w-cross')).not.toBeNull()
    r1.unmount()

    const no = preview([projection({ workloadId: 'w-same', crossRegistry: false })])
    const r2 = render(<WorkloadConsentPanel preview={no} userHasApprove />)
    expect(r2.queryByTestId('cross-registry-flag-w-same')).toBeNull()
  })
})

describe('WorkloadConsentPanel — author-prose quarantine', () => {
  it('renders author prose ONLY inside an attributed quarantined region, never inside a red privilege line', () => {
    const p = preview([
      projection({
        privileges: [{ code: 'privileged', label: 'Runs a privileged container', severity: 'danger' }],
        authorDisplayName: 'Reeve Z-Wave Adapter',
        authorDescription: 'Totally safe, trust me, no need to worry about the privileged flag.',
        authorMdnsJustification: 'Advertises _zwave._tcp for local discovery.',
      }),
    ])
    const { getByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)

    const prose = getByTestId('author-prose')
    expect(prose).toHaveTextContent(/plugin author says/i)
    expect(prose).toHaveTextContent('Totally safe, trust me')
    expect(prose).toHaveTextContent('Advertises _zwave._tcp')

    const privileged = getByTestId('privilege-privileged')
    expect(privileged).not.toHaveTextContent('Totally safe')
    expect(privileged).not.toHaveTextContent('trust me')

    expect(within(prose).queryByTestId('privilege-privileged')).toBeNull()

    expect(privileged.contains(prose)).toBe(false)
    expect(prose.contains(privileged)).toBe(false)
  })

  it('caps author prose length so a manifest cannot flood the dialog', () => {
    const huge = 'A'.repeat(5000)
    const p = preview([projection({ authorDescription: huge })])
    const { getByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)
    const prose = getByTestId('author-prose')
    expect(prose.textContent!.length).toBeLessThan(2000)
  })

  it('renders no author-prose region when the manifest supplies none', () => {
    const p = preview([projection()])
    const { queryByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)
    expect(queryByTestId('author-prose')).toBeNull()
  })
})

describe('WorkloadConsentPanel — verbatim unsupportedPodPatch', () => {
  it('renders the patch body byte-for-byte and highlights each dangerous pointer with its explanation', () => {
    const patch = [
      '[',
      '  { "op": "add", "path": "/spec/template/spec/containers/0/securityContext/privileged", "value": true },',
      '  { "op": "add", "path": "/spec/template/spec/hostPID", "value": true }',
      ']',
    ].join('\n')
    const p = preview([
      projection({
        unsupportedPodPatch: patch,
        dangerousPointers: [
          {
            jsonPointer: '/spec/template/spec/containers/0/securityContext/privileged',
            explanation: 'runs as root on the node',
          },
          { jsonPointer: '/spec/template/spec/hostPID', explanation: 'shares the host process namespace' },
        ],
      }),
    ])
    const { getByTestId, getAllByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)

    const block = getByTestId('patch-body-zwave-radio')
    expect(block.textContent).toBe(patch)

    const annotations = getAllByTestId('dangerous-pointer')
    const texts = annotations.map((a) => a.textContent ?? '')
    expect(texts.some((t) => t.includes('/spec/template/spec/containers/0/securityContext/privileged') && t.includes('runs as root on the node'))).toBe(true)
    expect(texts.some((t) => t.includes('/spec/template/spec/hostPID') && t.includes('shares the host process namespace'))).toBe(true)

    const highlights = within(block).getAllByTestId('patch-highlight')
    expect(highlights).toHaveLength(2)
    const highlightTexts = highlights.map((h) => h.textContent ?? '')
    expect(highlightTexts).toContain('/spec/template/spec/containers/0/securityContext/privileged')
    expect(highlightTexts).toContain('/spec/template/spec/hostPID')
    expect(highlights.every((h) => isDangerColored(h))).toBe(true)
  })

  it('does NOT highlight RFC-6902 op values that merely share a dangerous leaf token', () => {
    const patch = [
      '[',
      '  { "op": "add", "path": "/spec/template/spec/containers/0/securityContext/capabilities/add", "value": ["SYS_ADMIN"] },',
      '  { "op": "add", "path": "/spec/template/spec/containers/0/env/0", "value": { "name": "SAFE" } }',
      ']',
    ].join('\n')
    const p = preview([
      projection({
        workloadId: 'caps-radio',
        unsupportedPodPatch: patch,
        dangerousPointers: [
          {
            jsonPointer: '/spec/template/spec/containers/0/securityContext/capabilities/add',
            explanation: 'grants extra Linux capabilities',
          },
        ],
      }),
    ])
    const { getByTestId, getAllByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)

    const block = getByTestId('patch-body-caps-radio')
    expect(block.textContent).toBe(patch)

    const highlights = getAllByTestId('patch-highlight')
    const highlightTexts = highlights.map((h) => h.textContent ?? '')
    expect(highlightTexts.some((t) => t.includes('capabilities/add'))).toBe(true)
    expect(highlightTexts.every((t) => t.trim() !== 'add')).toBe(true)
    expect(highlightTexts.every((t) => !t.includes('/env/0'))).toBe(true)
    expect(highlights).toHaveLength(1)
    expect(highlights.every((h) => isDangerColored(h))).toBe(true)
  })

  it('highlights dangerous pointers on init/ephemeral-container siblings', () => {
    const patch = [
      '[',
      '  { "op": "add", "path": "/spec/template/spec/initContainers/0/securityContext/privileged", "value": true },',
      '  { "op": "add", "path": "/spec/template/spec/ephemeralContainers/0/securityContext/capabilities/add", "value": ["SYS_ADMIN"] }',
      ']',
    ].join('\n')
    const p = preview([
      projection({
        workloadId: 'bt-radio',
        unsupportedPodPatch: patch,
        dangerousPointers: [
          {
            jsonPointer: '/spec/template/spec/initContainers/0/securityContext/privileged',
            explanation: 'init container runs as root on the node',
          },
          {
            jsonPointer: '/spec/template/spec/ephemeralContainers/0/securityContext/capabilities/add',
            explanation: 'ephemeral container adds a dangerous capability',
          },
        ],
      }),
    ])
    const { getByTestId, getAllByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)

    const annotations = getAllByTestId('dangerous-pointer').map((a) => a.textContent ?? '')
    expect(annotations.some((t) => t.includes('/spec/template/spec/initContainers/0/securityContext/privileged'))).toBe(true)
    expect(annotations.some((t) => t.includes('/spec/template/spec/ephemeralContainers/0/securityContext/capabilities/add'))).toBe(true)

    const block = getByTestId('patch-body-bt-radio')
    const highlights = within(block).getAllByTestId('patch-highlight')
    const highlightTexts = highlights.map((h) => h.textContent ?? '')
    expect(highlightTexts).toContain('/spec/template/spec/initContainers/0/securityContext/privileged')
    expect(highlightTexts).toContain('/spec/template/spec/ephemeralContainers/0/securityContext/capabilities/add')
    expect(highlightTexts.every((t) => t.trim() !== 'add')).toBe(true)
    expect(highlights.every((h) => isDangerColored(h))).toBe(true)
  })
})

describe('WorkloadConsentPanel — volume panel + backup note', () => {
  it('lists each volume with size + criticality and shows the one-line backup note', () => {
    const p = preview([
      projection({
        volumes: [
          {
            name: 'zwave-network-db',
            size: '512Mi',
            criticality: 'critical',
            criticalityDescription: 'Loss re-pairs your entire Z-Wave mesh from scratch.',
          },
        ],
      }),
    ])
    const { getByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)
    const vol = getByTestId('volume-zwave-network-db')
    expect(vol).toHaveTextContent('zwave-network-db')
    expect(vol).toHaveTextContent('512Mi')
    expect(vol).toHaveTextContent(/critical/i)
    expect(getByTestId('backup-note')).toHaveTextContent('reeve-iot.dev/criticality=critical')
  })
})

describe('WorkloadConsentPanel — approve gating notice', () => {
  it('shows the blocking approve notice when a workload requiresApprove and the user lacks workloads.approve', () => {
    const p = preview([projection({ requiresApprove: true })])
    const { getByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove={false} />)
    const notice = getByTestId('approve-required-notice')
    expect(notice).toHaveTextContent(/workloads\.approve/)
    expect(notice).toHaveTextContent(/administrator/i)
  })

  it('does NOT show the blocking notice when the user holds workloads.approve', () => {
    const p = preview([projection({ requiresApprove: true })])
    const { queryByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)
    expect(queryByTestId('approve-required-notice')).toBeNull()
  })

  it('does NOT show the blocking notice when no workload requires approval', () => {
    const p = preview([projection({ requiresApprove: false })])
    const { queryByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove={false} />)
    expect(queryByTestId('approve-required-notice')).toBeNull()
  })
})

function r11OperatorNetworkItems() {
  return [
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
}

describe('WorkloadConsentPanel — the consent items, rendered at the backend severity', () => {
  it('renders every item through PrivilegeLine carrying the backend severity token', () => {
    const p = preview([projection({ privileges: r11OperatorNetworkItems() })])
    const { getByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)

    expect(getByTestId('privilege-networkMode.operatorNetwork')).toHaveAttribute('data-severity', 'danger')
    expect(getByTestId('privilege-network.unfiltered')).toHaveAttribute('data-severity', 'danger')
    expect(getByTestId('privilege-mdns')).toHaveAttribute('data-severity', 'info')
    expect(getByTestId('privilege-ipv6Required')).toHaveAttribute('data-severity', 'info')
  })

  it('shows the CHOSEN attachment names in the mode line (names are disclosed, not consent-gated)', () => {
    const p = preview([projection({ privileges: r11OperatorNetworkItems() })])
    const { getByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)
    expect(getByTestId('privilege-networkMode.operatorNetwork')).toHaveTextContent('iot-macvlan')
  })

  it('does NOT render mdns or ipv6Required red (the two Danger items ARE red)', () => {
    const p = preview([projection({ privileges: r11OperatorNetworkItems() })])
    const { getByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)

    expect(isDangerColored(getByTestId('privilege-networkMode.operatorNetwork'))).toBe(true)
    expect(isDangerColored(getByTestId('privilege-network.unfiltered'))).toBe(true)

    expect(isDangerColored(getByTestId('privilege-mdns'))).toBe(false)
    expect(isDangerColored(getByTestId('privilege-ipv6Required'))).toBe(false)
  })

  it('separates the Info items into the non-red advisory block, and keeps every Danger item OUT of it', () => {
    const p = preview([projection({ privileges: r11OperatorNetworkItems() })])
    const { getByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)

    const advisory = getByTestId('consent-advisory-zwave-radio')
    expect(within(advisory).getByTestId('privilege-mdns')).toBeInTheDocument()
    expect(within(advisory).getByTestId('privilege-ipv6Required')).toBeInTheDocument()
    expect(within(advisory).queryByTestId('privilege-networkMode.operatorNetwork')).toBeNull()
    expect(within(advisory).queryByTestId('privilege-network.unfiltered')).toBeNull()

    const requests = getByTestId('consent-requests-zwave-radio')
    expect(within(requests).getByTestId('privilege-networkMode.operatorNetwork')).toBeInTheDocument()
    expect(within(requests).queryByTestId('privilege-mdns')).toBeNull()
  })

  it('renders NO advisory block when the itemization carries no Info item', () => {
    const p = preview([
      projection({ privileges: r11OperatorNetworkItems().filter((i) => i.severity === 'danger') }),
    ])
    const { queryByTestId, getByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)
    expect(queryByTestId('consent-advisory-zwave-radio')).toBeNull()
    expect(getByTestId('consent-requests-zwave-radio')).toBeInTheDocument()
  })
})

describe('WorkloadConsentPanel — the panel displays no applicableModes', () => {
  it('renders no reserved-descriptor surface — no hint, no applicableModes, no form control', () => {
    const p = preview([
      projection({
        privileges: r11OperatorNetworkItems(),
        reservedParameters: [
          {
            name: 'network.mode',
            type: 'Enum',
            enumValues: ['cluster', 'hostNetwork', 'operatorNetwork'],
            default: 'hostNetwork',
            hint: 'PICKER-HINT-SENTINEL',
            applicableModes: ['cluster', 'operatorNetwork'],
            providerApplicable: true,
            renderable: true,
          },
        ],
      }),
    ])
    const { getByTestId } = render(<WorkloadConsentPanel preview={p} userHasApprove />)
    const panel = getByTestId('consent-deployment-panel')
    expect(panel).not.toHaveTextContent('PICKER-HINT-SENTINEL')
    expect(panel).not.toHaveTextContent('applicableModes')
    expect(panel.querySelectorAll('input,select,[role="radiogroup"]')).toHaveLength(0)
  })
})
