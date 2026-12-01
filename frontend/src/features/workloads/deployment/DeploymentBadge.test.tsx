import { cleanup, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it } from 'vitest'
import { DeploymentBadge, DeploymentSection } from './DeploymentBadge'
import { DEPLOYMENT_PRIVILEGE_TOKENS, deploymentFlags, humanizePrivilege } from './deploymentSummary'
import type { WorkloadDeploymentSummary } from '../../../contracts/generated/plugins'

afterEach(cleanup)

const summary: WorkloadDeploymentSummary = {
  hasDeployment: true,
  workloadKinds: ['per-node', 'single-node'],
  privileges: ['capability:SYS_ADMIN', 'devicePath', 'hostNetwork', 'privileged'],
  hasUnsupportedPodPatch: false,
  crossRegistry: null,
}

describe('DeploymentBadge', () => {
  it('renders nothing when there is no deployment', () => {
    const { container } = render(<DeploymentBadge deployment={null} />)
    expect(container).toBeEmptyDOMElement()
  })

  it('renders nothing when hasDeployment is false', () => {
    const { container } = render(
      <DeploymentBadge deployment={{ ...summary, hasDeployment: false }} />,
    )
    expect(container).toBeEmptyDOMElement()
  })

  it('renders the badge and reveals kinds + privileges on hover', async () => {
    render(<DeploymentBadge deployment={summary} />)
    expect(screen.getByTestId('deployment-badge')).toBeInTheDocument()

    await userEvent.hover(screen.getByTestId('deployment-badge'))

    const body = await screen.findByTestId('deployment-summary-body')
    expect(body).toHaveTextContent('Kinds: per-node, single-node')
    expect(body).toHaveTextContent('SYS_ADMIN capability')
    expect(body).toHaveTextContent('host device')
    expect(body).toHaveTextContent('privileged')
  })

  it('lists fsGroup, and does not claim "none requested", for an fsGroup-only plugin', async () => {
    render(<DeploymentBadge deployment={{ ...summary, privileges: ['fsGroup'] }} />)

    await userEvent.hover(screen.getByTestId('deployment-badge'))

    const body = await screen.findByTestId('deployment-summary-body')
    expect(body).toHaveTextContent('shared file group for its volumes (fsGroup)')
    expect(body).not.toHaveTextContent('none requested')
  })

  it('names a backend-REST caller on the card', async () => {
    render(<DeploymentBadge deployment={{ ...summary, privileges: ['callsBackendRest'] }} />)

    await userEvent.hover(screen.getByTestId('deployment-badge'))

    expect(await screen.findByTestId('deployment-summary-body')).toHaveTextContent('Reeve backend API')
  })

  it('says what a user-switching capability lets the workload do', () => {
    expect(humanizePrivilege('capability:SETUID')).toBe('SETUID capability (can switch to any user ID)')
    expect(humanizePrivilege('capability:SETGID')).toBe('SETGID capability (can switch to any group ID)')
    expect(humanizePrivilege('capability:NET_RAW')).toBe('NET_RAW capability')
  })

  it('gives every token of the summary vocabulary a label of its own', () => {
    for (const token of DEPLOYMENT_PRIVILEGE_TOKENS) {
      expect(humanizePrivilege(token), token).not.toBe(token)
    }
  })

  it('renders the yellow flags on hover when pod-patch / cross-registry are set', async () => {
    render(
      <DeploymentBadge
        deployment={{ ...summary, hasUnsupportedPodPatch: true, crossRegistry: true }}
      />,
    )

    await userEvent.hover(screen.getByTestId('deployment-badge'))

    expect(await screen.findByText('Uses raw pod-spec overrides')).toBeInTheDocument()
    expect(screen.getByText('Image is outside the plugin registry')).toBeInTheDocument()
  })

  it('does NOT raise the cross-registry flag when it is indeterminate (null)', () => {
    expect(deploymentFlags({ ...summary, crossRegistry: null })).toEqual([])
    expect(deploymentFlags({ ...summary, crossRegistry: false })).toEqual([])
  })
})

describe('DeploymentSection (detail page)', () => {
  it('renders nothing without a deployment', () => {
    const { container } = render(<DeploymentSection deployment={null} />)
    expect(container).toBeEmptyDOMElement()
  })

  it('renders the itemized deployment summary inline (no hover needed)', () => {
    render(<DeploymentSection deployment={summary} />)
    const section = screen.getByTestId('deployment-section')
    expect(section).toHaveTextContent('Deployment')
    expect(section).toHaveTextContent('Kinds: per-node, single-node')
    expect(section).toHaveTextContent('SYS_ADMIN capability')
  })

  it('shows the yellow flags inline when set', () => {
    render(
      <DeploymentSection
        deployment={{ ...summary, hasUnsupportedPodPatch: true, crossRegistry: true }}
      />,
    )
    expect(screen.getByText('Uses raw pod-spec overrides')).toBeInTheDocument()
    expect(screen.getByText('Image is outside the plugin registry')).toBeInTheDocument()
  })
})
