import { cleanup, render, screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { WorkloadResourcesUpdateStep } from './WorkloadResourcesUpdateStep'
import type { AdoptableWorkload } from '../../admin/resourceAdoption'

afterEach(cleanup)

function wrap(ui: React.ReactElement) {
  return render(<AppThemeProvider>{ui}</AppThemeProvider>)
}

const below: AdoptableWorkload = {
  workloadId: 'z2m',
  axes: [
    {
      axis: 'limitsCpu',
      from: '100m',
      to: '250m',
      override: '50m',
      overrideBelowNewDeclaration: true,
    },
  ],
}

const above: AdoptableWorkload = {
  workloadId: 'z2m',
  axes: [
    {
      axis: 'limitsMemory',
      from: '256Mi',
      to: '512Mi',
      override: '1Gi',
      overrideBelowNewDeclaration: false,
    },
  ],
}

describe('WorkloadResourcesUpdateStep', () => {
  it('renders both declarations and the operator override for each changed axis', () => {
    wrap(
      <WorkloadResourcesUpdateStep
        workloads={[below]}
        fromVersion="1.2"
        toVersion="1.3"
        adopted={[]}
        onToggle={vi.fn()}
      />,
    )

    const row = screen.getByTestId('resources-axis-z2m-limitsCpu')
    expect(row).toHaveTextContent('limits.cpu')
    expect(row).toHaveTextContent('100m')
    expect(row).toHaveTextContent('250m')
    expect(row).toHaveTextContent('50m')
  })

  it('starts unchecked so an untouched step changes nothing', () => {
    wrap(
      <WorkloadResourcesUpdateStep
        workloads={[below]}
        fromVersion="1.2"
        toVersion="1.3"
        adopted={[]}
        onToggle={vi.fn()}
      />,
    )

    expect(screen.getByTestId('resources-adopt-z2m')).not.toBeChecked()
  })

  it('reflects an id already in the adopted list', () => {
    wrap(
      <WorkloadResourcesUpdateStep
        workloads={[below]}
        fromVersion="1.2"
        toVersion="1.3"
        adopted={['z2m']}
        onToggle={vi.fn()}
      />,
    )

    expect(screen.getByTestId('resources-adopt-z2m')).toBeChecked()
  })

  it('reports a toggle with the workload id', async () => {
    const user = setupUser()
    const onToggle = vi.fn()
    wrap(
      <WorkloadResourcesUpdateStep
        workloads={[below]}
        fromVersion="1.2"
        toVersion="1.3"
        adopted={[]}
        onToggle={onToggle}
      />,
    )

    await user.click(screen.getByTestId('resources-adopt-z2m'))

    expect(onToggle).toHaveBeenCalledWith('z2m')
  })

  it('warns when the override sits BELOW the new declaration', () => {
    wrap(
      <WorkloadResourcesUpdateStep
        workloads={[below]}
        fromVersion="1.2"
        toVersion="1.3"
        adopted={[]}
        onToggle={vi.fn()}
      />,
    )

    expect(screen.getByTestId('resources-warning-z2m')).toBeInTheDocument()
  })

  it('does not warn when the override sits above it — that direction starves nothing', () => {
    wrap(
      <WorkloadResourcesUpdateStep
        workloads={[above]}
        fromVersion="1.2"
        toVersion="1.3"
        adopted={[]}
        onToggle={vi.fn()}
      />,
    )

    expect(screen.queryByTestId('resources-warning-z2m')).toBeNull()
  })

  it('reports that it can advance, since adopting is optional', () => {
    const onValidityChange = vi.fn()

    wrap(
      <WorkloadResourcesUpdateStep
        workloads={[below]}
        fromVersion="1.2"
        toVersion="1.3"
        adopted={[]}
        onToggle={vi.fn()}
        onValidityChange={onValidityChange}
      />,
    )

    expect(onValidityChange).toHaveBeenCalledWith({ canAdvance: true })
  })
})
